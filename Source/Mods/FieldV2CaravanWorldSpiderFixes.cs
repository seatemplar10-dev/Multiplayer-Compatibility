using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Shared multifaction helper for caravan / attacking / visiting / world-map spider fixes.
    /// </summary>
    internal static class SpiderWorldUtil
    {
        public static bool IsRealPlayer(Faction f)
        {
            return f != null && f.IsPlayer && !FullCust3.IsSpectator(f);
        }

        /// <summary>
        /// Deterministically resolves the real player faction acting on a map (map.ParentFaction if real player,
        /// otherwise lowest loadID with pawns, falling back to FullCust3.LowestRealPlayer()).
        /// </summary>
        public static Faction ResolveMapVisitorFaction(Map map)
        {
            if (map != null)
            {
                if (IsRealPlayer(map.ParentFaction))
                    return map.ParentFaction;

                Faction best = null;
                var pawns = map.mapPawns?.AllPawnsSpawned;
                if (pawns != null)
                {
                    for (int i = 0; i < pawns.Count; i++)
                    {
                        var f = pawns[i]?.Faction;
                        if (IsRealPlayer(f) && (best == null || f.loadID < best.loadID))
                            best = f;
                    }
                }
                if (best != null) return best;

                var allPawns = map.mapPawns?.AllPawns;
                if (allPawns != null)
                {
                    for (int i = 0; i < allPawns.Count; i++)
                    {
                        var f = allPawns[i]?.Faction;
                        if (IsRealPlayer(f) && (best == null || f.loadID < best.loadID))
                            best = f;
                    }
                }
                if (best != null) return best;
            }
            return FullCust3.LowestRealPlayer();
        }

        public static Faction FindRealPlayerById(int loadId)
        {
            if (loadId < 0 || Find.FactionManager == null) return null;
            var all = Find.FactionManager.AllFactionsListForReading;
            if (all == null) return null;
            for (int i = 0; i < all.Count; i++)
            {
                var f = all[i];
                if (f != null && f.loadID == loadId && IsRealPlayer(f))
                    return f;
            }
            return null;
        }

        public static bool TryPush(Map map, Faction f)
        {
            if (!MP.IsInMultiplayer || !IsRealPlayer(f) || Faction.OfPlayer == f)
                return false;
            FullCust3.Push(map, f);
            return true;
        }

        public static void PopIf(Map map, bool pushed)
        {
            if (pushed) FullCust3.Pop(map);
        }
    }

    public class GameComponent_SpiderWorldState : GameComponent
    {
        private Dictionary<int, int> helpRequesterByFactionId = new();
        private Dictionary<int, int> battleJoiningFactionByWoId = new();

        public GameComponent_SpiderWorldState(Game game) { }

        public void SetHelpRequester(int aiFactionId, int playerFactionId)
        {
            helpRequesterByFactionId ??= new Dictionary<int, int>();
            helpRequesterByFactionId[aiFactionId] = playerFactionId;
        }

        public Faction GetHelpRequester(int aiFactionId)
        {
            if (helpRequesterByFactionId != null && helpRequesterByFactionId.TryGetValue(aiFactionId, out int pid))
                return SpiderWorldUtil.FindRealPlayerById(pid);
            return null;
        }

        public void SetBattleJoiningFaction(int worldObjectId, int playerFactionId)
        {
            battleJoiningFactionByWoId ??= new Dictionary<int, int>();
            battleJoiningFactionByWoId[worldObjectId] = playerFactionId;
        }

        public Faction GetBattleJoiningFaction(int worldObjectId)
        {
            if (battleJoiningFactionByWoId != null && battleJoiningFactionByWoId.TryGetValue(worldObjectId, out int pid))
                return SpiderWorldUtil.FindRealPlayerById(pid);
            return null;
        }

        public override void ExposeData()
        {
            Scribe_Collections.Look(ref helpRequesterByFactionId, "spider_helpRequesterByFactionId", LookMode.Value, LookMode.Value);
            Scribe_Collections.Look(ref battleJoiningFactionByWoId, "spider_battleJoiningFactionByWoId", LookMode.Value, LookMode.Value);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                helpRequesterByFactionId ??= new Dictionary<int, int>();
                battleJoiningFactionByWoId ??= new Dictionary<int, int>();
            }
        }
    }

    // =========================================================================
    // 1. Almost There! Fork (duz.almosttherefork) — Desync #572431
    //    - Unsynced CompNightRestControl.AlmostThere gizmo
    //    - UI-polluted 100-tick cache (allowCaching: true) in Caravan_NightResting_Patch
    //    - Unsynced static AlmostThereSettings + VanillaCaravanRestFix.SettingsIntegration
    // =========================================================================
    [MpCompatFor("duz.almosttherefork")]
    internal class Spider_AlmostThereFork
    {
        private const string Tag = "[MPCompat - AlmostThereFork] ";

        internal static Type compType, settingsType, restFixSettingsType, vehicleCaravanType;
        internal static PropertyInfo pAlmostThere;
        internal static FieldInfo fHours, fNightFactor, fDefaultMode, fRestThresh, fResumeThresh, fRestFixEnabled;
        internal static MethodInfo mVehicleEta;

        // Local disk-config preservation during WriteSettings
        private struct SettingsSnap
        {
            public bool Valid;
            public int Hours, DefaultMode;
            public float NightFactor, RestThresh, ResumeThresh;
            public bool RestFixEnabled;
        }

        private static SettingsSnap localConfigBackup;
        private static bool writingSettings;

        public Spider_AlmostThereFork(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(Spider_AlmostThereFork);
                int patched = 0;

                compType = AccessTools.TypeByName("CaravanDontRest.CompNightRestControl");
                settingsType = AccessTools.TypeByName("CaravanDontRest.AlmostThereSettings");
                restFixSettingsType = AccessTools.TypeByName("VanillaCaravanRestFix.SettingsIntegration");
                vehicleCaravanType = AccessTools.TypeByName("Vehicles.World.VehicleCaravan");
                var vhHelperType = AccessTools.TypeByName("Vehicles.World.VehicleCaravanPathingHelper");
                if (vhHelperType != null && vehicleCaravanType != null)
                    mVehicleEta = AccessTools.DeclaredMethod(vhHelperType, "EstimatedTicksToArrive", new[] { vehicleCaravanType, typeof(bool) });

                if (compType != null)
                {
                    pAlmostThere = AccessTools.Property(compType, "AlmostThere");
                    var setAlmostThere = pAlmostThere?.GetSetMethod(true);
                    if (setAlmostThere != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncSetAlmostThere)).CancelIfAnyArgNull();
                        h.Patch(setAlmostThere, prefix: new HarmonyMethod(me, nameof(PreSetAlmostThere)) { priority = Priority.First });
                        patched++;
                    }
                }

                var nightPatchT = AccessTools.TypeByName("CaravanDontRest.Caravan_NightResting_Patch");
                var mNightPostfix = nightPatchT != null ? AccessTools.DeclaredMethod(nightPatchT, "Postfix") : null;
                if (mNightPostfix != null && compType != null && pAlmostThere != null)
                {
                    h.Patch(mNightPostfix, prefix: new HarmonyMethod(me, nameof(PreNightRestingPostfix)) { priority = Priority.First });
                    patched++;
                }

                if (settingsType != null)
                {
                    fHours = AccessTools.Field(settingsType, "AlmostThereHours");
                    fNightFactor = AccessTools.Field(settingsType, "NightFactor");
                    fDefaultMode = AccessTools.Field(settingsType, "DefaultCaravanMode");
                    fRestThresh = AccessTools.Field(settingsType, "RestThreshold");
                    fResumeThresh = AccessTools.Field(settingsType, "ResumeThreshold");
                    fRestFixEnabled = restFixSettingsType != null ? AccessTools.Field(restFixSettingsType, "Enabled") : null;

                    MP.RegisterSyncMethod(me, nameof(SyncAlmostThereSettings)).SetHostOnly();
                    var modT = AccessTools.TypeByName("CaravanDontRest.AlmostThereMod");
                    var mDoSettings = modT != null ? AccessTools.DeclaredMethod(modT, "DoSettingsWindowContents", new[] { typeof(Rect) }) : null;
                    if (mDoSettings != null)
                    {
                        h.Patch(mDoSettings,
                            prefix: new HarmonyMethod(me, nameof(PreDoSettingsWindow)) { priority = Priority.First },
                            finalizer: new HarmonyMethod(me, nameof(FinDoSettingsWindow)) { priority = Priority.Last });
                    }
                    var mWrite = AccessTools.DeclaredMethod(typeof(Mod), nameof(Mod.WriteSettings));
                    if (mWrite != null)
                    {
                        h.Patch(mWrite,
                            prefix: new HarmonyMethod(me, nameof(PreWriteSettings)),
                            postfix: new HarmonyMethod(me, nameof(PostWriteSettings)),
                            finalizer: new HarmonyMethod(me, nameof(FinWriteSettings)));
                    }
                    var mClear = AccessTools.DeclaredMethod(typeof(Verse.Profile.MemoryUtility), nameof(Verse.Profile.MemoryUtility.ClearAllMapsAndWorld));
                    if (mClear != null)
                        h.Patch(mClear, postfix: new HarmonyMethod(me, nameof(RestoreLocalConfigBackup)));
                    patched++;
                }

                var utilT = AccessTools.TypeByName("CaravanDontRest.RestThresholdUtility");
                if (utilT != null)
                {
                    var mStart = AccessTools.DeclaredMethod(utilT, "NotifyRestStart");
                    var mEnd = AccessTools.DeclaredMethod(utilT, "NotifyRestEnd");
                    if (mStart != null) { h.Patch(mStart, prefix: new HarmonyMethod(me, nameof(PreOwnerOnlyNotify))); patched++; }
                    if (mEnd != null) { h.Patch(mEnd, prefix: new HarmonyMethod(me, nameof(PreOwnerOnlyNotify))); patched++; }
                }

                Log.Message($"{Tag}Patched {patched} hooks (gizmo sync, allowCaching:false, host settings sync).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreOwnerOnlyNotify(Caravan __0)
        {
            if (!MP.IsInMultiplayer || __0 == null) return true;
            return __0.Faction == MP.RealPlayerFaction;
        }

        private static bool PreSetAlmostThere(WorldObjectComp __instance, int value)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;
            if (__instance?.parent is not Caravan caravan)
                return true;
            SyncSetAlmostThere(caravan, value);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetAlmostThere(Caravan caravan, int value)
        {
            if (caravan == null || !caravan.Spawned || caravan.Faction != Faction.OfPlayer || compType == null || pAlmostThere == null)
                return;
            var comps = caravan.AllComps;
            if (comps == null) return;
            for (int i = 0; i < comps.Count; i++)
            {
                if (compType.IsInstanceOfType(comps[i]))
                {
                    pAlmostThere.SetValue(comps[i], value);
                    break;
                }
            }
        }

        // Replace Caravan_NightResting_Patch.Postfix(Caravan __instance, ref bool __result) in MP using positional binding
        // to force allowCaching: false (eliminates UI-polluted 100-tick cache desync)
        private static bool PreNightRestingPostfix(Caravan __0, ref bool __1)
        {
            if (!MP.IsInMultiplayer)
                return true;
            if (!__1 || __0 == null || compType == null || pAlmostThere == null)
                return false;

            WorldObjectComp comp = null;
            var comps = __0.AllComps;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    if (compType.IsInstanceOfType(comps[i])) { comp = comps[i]; break; }
                }
            }
            if (comp == null) return false;

            int mode = (int)pAlmostThere.GetValue(comp);
            if (mode == 0)
            {
                float eta;
                if (vehicleCaravanType != null && vehicleCaravanType.IsInstanceOfType(__0) && mVehicleEta != null)
                    eta = (int)mVehicleEta.Invoke(null, new object[] { __0, false });
                else
                    eta = CaravanArrivalTimeEstimator.EstimatedTicksToArrive(__0, allowCaching: false);

                int restLeft = CaravanNightRestUtility.LeftRestTicksAt(__0.Tile, Find.TickManager.TicksAbs);
                eta -= restLeft;
                int hours = fHours != null ? (int)fHours.GetValue(null) : 4;
                if (eta / 2500f < hours)
                    __1 = false;
            }
            else if (mode == 1)
            {
                __1 = false;
            }
            return false;
        }

        internal static void CaptureLocalConfigBackup()
        {
            if (settingsType == null || localConfigBackup.Valid) return;
            localConfigBackup = ReadCurrent();
        }

        internal static void RestoreLocalConfigBackup()
        {
            if (!localConfigBackup.Valid) return;
            Apply(localConfigBackup.Hours, localConfigBackup.NightFactor, localConfigBackup.DefaultMode,
                  localConfigBackup.RestThresh, localConfigBackup.ResumeThresh, localConfigBackup.RestFixEnabled);
            localConfigBackup.Valid = false;
        }

        private static bool SameSnap(SettingsSnap a, SettingsSnap b)
        {
            return a.Hours == b.Hours &&
                   a.DefaultMode == b.DefaultMode &&
                   Mathf.Approximately(a.NightFactor, b.NightFactor) &&
                   Mathf.Approximately(a.RestThresh, b.RestThresh) &&
                   Mathf.Approximately(a.ResumeThresh, b.ResumeThresh) &&
                   a.RestFixEnabled == b.RestFixEnabled;
        }

        private static SettingsSnap ReadCurrent()
        {
            return new SettingsSnap
            {
                Valid = true,
                Hours = fHours != null ? (int)fHours.GetValue(null) : 4,
                NightFactor = fNightFactor != null ? (float)fNightFactor.GetValue(null) : 1f,
                DefaultMode = fDefaultMode != null ? (int)fDefaultMode.GetValue(null) : 0,
                RestThresh = fRestThresh != null ? (float)fRestThresh.GetValue(null) : 0f,
                ResumeThresh = fResumeThresh != null ? (float)fResumeThresh.GetValue(null) : 0f,
                RestFixEnabled = fRestFixEnabled != null && (bool)fRestFixEnabled.GetValue(null),
            };
        }

        internal static void Apply(int hours, float nightFactor, int defaultMode, float restThresh, float resumeThresh, bool restFixEnabled)
        {
            fHours?.SetValue(null, hours);
            fNightFactor?.SetValue(null, nightFactor);
            fDefaultMode?.SetValue(null, defaultMode);
            fRestThresh?.SetValue(null, restThresh);
            fResumeThresh?.SetValue(null, resumeThresh);
            fRestFixEnabled?.SetValue(null, restFixEnabled);
        }

        private static void PreDoSettingsWindow(out SettingsSnap __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || settingsType == null) return;
            __state = ReadCurrent();
        }

        private static void FinDoSettingsWindow(SettingsSnap __state)
        {
            if (!MP.IsInMultiplayer || !__state.Valid) return;
            var after = ReadCurrent();
            // Always revert unsynced UI edits immediately so neither host nor client diverges mid-window
            Apply(__state.Hours, __state.NightFactor, __state.DefaultMode,
                  __state.RestThresh, __state.ResumeThresh, __state.RestFixEnabled);
            if (!SameSnap(__state, after) && MP.IsHosting)
            {
                localConfigBackup = after;
                SyncAlmostThereSettings(after.Hours, after.NightFactor, after.DefaultMode,
                    after.RestThresh, after.ResumeThresh, after.RestFixEnabled);
            }
        }

        private static void PreWriteSettings(Mod __instance, out SettingsSnap __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || MP.IsHosting || __instance == null || !localConfigBackup.Valid) return;
            if (__instance.GetType().FullName != "CaravanDontRest.AlmostThereMod") return;
            // On clients, temporarily restore local config so closing Mod Settings never overwrites local disk settings with session values
            __state = ReadCurrent();
            writingSettings = true;
            Apply(localConfigBackup.Hours, localConfigBackup.NightFactor, localConfigBackup.DefaultMode,
                  localConfigBackup.RestThresh, localConfigBackup.ResumeThresh, localConfigBackup.RestFixEnabled);
        }

        private static void PostWriteSettings(Mod __instance)
        {
            if (!MP.IsInMultiplayer || !MP.IsHosting || __instance == null || settingsType == null) return;
            if (__instance.GetType().FullName != "CaravanDontRest.AlmostThereMod") return;
            var cur = ReadCurrent();
            localConfigBackup = cur;
            SyncAlmostThereSettings(cur.Hours, cur.NightFactor, cur.DefaultMode, cur.RestThresh, cur.ResumeThresh, cur.RestFixEnabled);
        }

        private static void FinWriteSettings(SettingsSnap __state)
        {
            if (!writingSettings) return;
            writingSettings = false;
            var comp = Current.Game?.GetComponent<GameComponent_AlmostThereSessionSettings>();
            if (comp != null && comp.ApplySessionValues())
                return;
            if (__state.Valid)
                Apply(__state.Hours, __state.NightFactor, __state.DefaultMode, __state.RestThresh, __state.ResumeThresh, __state.RestFixEnabled);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncAlmostThereSettings(int hours, float nightFactor, int defaultMode, float restThresh, float resumeThresh, bool restFixEnabled)
        {
            var comp = Current.Game?.GetComponent<GameComponent_AlmostThereSessionSettings>();
            if (comp != null)
            {
                comp.SetAndApply(hours, nightFactor, defaultMode, restThresh, resumeThresh, restFixEnabled);
            }
            else
            {
                CaptureLocalConfigBackup();
                Apply(hours, nightFactor, defaultMode, restThresh, resumeThresh, restFixEnabled);
            }
        }
    }

    public class GameComponent_AlmostThereSessionSettings : GameComponent
    {
        private bool initialized;
        private int hours = 4;
        private float nightFactor = 1f;
        private int defaultMode = 0;
        private float restThresh = 0f;
        private float resumeThresh = 0f;
        private bool restFixEnabled = false;

        public GameComponent_AlmostThereSessionSettings(Game game) { }

        public bool ApplySessionValues()
        {
            if (!initialized || Spider_AlmostThereFork.settingsType == null) return false;
            Spider_AlmostThereFork.CaptureLocalConfigBackup();
            Spider_AlmostThereFork.Apply(hours, nightFactor, defaultMode, restThresh, resumeThresh, restFixEnabled);
            return true;
        }

        public void SetAndApply(int h, float nf, int dm, float rt, float resT, bool rfe)
        {
            initialized = true;
            hours = h; nightFactor = nf; defaultMode = dm;
            restThresh = rt; resumeThresh = resT; restFixEnabled = rfe;
            Spider_AlmostThereFork.CaptureLocalConfigBackup();
            Spider_AlmostThereFork.Apply(hours, nightFactor, defaultMode, restThresh, resumeThresh, restFixEnabled);
        }

        public override void ExposeData()
        {
            if (Spider_AlmostThereFork.settingsType == null) return;
            if (Scribe.mode == LoadSaveMode.Saving && !initialized)
                CaptureFromCurrent();

            Scribe_Values.Look(ref initialized, "at_init", false);
            Scribe_Values.Look(ref hours, "at_hours", 4);
            Scribe_Values.Look(ref nightFactor, "at_nightFactor", 1f);
            Scribe_Values.Look(ref defaultMode, "at_defaultMode", 0);
            Scribe_Values.Look(ref restThresh, "at_restThresh", 0f);
            Scribe_Values.Look(ref resumeThresh, "at_resumeThresh", 0f);
            Scribe_Values.Look(ref restFixEnabled, "at_restFixEnabled", false);

            if (Scribe.mode == LoadSaveMode.PostLoadInit && MP.IsInMultiplayer)
            {
                if (!initialized) CaptureFromCurrent();
                Spider_AlmostThereFork.CaptureLocalConfigBackup();
                Spider_AlmostThereFork.Apply(hours, nightFactor, defaultMode, restThresh, resumeThresh, restFixEnabled);
            }
        }

        private void CaptureFromCurrent()
        {
            initialized = true;
            hours = Spider_AlmostThereFork.fHours != null ? (int)Spider_AlmostThereFork.fHours.GetValue(null) : 4;
            nightFactor = Spider_AlmostThereFork.fNightFactor != null ? (float)Spider_AlmostThereFork.fNightFactor.GetValue(null) : 1f;
            defaultMode = Spider_AlmostThereFork.fDefaultMode != null ? (int)Spider_AlmostThereFork.fDefaultMode.GetValue(null) : 0;
            restThresh = Spider_AlmostThereFork.fRestThresh != null ? (float)Spider_AlmostThereFork.fRestThresh.GetValue(null) : 0f;
            resumeThresh = Spider_AlmostThereFork.fResumeThresh != null ? (float)Spider_AlmostThereFork.fResumeThresh.GetValue(null) : 0f;
            restFixEnabled = Spider_AlmostThereFork.fRestFixEnabled != null && (bool)Spider_AlmostThereFork.fRestFixEnabled.GetValue(null);
        }
    }

    // =========================================================================
    // 2. VOE Delivery Logistics (MrHydralisk.VOEDeliveryLogistics)
    //    - Replaces Outpost delivery gizmo with unsynced FloatMenu mutating deliveryMap/deliveryMapParent
    // =========================================================================
    [MpCompatFor("MrHydralisk.VOEDeliveryLogistics")]
    internal class Spider_VoeDeliveryLogistics
    {
        private const string Tag = "[MPCompat - VOEDeliveryLogistics] ";
        private static Type outpostType, compType;
        private static FieldInfo fDeliveryMap, fDeliveryMapParent;

        public Spider_VoeDeliveryLogistics(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(Spider_VoeDeliveryLogistics);
                outpostType = AccessTools.TypeByName("Outposts.Outpost");
                compType = AccessTools.TypeByName("VOEDeliveryLogistics.WorldObjectComp_OutpostDelivery");
                var patchT = AccessTools.TypeByName("VOEDeliveryLogistics.HarmonyPatches");
                if (outpostType == null || compType == null || patchT == null) return;

                fDeliveryMap = AccessTools.Field(outpostType, "deliveryMap");
                fDeliveryMapParent = AccessTools.Field(compType, "deliveryMapParent");
                var mGizPost = AccessTools.DeclaredMethod(patchT, "Outpost_GetGizmos_Postfix");
                if (mGizPost == null || fDeliveryMap == null || fDeliveryMapParent == null) return;

                MP.RegisterSyncMethod(me, nameof(SyncSetDeliveryTarget));
                h.Patch(mGizPost, postfix: new HarmonyMethod(me, nameof(PostDeliveryGizmos)) { priority = Priority.Last });
                Log.Message($"{Tag}Patched Outpost_GetGizmos_Postfix delivery target sync.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static WorldObjectComp GetDeliveryComp(WorldObject outpost)
        {
            var comps = outpost?.AllComps;
            if (comps == null) return null;
            for (int i = 0; i < comps.Count; i++)
                if (compType.IsInstanceOfType(comps[i])) return comps[i];
            return null;
        }

        // Target: Outpost_GetGizmos_Postfix(ref IEnumerable<Gizmo> __result, Outpost __instance)
        private static void PostDeliveryGizmos(ref IEnumerable<Gizmo> __0, WorldObject __1)
        {
            if (!MP.IsInMultiplayer || __1 == null || __0 == null) return;
            var deliveryLabel = "Outposts.Commands.DeliveryColony.Label".Translate();
            var list = __0 as List<Gizmo> ?? __0.ToList();
            var outpost = __1;
            var comp = GetDeliveryComp(outpost);
            if (comp == null) return;

            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is Command_Action cmd && cmd.defaultLabel == deliveryLabel && cmd.action != null)
                {
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                        {
                            orig();
                            return;
                        }
                        int winBefore = Find.WindowStack?.Windows?.Count ?? 0;
                        orig();
                        var windows = Find.WindowStack?.Windows;
                        if (windows == null || windows.Count <= winBefore || windows[windows.Count - 1] is not FloatMenu menu || menu.options == null)
                            return;

                        for (int k = 0; k < menu.options.Count; k++)
                        {
                            var opt = menu.options[k];
                            if (opt?.action == null) continue;
                            var origOpt = opt.action;
                            opt.action = () =>
                            {
                                if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) { origOpt(); return; }
                                var prevMap = fDeliveryMap.GetValue(outpost) as Map;
                                var prevParent = fDeliveryMapParent.GetValue(comp) as MapParent;
                                origOpt();
                                var newMap = fDeliveryMap.GetValue(outpost) as Map;
                                var newParent = fDeliveryMapParent.GetValue(comp) as MapParent;
                                fDeliveryMap.SetValue(outpost, prevMap);
                                fDeliveryMapParent.SetValue(comp, prevParent);
                                // Guard cross-faction delivery in 2-faction co-op
                                if (newParent != null && newParent.Faction != outpost.Faction)
                                    return;
                                if (newMap != null && newMap.ParentFaction != outpost.Faction)
                                    return;
                                SyncSetDeliveryTarget(outpost, newMap, newParent);
                            };
                        }
                    };
                }
            }
            __0 = list;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetDeliveryTarget(WorldObject outpost, Map deliveryMap, WorldObject deliveryParent)
        {
            if (outpost == null || !outpost.Spawned || !outpostType.IsInstanceOfType(outpost) || outpost.Faction != Faction.OfPlayer)
                return;
            var comp = GetDeliveryComp(outpost);
            if (comp == null) return;
            var mp = deliveryParent as MapParent;
            if (mp != null && mp.Faction != outpost.Faction) return;
            if (deliveryMap != null && deliveryMap.ParentFaction != outpost.Faction) return;
            fDeliveryMap.SetValue(outpost, deliveryMap);
            fDeliveryMapParent.SetValue(comp, mp);
        }
    }

    // =========================================================================
    // 3. VOE Prisoner Patch (bundled in VOE Power Grid & VOE Additional Outposts)
    //    - Unsynced "Take pawn" caravan gizmo on Outpost
    // =========================================================================
    [MpCompatFor("MrHydralisk.VOEPowerGrid")]
    [MpCompatFor("MrHydralisk.VOEAdditionalOutposts")]
    internal class Spider_VoePrisonerPatch
    {
        private const string Tag = "[MPCompat - VOEPrisonerPatch] ";
        private static bool patchedOnce;
        private static Type outpostType;
        private static PropertyInfo pAllPawns;
        private static MethodInfo mRemovePawn;

        public Spider_VoePrisonerPatch(ModContentPack mod)
        {
            if (patchedOnce) return;
            try
            {
                var patchT = AccessTools.TypeByName("VOEPrisonerPatch.HarmonyPatches");
                outpostType = AccessTools.TypeByName("Outposts.Outpost");
                if (patchT == null || outpostType == null) return;

                var mPost = AccessTools.DeclaredMethod(patchT, "Outpost_GetCaravanGizmos_Postfix");
                pAllPawns = AccessTools.Property(outpostType, "AllPawns");
                mRemovePawn = AccessTools.Method(outpostType, "RemovePawn", new[] { typeof(Pawn) });
                if (mPost == null || pAllPawns == null || mRemovePawn == null) return;

                var me = typeof(Spider_VoePrisonerPatch);
                MP.RegisterSyncMethod(me, nameof(SyncTakePawn)).CancelIfAnyArgNull();
                MpCompat.harmony.Patch(mPost, postfix: new HarmonyMethod(me, nameof(PostTakePawnGizmo)) { priority = Priority.Last });
                patchedOnce = true;
                Log.Message($"{Tag}Patched Outpost_GetCaravanGizmos_Postfix Take pawn sync.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        // Target: Outpost_GetCaravanGizmos_Postfix(Caravan caravan, ref IEnumerable<Gizmo> __result, Outpost __instance)
        private static void PostTakePawnGizmo(Caravan __0, ref IEnumerable<Gizmo> __1, WorldObject __2)
        {
            if (!MP.IsInMultiplayer || __2 == null || __0 == null || __1 == null) return;
            var takeLabel = "VOEPrisonerPatch.Commands.TakePawn.Label".Translate();
            var list = __1 as List<Gizmo> ?? __1.ToList();
            var outpost = __2;
            var car = __0;

            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is Command_Action cmd && cmd.defaultLabel == takeLabel)
                {
                    if (outpost.Faction != Faction.OfPlayer || car.Faction != Faction.OfPlayer)
                    {
                        list.RemoveAt(i--);
                        continue;
                    }
                    cmd.action = () =>
                    {
                        var pawns = pAllPawns.GetValue(outpost) as IEnumerable<Pawn>;
                        if (pawns == null) return;
                        var opts = new List<FloatMenuOption>();
                        foreach (var p in pawns)
                        {
                            if (p == null) continue;
                            int pid = p.thingIDNumber;
                            opts.Add(new FloatMenuOption(p.NameFullColored.CapitalizeFirst().Resolve(), () => SyncTakePawn(outpost, car, pid)));
                        }
                        if (opts.Count > 0) Find.WindowStack.Add(new FloatMenu(opts));
                    };
                }
            }
            __1 = list;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncTakePawn(WorldObject outpost, Caravan caravan, int pawnId)
        {
            if (outpost == null || caravan == null || !outpost.Spawned || !caravan.Spawned) return;
            if (!outpostType.IsInstanceOfType(outpost)) return;
            if (outpost.Faction != Faction.OfPlayer || caravan.Faction != Faction.OfPlayer) return;

            var pawns = pAllPawns.GetValue(outpost) as IEnumerable<Pawn>;
            Pawn target = null;
            int count = 0;
            if (pawns != null)
            {
                foreach (var p in pawns)
                {
                    count++;
                    if (p != null && p.thingIDNumber == pawnId) target = p;
                }
            }
            if (target == null || count <= 1) return;

            mRemovePawn.Invoke(outpost, new object[] { target });
            caravan.AddPawnOrItem(target, addCarriedPawnToWorldPawnsIfAny: true);
            if (!target.IsWorldPawn())
                Find.WorldPawns.PassToWorld(target);
        }
    }

    // =========================================================================
    // 4. VOE Power Grid WITab_Outpost_PowerGrid.DoThingRow (+ / - active buildings)
    // =========================================================================
    [MpCompatFor("MrHydralisk.VOEPowerGrid")]
    internal class Spider_VoePowerGridTab
    {
        private const string Tag = "[MPCompat - VOEPowerGridTab] ";
        private static Type gridType, tabType;
        private static PropertyInfo pSelPowerGrid;
        private static FieldInfo fActiveCounter;
        private static MethodInfo mUpdateProducedPower;

        private struct RowSnap
        {
            public bool Active;
            public WorldObject Grid;
            public ThingDef Def;
            public List<ThingDefCountClass> List;
            public bool HadEntry;
            public int PrevCount;
        }

        public Spider_VoePowerGridTab(ModContentPack mod)
        {
            try
            {
                gridType = AccessTools.TypeByName("VOEPowerGrid.Outpost_PowerGrid");
                tabType = AccessTools.TypeByName("VOEPowerGrid.WITab_Outpost_PowerGrid");
                if (gridType == null || tabType == null) return;

                pSelPowerGrid = AccessTools.Property(tabType, "SelPowerGrid");
                fActiveCounter = AccessTools.Field(gridType, "ActiveBuildingsCounter");
                mUpdateProducedPower = AccessTools.Method(gridType, "UpdateProducedPower");
                var mRow = AccessTools.DeclaredMethod(tabType, "DoThingRow");
                if (pSelPowerGrid == null || fActiveCounter == null || mUpdateProducedPower == null || mRow == null) return;

                var me = typeof(Spider_VoePowerGridTab);
                MP.RegisterSyncMethod(me, nameof(SyncSetActiveCount)).CancelIfAnyArgNull();
                MpCompat.harmony.Patch(mRow,
                    prefix: new HarmonyMethod(me, nameof(PreDoThingRow)),
                    finalizer: new HarmonyMethod(me, nameof(FinDoThingRow)));
                Log.Message($"{Tag}Patched WITab_Outpost_PowerGrid.DoThingRow +/- sync.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PreDoThingRow(object __instance, ThingDefCountClass thingDCC, out RowSnap __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || thingDCC?.thingDef == null)
                return;
            var grid = pSelPowerGrid.GetValue(__instance) as WorldObject;
            if (grid == null) return;
            var list = fActiveCounter.GetValue(grid) as List<ThingDefCountClass>;
            if (list == null) return;

            bool had = false;
            int prev = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i]?.thingDef == thingDCC.thingDef)
                {
                    had = true;
                    prev = list[i].count;
                    break;
                }
            }
            __state = new RowSnap { Active = true, Grid = grid, Def = thingDCC.thingDef, List = list, HadEntry = had, PrevCount = prev };
        }

        private static void FinDoThingRow(RowSnap __state)
        {
            if (!__state.Active || __state.List == null) return;
            int idx = -1;
            int cur = 0;
            for (int i = 0; i < __state.List.Count; i++)
            {
                if (__state.List[i]?.thingDef == __state.Def)
                {
                    idx = i;
                    cur = __state.List[i].count;
                    break;
                }
            }
            bool changed = cur != __state.PrevCount;
            // Revert local UI lazy-add and/or +/- mutation
            if (!__state.HadEntry && idx >= 0)
                __state.List.RemoveAt(idx);
            else if (idx >= 0 && changed)
                __state.List[idx].count = __state.PrevCount;

            if (changed)
            {
                mUpdateProducedPower.Invoke(__state.Grid, null);
                SyncSetActiveCount(__state.Grid, __state.Def, cur);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetActiveCount(WorldObject grid, ThingDef def, int newCount)
        {
            if (grid == null || !grid.Spawned || def == null || !gridType.IsInstanceOfType(grid) || grid.Faction != Faction.OfPlayer)
                return;
            var list = fActiveCounter.GetValue(grid) as List<ThingDefCountClass>;
            if (list == null) return;
            ThingDefCountClass entry = null;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i]?.thingDef == def) { entry = list[i]; break; }
            }
            if (entry == null)
            {
                entry = new ThingDefCountClass(def, 0);
                list.Add(entry);
            }
            entry.count = Math.Max(0, newCount);
            mUpdateProducedPower.Invoke(grid, null);
        }
    }

    // =========================================================================
    // 5. These Are Our Lands (asunib.TheseAreOurLands)
    //    - TollStops.Tick runs under Spectator -> Done() traps caravan on map forever!
    //    - TerritoryEvents.CheckBorder / RollInLand run under Spectator!
    //    - BorderBattle.GetFloatMenuOptions shared lambda collision + Tick() awards goodwill to Spectator!
    // =========================================================================
    [MpCompatFor("asunib.TheseAreOurLands")]
    internal class Spider_TheseAreOurLands
    {
        private const string Tag = "[MPCompat - TAOL Spider] ";
        private static FieldInfo fTollWalker, fTollCaptain;
        private static Type borderBattleType;
        private static FieldInfo fBbStarted, fBbFirst, fBbSecond;
        private static MethodInfo mBbJoinable, mBbJoin;
        private static Type joinBattleArrivalType;
        private static ConstructorInfo ctorJoinBattleArrival;

        public Spider_TheseAreOurLands(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(Spider_TheseAreOurLands);
                int patched = 0;

                // 5a. TollStops.Tick(TollStop) — push caravan/walker real player faction
                var tollStopsT = AccessTools.TypeByName("TheseAreOurLands.TollStops");
                var tollStopT = AccessTools.TypeByName("TheseAreOurLands.TollStop");
                if (tollStopsT != null && tollStopT != null)
                {
                    fTollWalker = AccessTools.Field(tollStopT, "walker");
                    fTollCaptain = AccessTools.Field(tollStopT, "captain");
                    var mTick = AccessTools.DeclaredMethod(tollStopsT, "Tick", new[] { tollStopT });
                    if (mTick != null)
                    {
                        h.Patch(mTick,
                            prefix: new HarmonyMethod(me, nameof(PreTollStopTick)),
                            finalizer: new HarmonyMethod(me, nameof(FinPopNull)));
                        patched++;
                    }
                }

                // 5b. TerritoryEvents.CheckBorder & RollInLand — push caravan.Faction
                var teT = AccessTools.TypeByName("TheseAreOurLands.TerritoryEvents");
                if (teT != null)
                {
                    var mCheck = AccessTools.DeclaredMethod(teT, "CheckBorder");
                    var mRoll = AccessTools.DeclaredMethod(teT, "RollInLand");
                    if (mCheck != null)
                    {
                        h.Patch(mCheck, prefix: new HarmonyMethod(me, nameof(PrePushCaravanFaction)), finalizer: new HarmonyMethod(me, nameof(FinPopNull)));
                        patched++;
                    }
                    if (mRoll != null)
                    {
                        h.Patch(mRoll, prefix: new HarmonyMethod(me, nameof(PrePushCaravanFaction)), finalizer: new HarmonyMethod(me, nameof(FinPopNull)));
                        patched++;
                    }
                }

                // 5c. BorderBattle — distinct options for first vs second + push joiningFaction on Tick()
                borderBattleType = AccessTools.TypeByName("TheseAreOurLands.BorderBattle");
                joinBattleArrivalType = AccessTools.TypeByName("TheseAreOurLands.CaravanArrivalAction_JoinBattle");
                if (borderBattleType != null)
                {
                    fBbStarted = AccessTools.Field(borderBattleType, "started");
                    fBbFirst = AccessTools.Field(borderBattleType, "first");
                    fBbSecond = AccessTools.Field(borderBattleType, "second");
                    mBbJoinable = AccessTools.DeclaredMethod(borderBattleType, "Joinable", new[] { typeof(Faction) });
                    mBbJoin = AccessTools.DeclaredMethod(borderBattleType, "Join", new[] { typeof(Caravan), typeof(Faction) });
                    ctorJoinBattleArrival = joinBattleArrivalType?.GetConstructor(new[] { borderBattleType, typeof(Faction) });

                    var mFmo = AccessTools.DeclaredMethod(borderBattleType, "GetFloatMenuOptions", new[] { typeof(Caravan) });
                    if (mFmo != null && fBbStarted != null && fBbFirst != null && fBbSecond != null && mBbJoinable != null && mBbJoin != null)
                    {
                        h.Patch(mFmo, prefix: new HarmonyMethod(me, nameof(PreBorderBattleFmo)) { priority = Priority.First });
                        patched++;
                    }

                    if (mBbJoin != null)
                    {
                        h.Patch(mBbJoin, prefix: new HarmonyMethod(me, nameof(PreRecordBattleFaction)) { priority = Priority.First });
                        patched++;
                    }

                    var mBbTick = AccessTools.DeclaredMethod(borderBattleType, "Tick");
                    if (mBbTick != null)
                    {
                        h.Patch(mBbTick,
                            prefix: new HarmonyMethod(me, nameof(PreBorderBattleTick)),
                            finalizer: new HarmonyMethod(me, nameof(FinPopNull)));
                        patched++;
                    }
                }

                Log.Message($"{Tag}Patched {patched} TAOL multifaction/BorderBattle hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PreTollStopTick(object s, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || s == null) return;
            var walker = fTollWalker?.GetValue(s) as Pawn;
            Faction f = SpiderWorldUtil.IsRealPlayer(walker?.Faction) ? walker.Faction : null;
            if (f == null)
            {
                var cap = fTollCaptain?.GetValue(s) as Pawn;
                f = SpiderWorldUtil.ResolveMapVisitorFaction(cap?.Map);
            }
            __state = SpiderWorldUtil.TryPush(null, f);
        }

        private static void PrePushCaravanFaction(Caravan caravan, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || caravan == null) return;
            __state = SpiderWorldUtil.TryPush(null, caravan.Faction);
        }

        private static void FinPopNull(bool __state) => SpiderWorldUtil.PopIf(null, __state);

        private static void PreRecordBattleFaction(WorldObject __instance, Caravan caravan)
        {
            if (__instance != null && caravan != null && SpiderWorldUtil.IsRealPlayer(caravan.Faction))
                Current.Game?.GetComponent<GameComponent_SpiderWorldState>()?.SetBattleJoiningFaction(__instance.ID, caravan.Faction.loadID);
        }

        private static void PreBorderBattleTick(MapParent __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance == null || !__instance.HasMap) return;
            var f = Current.Game?.GetComponent<GameComponent_SpiderWorldState>()?.GetBattleJoiningFaction(__instance.ID);
            if (!SpiderWorldUtil.IsRealPlayer(f))
                f = SpiderWorldUtil.ResolveMapVisitorFaction(__instance.Map);
            __state = SpiderWorldUtil.TryPush(null, f);
        }

        private static void ExecuteJoinSide(WorldObject battle, Caravan caravan, Faction chosen)
        {
            if (battle == null || caravan == null || chosen == null) return;
            if (caravan.Tile == battle.Tile)
            {
                mBbJoin.Invoke(battle, new object[] { caravan, chosen });
            }
            else if (ctorJoinBattleArrival != null)
            {
                var action = (CaravanArrivalAction)ctorJoinBattleArrival.Invoke(new object[] { battle, chosen });
                caravan.pather.StartPath(battle.Tile, action, repathImmediately: true);
            }
        }

        // Two distinct lambdas (one for first, one for second) so MP17 SyncActions never collides on .FirstOrDefault()
        private static bool PreBorderBattleFmo(WorldObject __instance, Caravan caravan, ref IEnumerable<FloatMenuOption> __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = BorderBattleFmoIter(__instance, caravan);
            return false;
        }

        private static IEnumerable<FloatMenuOption> BorderBattleFmoIter(WorldObject battle, Caravan caravan)
        {
            if (battle == null || caravan == null) yield break;
            if ((bool)fBbStarted.GetValue(battle)) yield break;

            var first = fBbFirst.GetValue(battle) as Faction;
            if (first != null && (bool)mBbJoinable.Invoke(battle, new object[] { first }))
            {
                yield return new FloatMenuOption("TAOL_JoinSide".Translate(first.NameColored), () => ExecuteJoinSide(battle, caravan, first));
            }
            var second = fBbSecond.GetValue(battle) as Faction;
            if (second != null && (bool)mBbJoinable.Invoke(battle, new object[] { second }))
            {
                yield return new FloatMenuOption("TAOL_JoinSide".Translate(second.NameColored), () => ExecuteJoinSide(battle, caravan, second));
            }
        }
    }

    // =========================================================================
    // 6. Fortified Features Framework (AOBA.Framework)
    //    - InterceptRiskUtility.ConfirmOrDefer cancels synced pod/shuttle launches in an infinite loop!
    // =========================================================================
    [MpCompatFor("AOBA.Framework")]
    internal class Spider_FortifiedIntercept
    {
        private const string Tag = "[MPCompat - FortifiedIntercept] ";

        public Spider_FortifiedIntercept(ModContentPack mod)
        {
            try
            {
                var utilT = AccessTools.TypeByName("Fortified.InterceptRiskUtility");
                var mConfirm = utilT != null ? AccessTools.DeclaredMethod(utilT, "ConfirmOrDefer") : null;
                if (mConfirm == null) return;
                MpCompat.harmony.Patch(mConfirm, prefix: new HarmonyMethod(typeof(Spider_FortifiedIntercept), nameof(PreConfirmOrDefer)) { priority = Priority.First });
                Log.Message($"{Tag}Patched InterceptRiskUtility.ConfirmOrDefer for synced launches.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreConfirmOrDefer(ref bool __result)
        {
            if (MP.IsInMultiplayer && MP.IsExecutingSyncCommand)
            {
                __result = true;
                return false;
            }
            return true;
        }
    }

    // =========================================================================
    // 7. Visit Settlements (NinaGoblin.VisitSettlements)
    //    - "Enter Settlement" gizmo runs QueueLongEvent + mapgen unsynced on clicking peer only
    //    - VS_CheckForSettlementTheftOnTrySend mutates goodwill/settlementItems locally on Dialog_FormCaravan.TrySend
    // =========================================================================
    [MpCompatFor("NinaGoblin.VisitSettlements")]
    internal class Spider_VisitSettlements
    {
        private const string Tag = "[MPCompat - VisitSettlements] ";
        private static Type dataCompType;
        private static FieldInfo fMaps, fMapParents, fItems;
        private static MethodInfo mUnfog, mMakeHomeArea, mMakeStructures;

        public Spider_VisitSettlements(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(Spider_VisitSettlements);
                int patched = 0;

                var gizT = AccessTools.TypeByName("VS_GetCaravanGizmos");
                dataCompType = AccessTools.TypeByName("VisitSettlements.WorldComponent_SettlementData");
                if (gizT != null && dataCompType != null)
                {
                    fMaps = AccessTools.Field(dataCompType, "settlementMaps");
                    fMapParents = AccessTools.Field(dataCompType, "settlementMapParents");
                    fItems = AccessTools.Field(dataCompType, "settlementItems");
                    mUnfog = AccessTools.DeclaredMethod(gizT, "Unfog", new[] { typeof(Map) });
                    mMakeHomeArea = AccessTools.DeclaredMethod(gizT, "MakeHomeArea", new[] { typeof(Map), typeof(Settlement) });
                    mMakeStructures = AccessTools.DeclaredMethod(gizT, "MakeStructures", new[] { typeof(Map) });

                    var mGizPost = AccessTools.DeclaredMethod(gizT, "Postfix");
                    if (mGizPost != null && fMaps != null && fMapParents != null && fItems != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncEnterSettlement)).CancelIfAnyArgNull();
                        h.Patch(mGizPost, postfix: new HarmonyMethod(me, nameof(PostEnterSettlementGizmo)) { priority = Priority.Last });
                        patched++;
                    }
                }

                var theftT = AccessTools.TypeByName("VS_CheckForSettlementTheftOnTrySend");
                var mTheftPre = theftT != null ? AccessTools.DeclaredMethod(theftT, "Prefix") : null;
                if (mTheftPre != null)
                {
                    h.Patch(mTheftPre, prefix: new HarmonyMethod(me, nameof(PreBlockUnsyncedTheftCheck)) { priority = Priority.First });
                    patched++;
                }

                Log.Message($"{Tag}Patched {patched} Visit Settlements hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreBlockUnsyncedTheftCheck()
        {
            return !MP.IsInMultiplayer || MP.IsExecutingSyncCommand;
        }

        // Target: VS_GetCaravanGizmos.Postfix(Settlement __instance, Caravan caravan, ref IEnumerable<Gizmo> __result)
        private static void PostEnterSettlementGizmo(Settlement __0, Caravan __1, ref IEnumerable<Gizmo> __2)
        {
            if (!MP.IsInMultiplayer || __0 == null || __1 == null || __2 == null) return;
            var enterLabel = "VS_EnterSettlementLabel".Translate();
            var list = __2 as List<Gizmo> ?? __2.ToList();
            var sett = __0;
            var car = __1;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is Command_Action cmd && cmd.defaultLabel == enterLabel)
                {
                    if (!car.IsPlayerControlled) { list.RemoveAt(i--); continue; }
                    cmd.action = () => SyncEnterSettlement(sett, car);
                }
            }
            __2 = list;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncEnterSettlement(Settlement settlement, Caravan caravan)
        {
            if (settlement == null || caravan == null || !settlement.Spawned || !caravan.Spawned) return;
            if (caravan.Faction != Faction.OfPlayer) return;
            if (settlement.Faction == null || settlement.Faction.HostileTo(caravan.Faction) || settlement.Faction.IsPlayer) return;

            var comp = Find.World?.GetComponent(dataCompType);
            if (comp == null) return;
            var maps = fMaps.GetValue(comp) as IDictionary;
            var parents = fMapParents.GetValue(comp) as IDictionary;
            var items = fItems.GetValue(comp) as HashSet<ThingWithComps>;
            if (maps == null || parents == null || items == null) return;

            int tileKey = settlement.Tile.tileId;
            bool pushed = SpiderWorldUtil.TryPush(null, caravan.Faction);
            try
            {
                if (maps.Contains(tileKey))
                {
                    var map = maps[tileKey] as Map;
                    if (map != null)
                    {
                        CaravanEnterMapUtility.Enter(caravan, map, CaravanEnterMode.Edge);
                        if (MP.IsExecutingSyncCommandIssuedBySelf)
                            CameraJumper.TryJump(new GlobalTargetInfo(map.Center, map));
                    }
                }
                else
                {
                    MapParent mapParent = Find.WorldObjects.MapParentAt(settlement.Tile);
                    if (mapParent == null) return;
                    int mpTileKey = mapParent.Tile.tileId;
                    parents[mpTileKey] = mapParent;
                    Map orGenerateMap = GetOrGenerateMapUtility.GetOrGenerateMap(mapParent.Tile, null);
                    maps[mpTileKey] = orGenerateMap;

                    var inventoryItems = new HashSet<ThingWithComps>();
                    var colonists = orGenerateMap.mapPawns.FreeColonists;
                    for (int i = 0; i < colonists.Count; i++)
                    {
                        var inv = colonists[i]?.inventory?.innerContainer;
                        if (inv == null) continue;
                        for (int j = 0; j < inv.Count; j++)
                            if (inv[j] is ThingWithComps twc) inventoryItems.Add(twc);
                    }

                    var allThings = orGenerateMap.listerThings.AllThings;
                    for (int i = 0; i < allThings.Count; i++)
                    {
                        if (allThings[i] is ThingWithComps t &&
                            (t.def.category == ThingCategory.Item || (t.def.category == ThingCategory.Building && t.def.Minifiable && !inventoryItems.Contains(t))))
                        {
                            items.Add(t);
                            if (t.def.category == ThingCategory.Item)
                                t.SetForbidden(true, warnOnFail: false);
                        }
                    }

                    mUnfog?.Invoke(null, new object[] { orGenerateMap });
                    mMakeHomeArea?.Invoke(null, new object[] { orGenerateMap, settlement });
                    mMakeStructures?.Invoke(null, new object[] { orGenerateMap });
                    mapParent.GetComponent<TimedDetectionRaids>()?.ResetCountdown();
                    CaravanEnterMapUtility.Enter(caravan, orGenerateMap, CaravanEnterMode.Edge);
                    if (MP.IsExecutingSyncCommandIssuedBySelf)
                        CameraJumper.TryJump(new GlobalTargetInfo(orGenerateMap.Center, orGenerateMap));
                }
            }
            catch (Exception ex)
            {
                Log.Error($"{Tag}SyncEnterSettlement failed: {ex}");
                maps.Remove(tileKey);
                parents.Remove(tileKey);
            }
            finally
            {
                SpiderWorldUtil.PopIf(null, pushed);
            }
        }
    }

    // =========================================================================
    // 8. Better Traders Guild (shunter.bettertradersguild)
    //    - TradersGuildHelper.OpenTradeDialog called on UI thread bypasses MpTradeSession!
    // =========================================================================
    [MpCompatFor("shunter.bettertradersguild")]
    internal class Spider_BetterTradersGuild
    {
        private const string Tag = "[MPCompat - BetterTradersGuild] ";
        private static MethodInfo mFindNegotiator;

        public Spider_BetterTradersGuild(ModContentPack mod)
        {
            try
            {
                var helperT = AccessTools.TypeByName("BetterTradersGuild.TradersGuildHelper");
                var mOpen = helperT != null ? AccessTools.DeclaredMethod(helperT, "OpenTradeDialog", new[] { typeof(Caravan), typeof(Settlement) }) : null;
                mFindNegotiator = helperT != null ? AccessTools.DeclaredMethod(helperT, "FindNegotiator", new[] { typeof(Caravan), typeof(Settlement) }) : null;
                if (mOpen == null || mFindNegotiator == null) return;

                var me = typeof(Spider_BetterTradersGuild);
                MP.RegisterSyncMethod(me, nameof(SyncOpenTradeDialog)).CancelIfAnyArgNull();
                MpCompat.harmony.Patch(mOpen, prefix: new HarmonyMethod(me, nameof(PreOpenTradeDialog)) { priority = Priority.First });
                Log.Message($"{Tag}Patched TradersGuildHelper.OpenTradeDialog sync.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreOpenTradeDialog(Caravan caravan, Settlement settlement)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;
            if (caravan == null || settlement == null) return false;
            SyncOpenTradeDialog(caravan, settlement);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncOpenTradeDialog(Caravan caravan, Settlement settlement)
        {
            if (caravan == null || settlement == null || !caravan.Spawned || !settlement.Spawned) return;
            if (caravan.Faction != Faction.OfPlayer) return;
            var pawn = mFindNegotiator.Invoke(null, new object[] { caravan, settlement }) as Pawn;
            if (pawn == null) return;
            if (MP.IsExecutingSyncCommandIssuedBySelf)
                CameraJumper.TryJumpAndSelect(caravan, CameraJumper.MovementMode.Cut);
            Find.WindowStack.Add(new Dialog_Trade(pawn, settlement));
        }
    }

    // =========================================================================
    // 9. Worksites Expanded (godsfathermixtape.worksitesexpanded)
    //    - BlackguardHandler.ShowWarningAndAttack opens unsynced confirmation dialog inside Arrived()
    // =========================================================================
    [MpCompatFor("godsfathermixtape.worksitesexpanded")]
    internal class Spider_WorksitesBlackguard
    {
        private const string Tag = "[MPCompat - WorksitesBlackguard] ";
        private static MethodInfo mApplyPenalty;

        public Spider_WorksitesBlackguard(ModContentPack mod)
        {
            try
            {
                var bgT = AccessTools.TypeByName("MiningOutpost.Parley.BlackguardHandler");
                var mShow = bgT != null ? AccessTools.DeclaredMethod(bgT, "ShowWarningAndAttack") : null;
                mApplyPenalty = bgT != null ? AccessTools.DeclaredMethod(bgT, "ApplyBlackguardPenalty") : null;
                if (mShow == null || mApplyPenalty == null) return;
                MpCompat.harmony.Patch(mShow, prefix: new HarmonyMethod(typeof(Spider_WorksitesBlackguard), nameof(PreShowWarningAndAttack)) { priority = Priority.First });
                Log.Message($"{Tag}Patched BlackguardHandler.ShowWarningAndAttack inline in MP.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreShowWarningAndAttack(Caravan caravan, Site site, Action onConfirmAttack)
        {
            if (!MP.IsInMultiplayer) return true;
            bool pushed = SpiderWorldUtil.TryPush(null, caravan?.Faction);
            try
            {
                mApplyPenalty.Invoke(null, null);
                onConfirmAttack?.Invoke();
            }
            finally { SpiderWorldUtil.PopIf(null, pushed); }
            return false;
        }
    }

    // =========================================================================
    // 10. Vehicle Framework (SmashPhil.VehicleFramework)
    //     - VehicleCaravan_PathFollower.Paused unsynced
    //     - VehicleCaravan.Repairing unsynced
    //     - Dialog_StashVehicle.TransferPawns unsynced + StashedVehicle missing SetFaction / CanVisit faction check
    //     - Ext_Thing.TransferToVehicle / CancelTransferToAnyVehicle unsynced
    // =========================================================================
    [MpCompatFor("SmashPhil.VehicleFramework")]
    internal class Spider_VehicleFramework
    {
        private const string Tag = "[MPCompat - VehicleFramework Spider] ";
        private static Type vcType, vpType, stashDlgType, stashedType, stashArrivalType, vehiclePawnType;
        private static FieldInfo fVpCaravan, fVcPather, fDlgCaravan, fDlgTransferables;
        private static PropertyInfo pRepairing;
        private static MethodInfo mDlgCalc, mStashedCreate, mTransferToVehicle, mCancelTransfer;

        public Spider_VehicleFramework(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(Spider_VehicleFramework);
                int patched = 0;

                vcType = AccessTools.TypeByName("Vehicles.World.VehicleCaravan");
                vpType = AccessTools.TypeByName("Vehicles.World.VehicleCaravan_PathFollower");
                stashDlgType = AccessTools.TypeByName("Vehicles.World.Dialog_StashVehicle");
                stashedType = AccessTools.TypeByName("Vehicles.World.StashedVehicle");
                stashArrivalType = AccessTools.TypeByName("Vehicles.World.CaravanArrivalAction_StashedVehicle");
                vehiclePawnType = AccessTools.TypeByName("Vehicles.VehiclePawn");

                if (vcType != null && vpType != null)
                {
                    fVpCaravan = AccessTools.Field(vpType, "caravan");
                    fVcPather = AccessTools.Field(vcType, "vehiclePather");
                    var setPaused = AccessTools.PropertySetter(vpType, "Paused");
                    if (fVpCaravan != null && fVcPather != null && setPaused != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncVehicleCaravanPaused)).CancelIfAnyArgNull();
                        h.Patch(setPaused, prefix: new HarmonyMethod(me, nameof(PreSetVehiclePaused)) { priority = Priority.First });
                        patched++;
                    }
                }

                if (vcType != null)
                {
                    pRepairing = AccessTools.Property(vcType, "Repairing");
                    var setRepair = pRepairing?.GetSetMethod(true);
                    var fRepair = AccessTools.Field(vcType, "repairing");
                    // VehicleCaravan.GetGizmos mutates repairing field directly via lambda! Also catch setter + gizmo lambda.
                    if (setRepair != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncVehicleCaravanRepairing)).CancelIfAnyArgNull();
                        h.Patch(setRepair, prefix: new HarmonyMethod(me, nameof(PreSetVehicleRepairing)) { priority = Priority.First });
                        patched++;
                    }
                    var mGiz = AccessTools.DeclaredMethod(vcType, "GetGizmos");
                    if (mGiz != null && fRepair != null)
                    {
                        if (setRepair == null) MP.RegisterSyncMethod(me, nameof(SyncVehicleCaravanRepairing)).CancelIfAnyArgNull();
                        h.Patch(mGiz, postfix: new HarmonyMethod(me, nameof(PostVehicleCaravanGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                if (stashDlgType != null && stashedType != null && vcType != null)
                {
                    fDlgCaravan = AccessTools.Field(stashDlgType, "caravan");
                    fDlgTransferables = AccessTools.Field(stashDlgType, "transferables");
                    mDlgCalc = AccessTools.DeclaredMethod(stashDlgType, "CalculateAndRecacheTransferables");
                    mStashedCreate = AccessTools.DeclaredMethod(stashedType, "Create");
                    var mTransferPawns = AccessTools.DeclaredMethod(stashDlgType, "TransferPawns");
                    if (fDlgCaravan != null && fDlgTransferables != null && mDlgCalc != null && mStashedCreate != null && mTransferPawns != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncStashVehicle));
                        h.Patch(mTransferPawns, prefix: new HarmonyMethod(me, nameof(PreStashTransferPawns)) { priority = Priority.First });
                        patched++;
                    }
                }

                if (stashArrivalType != null)
                {
                    var mCanVisit = AccessTools.DeclaredMethod(stashArrivalType, "CanVisit", new[] { typeof(Caravan), stashedType });
                    if (mCanVisit != null)
                    {
                        h.Patch(mCanVisit, postfix: new HarmonyMethod(me, nameof(PostStashedCanVisit)));
                        patched++;
                    }
                }

                var extThingT = AccessTools.TypeByName("Vehicles.Ext_Thing");
                if (extThingT != null && vehiclePawnType != null)
                {
                    mTransferToVehicle = AccessTools.DeclaredMethod(extThingT, "TransferToVehicle", new[] { typeof(IEnumerable<Thing>), vehiclePawnType });
                    mCancelTransfer = AccessTools.DeclaredMethod(extThingT, "CancelTransferToAnyVehicle", new[] { typeof(Thing) });
                    if (mTransferToVehicle != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncTransferToVehicle)).CancelIfAnyArgNull();
                        h.Patch(mTransferToVehicle, prefix: new HarmonyMethod(me, nameof(PreTransferToVehicle)) { priority = Priority.First });
                        patched++;
                    }
                    if (mCancelTransfer != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncCancelTransferToVehicle)).CancelIfAnyArgNull();
                        h.Patch(mCancelTransfer, prefix: new HarmonyMethod(me, nameof(PreCancelTransferToVehicle)) { priority = Priority.First });
                        patched++;
                    }
                }

                Log.Message($"{Tag}Patched {patched} Vehicle Framework hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreSetVehiclePaused(object __instance, bool value)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            if (fVpCaravan?.GetValue(__instance) is not Caravan c) return true;
            SyncVehicleCaravanPaused(c, value);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncVehicleCaravanPaused(Caravan caravan, bool paused)
        {
            if (caravan == null || !caravan.Spawned || caravan.Faction != Faction.OfPlayer || !vcType.IsInstanceOfType(caravan)) return;
            var vp = fVcPather?.GetValue(caravan);
            if (vp != null) AccessTools.PropertySetter(vpType, "Paused")?.Invoke(vp, new object[] { paused });
        }

        private static bool PreSetVehicleRepairing(Caravan __instance, bool value)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            SyncVehicleCaravanRepairing(__instance, value);
            return false;
        }

        private static IEnumerable<Gizmo> PostVehicleCaravanGizmos(IEnumerable<Gizmo> __result, Caravan __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || __result == null) return __result;
            var repairLabel = "VF_ToggleRepairVehicle".Translate();
            var fRepair = AccessTools.Field(vcType, "repairing");
            var list = __result.ToList();
            var car = __instance;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is Command_Toggle tog && tog.defaultLabel == repairLabel && fRepair != null)
                {
                    tog.toggleAction = () =>
                    {
                        bool cur = (bool)fRepair.GetValue(car);
                        SyncVehicleCaravanRepairing(car, !cur);
                    };
                }
            }
            return list;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncVehicleCaravanRepairing(Caravan caravan, bool repairing)
        {
            if (caravan == null || !caravan.Spawned || caravan.Faction != Faction.OfPlayer || !vcType.IsInstanceOfType(caravan)) return;
            if (pRepairing?.CanWrite == true)
                pRepairing.SetValue(caravan, repairing);
            else
                AccessTools.Field(vcType, "repairing")?.SetValue(caravan, repairing);
        }

        private static bool PreStashTransferPawns(object __instance, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            var car = fDlgCaravan.GetValue(__instance) as Caravan;
            var trs = fDlgTransferables.GetValue(__instance) as List<TransferableOneWay>;
            if (car == null || trs == null) return false;
            var thingIds = new List<int>();
            var counts = new List<int>();
            for (int i = 0; i < trs.Count; i++)
            {
                if (trs[i].HasAnyThing && trs[i].CountToTransfer > 0)
                {
                    thingIds.Add(trs[i].AnyThing.thingIDNumber);
                    counts.Add(trs[i].CountToTransfer);
                }
            }
            SyncStashVehicle(car, thingIds, counts);
            __result = true;
            return false;
        }

        private static TransferableOneWay FindTransferableByThingId(List<TransferableOneWay> trs, int thingId)
        {
            for (int i = 0; i < trs.Count; i++)
            {
                var tr = trs[i];
                if (!tr.HasAnyThing) continue;
                if (tr.AnyThing.thingIDNumber == thingId) return tr;
                var things = tr.things;
                if (things != null)
                {
                    for (int j = 0; j < things.Count; j++)
                        if (things[j]?.thingIDNumber == thingId) return tr;
                }
            }
            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncStashVehicle(Caravan caravan, List<int> thingIds, List<int> counts)
        {
            if (caravan == null || !caravan.Spawned || caravan.Faction != Faction.OfPlayer || !vcType.IsInstanceOfType(caravan)) return;
            if (thingIds == null || counts == null) return;

            var ctor = stashDlgType.GetConstructor(new[] { vcType });
            if (ctor == null) return;
            var dlg = ctor.Invoke(new object[] { caravan });
            mDlgCalc.Invoke(dlg, null);
            var trs = fDlgTransferables.GetValue(dlg) as List<TransferableOneWay>;
            if (trs == null) return;
            int n = Math.Min(thingIds.Count, counts.Count);
            for (int k = 0; k < n; k++)
            {
                var tr = FindTransferableByThingId(trs, thingIds[k]);
                if (tr != null && counts[k] > 0)
                    tr.ForceTo(Math.Min(counts[k], tr.MaxCount));
            }
            var args = new object[] { caravan, null, trs };
            var stashed = mStashedCreate.Invoke(null, args) as WorldObject;
            if (stashed != null && stashed.Faction == null)
                stashed.SetFaction(caravan.Faction);
        }

        private static void PostStashedCanVisit(Caravan caravan, WorldObject stashedVehicle, ref FloatMenuAcceptanceReport __result)
        {
            if (!MP.IsInMultiplayer || !__result || caravan == null || stashedVehicle == null) return;
            if (stashedVehicle.Faction != null && stashedVehicle.Faction != caravan.Faction)
                __result = false;
        }

        private static bool PreTransferToVehicle(IEnumerable<Thing> things, Pawn vehicle)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            if (things == null || vehicle == null) return false;
            var list = things.Where(t => t != null && !t.Destroyed).ToList();
            if (list.Count == 0) return false;
            SyncTransferToVehicle(list, vehicle);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncTransferToVehicle(List<Thing> things, Pawn vehicle)
        {
            if (things == null || vehicle == null || vehicle.Destroyed || !vehiclePawnType.IsInstanceOfType(vehicle)) return;
            if (vehicle.Faction != Faction.OfPlayer) return;
            mTransferToVehicle.Invoke(null, new object[] { things, vehicle });
        }

        private static bool PreCancelTransferToVehicle(Thing thing)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            if (thing == null) return false;
            SyncCancelTransferToVehicle(thing);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncCancelTransferToVehicle(Thing thing)
        {
            if (thing == null || thing.Destroyed) return;
            mCancelTransfer.Invoke(null, new object[] { thing });
        }
    }

    // =========================================================================
    // 11. MIM - WH40k Core (emitbreaker.MIM.WH40k.Core)
    //     - VehicleCaravanCargo.Move unsynced
    // =========================================================================
    [MpCompatFor("emitbreaker.MIM.WH40k.Core")]
    internal class Spider_Mim40kCargo
    {
        private const string Tag = "[MPCompat - MIM40kCargo] ";
        private static MethodInfo mMove;

        public Spider_Mim40kCargo(ModContentPack mod)
        {
            try
            {
                var cargoT = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.VehicleCaravanCargo");
                mMove = cargoT != null ? AccessTools.DeclaredMethod(cargoT, "Move", new[] { typeof(Caravan), typeof(Pawn), typeof(Pawn), typeof(Thing), typeof(int) }) : null;
                if (mMove == null) return;
                var me = typeof(Spider_Mim40kCargo);
                MP.RegisterSyncMethod(me, nameof(SyncMoveCargo)).CancelIfAnyArgNull();
                MpCompat.harmony.Patch(mMove, prefix: new HarmonyMethod(me, nameof(PreMoveCargo)) { priority = Priority.First });
                Log.Message($"{Tag}Patched VehicleCaravanCargo.Move sync.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreMoveCargo(Caravan caravan, Pawn source, Pawn dest, Thing item, int count)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            if (caravan == null || source == null || dest == null || item == null || count < 1) return false;
            SyncMoveCargo(caravan, source, dest, item.thingIDNumber, count);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncMoveCargo(Caravan caravan, Pawn source, Pawn dest, int itemId, int count)
        {
            if (caravan == null || !caravan.Spawned || caravan.Faction != Faction.OfPlayer || source == null || dest == null) return;
            var inv = source.inventory?.innerContainer;
            if (inv == null) return;
            Thing item = null;
            for (int i = 0; i < inv.Count; i++)
                if (inv[i]?.thingIDNumber == itemId) { item = inv[i]; break; }
            if (item == null) return;
            mMove.Invoke(null, new object[] { caravan, source, dest, item, count });
        }
    }

    // =========================================================================
    // 12. Rails and Roads of the Rim (Mlie.RailsAndRoadsOfTheRim)
    //     - RoadConstructionSite.MoveWorkersToNextLeg uses GetPlayerControlledCaravansAt (Faction.OfPlayer)
    //     - WorldComponent_FactionRoadConstructionHelp.HelpFinished uses Faction.OfPlayer under null-faction site tick
    // =========================================================================
    [MpCompatFor("Mlie.RailsAndRoadsOfTheRim")]
    internal class Spider_RailsAndRoads
    {
        private const string Tag = "[MPCompat - RailsAndRoads Spider] ";
        private static Type arrivalStartWorkType;
        private static ConstructorInfo ctorArrivalStartWork;

        public Spider_RailsAndRoads(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(Spider_RailsAndRoads);
                int patched = 0;

                var siteT = AccessTools.TypeByName("RailsAndRoadsOfTheRim.RoadConstructionSite");
                arrivalStartWorkType = AccessTools.TypeByName("RailsAndRoadsOfTheRim.CaravanArrivalAction_StartWorkingOnRoad");
                ctorArrivalStartWork = arrivalStartWorkType?.GetConstructor(new[] { siteT });
                var mMoveWorkers = siteT != null ? AccessTools.DeclaredMethod(siteT, "MoveWorkersToNextLeg", new[] { typeof(int) }) : null;
                if (mMoveWorkers != null && ctorArrivalStartWork != null)
                {
                    h.Patch(mMoveWorkers, prefix: new HarmonyMethod(me, nameof(PreMoveWorkersToNextLeg)) { priority = Priority.First });
                    patched++;
                }

                var helpT = AccessTools.TypeByName("RailsAndRoadsOfTheRim.WorldComponent_FactionRoadConstructionHelp");
                if (helpT != null)
                {
                    var mStart = AccessTools.DeclaredMethod(helpT, "StartHelping");
                    var mFinish = AccessTools.DeclaredMethod(helpT, "HelpFinished", new[] { typeof(Faction) });
                    if (mStart != null) { h.Patch(mStart, prefix: new HarmonyMethod(me, nameof(PreStartHelping))); patched++; }
                    if (mFinish != null)
                    {
                        h.Patch(mFinish,
                            prefix: new HarmonyMethod(me, nameof(PreHelpFinished)),
                            finalizer: new HarmonyMethod(me, nameof(FinPopNull)));
                        patched++;
                    }
                }

                Log.Message($"{Tag}Patched {patched} Rails & Roads multifaction hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreMoveWorkersToNextLeg(WorldObject __instance, int fromTile)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            var caravans = Find.WorldObjects?.Caravans;
            if (caravans == null) return false;
            for (int i = 0; i < caravans.Count; i++)
            {
                var c = caravans[i];
                if (c != null && c.Spawned && c.Tile == fromTile && SpiderWorldUtil.IsRealPlayer(c.Faction))
                {
                    var action = (CaravanArrivalAction)ctorArrivalStartWork.Invoke(new object[] { __instance });
                    c.pather.StartPath(__instance.Tile, action, repathImmediately: true);
                }
            }
            return false;
        }

        private static void PreStartHelping(Faction faction)
        {
            if (faction != null && SpiderWorldUtil.IsRealPlayer(Faction.OfPlayer))
                Current.Game?.GetComponent<GameComponent_SpiderWorldState>()?.SetHelpRequester(faction.loadID, Faction.OfPlayer.loadID);
        }

        private static void PreHelpFinished(Faction faction, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || faction == null) return;
            var f = Current.Game?.GetComponent<GameComponent_SpiderWorldState>()?.GetHelpRequester(faction.loadID);
            if (!SpiderWorldUtil.IsRealPlayer(f))
                f = FullCust3.LowestRealPlayer();
            __state = SpiderWorldUtil.TryPush(null, f);
        }

        private static void FinPopNull(bool __state) => SpiderWorldUtil.PopIf(null, __state);
    }

    // =========================================================================
    // 13. VEF World (OskarPotocki.VanillaFactionsExpanded.Core)
    //     - CaravanArrivalAction_UseDoorTeleporter missing parameterless ctor + HashSet order + SyncAction collision
    //     - MovingBase.Attack unsynced + CaravanArrivalAction_MovingBase missing ExposeData
    // =========================================================================
    [MpCompatFor("OskarPotocki.VanillaFactionsExpanded.Core")]
    internal class Spider_VefWorld
    {
        private const string Tag = "[MPCompat - VEF World] ";
        private static Type doorT, doorMgrT, doorArrivalT, movingBaseT, mbArrivalT;
        private static PropertyInfo pDoorMgrInst, pDoorList;
        private static FieldInfo fDoorOrigin, fDoorDest, fMbArrivalBase, fSyncActionsWantOriginal;
        private static MethodInfo mMbAttackNow;
        private static ConstructorInfo ctorDoorArrival;

        public Spider_VefWorld(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(Spider_VefWorld);
                int patched = 0;

                // 13a. DoorTeleporter
                doorT = AccessTools.TypeByName("VEF.Buildings.DoorTeleporter");
                doorMgrT = AccessTools.TypeByName("VEF.Buildings.WorldComponent_DoorTeleporterManager");
                doorArrivalT = AccessTools.TypeByName("VEF.Buildings.CaravanArrivalAction_UseDoorTeleporter");
                var doorPatchT = AccessTools.TypeByName("VEF.Buildings.DoorTeleporterPatches");
                var syncActionsT = AccessTools.TypeByName("Multiplayer.Client.SyncActions");
                fSyncActionsWantOriginal = syncActionsT != null ? AccessTools.Field(syncActionsT, "wantOriginal") : null;
                if (doorT != null && doorMgrT != null && doorArrivalT != null && doorPatchT != null)
                {
                    pDoorMgrInst = AccessTools.Property(doorMgrT, "Instance");
                    pDoorList = AccessTools.Property(doorMgrT, "DoorTeleporters");
                    fDoorOrigin = AccessTools.Field(doorArrivalT, "Use");
                    fDoorDest = AccessTools.Field(doorArrivalT, "Target");
                    ctorDoorArrival = doorArrivalT.GetConstructor(new[] { doorT, doorT });

                    if (fDoorOrigin != null && fDoorDest != null)
                    {
                        MP.RegisterSyncWorker<CaravanArrivalAction>(SyncDoorArrivalWorker, doorArrivalT, shouldConstruct: false);
                        patched++;
                    }
                    var mFmo = AccessTools.DeclaredMethod(doorPatchT, "VanillaExpandedFramework_Settlement_GetFloatOptions_Postfix");
                    var mSettFmo = AccessTools.DeclaredMethod(typeof(Settlement), nameof(Settlement.GetFloatMenuOptions), new[] { typeof(Caravan) });
                    if (mFmo != null && mSettFmo != null && pDoorMgrInst != null && pDoorList != null && ctorDoorArrival != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncUseDoorTeleporter)).CancelIfAnyArgNull();
                        // Skip VEF's void postfix cleanly in MP (leaves incoming ref options untouched)
                        h.Patch(mFmo, prefix: new HarmonyMethod(me, nameof(SkipDoorTeleporterPatchInMp)) { priority = Priority.First });
                        // Append sorted faction-filtered synced options AFTER MP17's SyncAction1_Postfix (MpPriority.MpLast = Priority.Last - 2)
                        h.Patch(mSettFmo, postfix: new HarmonyMethod(me, nameof(PostSettlementDoorOptions)) { priority = Priority.Last - 10 });
                        patched++;
                    }
                }

                // 13b. MovingBase.Attack + CaravanArrivalAction_MovingBase.ExposeData
                movingBaseT = AccessTools.TypeByName("VEF.Planet.MovingBase");
                mbArrivalT = AccessTools.TypeByName("VEF.Planet.CaravanArrivalAction_MovingBase");
                if (movingBaseT != null)
                {
                    var mAttack = AccessTools.DeclaredMethod(movingBaseT, "Attack", new[] { typeof(Caravan) });
                    mMbAttackNow = AccessTools.DeclaredMethod(movingBaseT, "AttackNow", new[] { typeof(Caravan) });
                    if (mAttack != null && mMbAttackNow != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncMovingBaseAttack)).CancelIfAnyArgNull();
                        h.Patch(mAttack, prefix: new HarmonyMethod(me, nameof(PreMovingBaseAttack)) { priority = Priority.First });
                        patched++;
                    }
                }
                if (mbArrivalT != null)
                {
                    fMbArrivalBase = AccessTools.Field(mbArrivalT, "movingBase");
                    var mBaseExp = AccessTools.DeclaredMethod(typeof(CaravanArrivalAction), nameof(CaravanArrivalAction.ExposeData));
                    if (fMbArrivalBase != null && mBaseExp != null)
                    {
                        h.Patch(mBaseExp, postfix: new HarmonyMethod(me, nameof(PostMovingBaseArrivalExpose)));
                        patched++;
                    }
                }

                Log.Message($"{Tag}Patched {patched} VEF DoorTeleporter/MovingBase hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static Thing FindDoorById(int id)
        {
            var mgr = pDoorMgrInst?.GetValue(null);
            if (mgr == null || pDoorList?.GetValue(mgr) is not IEnumerable doors) return null;
            foreach (var obj in doors)
                if (obj is Thing t && t.thingIDNumber == id) return t;
            return null;
        }

        private static void SyncDoorArrivalWorker(SyncWorker sync, ref CaravanArrivalAction action)
        {
            if (sync.isWriting)
            {
                var orig = fDoorOrigin.GetValue(action) as Thing;
                var dest = fDoorDest.GetValue(action) as Thing;
                sync.Write(orig?.thingIDNumber ?? -1);
                sync.Write(dest?.thingIDNumber ?? -1);
            }
            else
            {
                int origId = sync.Read<int>();
                int destId = sync.Read<int>();
                var inst = (CaravanArrivalAction)FormatterServices.GetUninitializedObject(doorArrivalT);
                fDoorOrigin.SetValue(inst, origId >= 0 ? FindDoorById(origId) : null);
                fDoorDest.SetValue(inst, destId >= 0 ? FindDoorById(destId) : null);
                action = inst;
            }
        }

        private static bool SkipDoorTeleporterPatchInMp() => !MP.IsInMultiplayer;

        private static void PostSettlementDoorOptions(Settlement __instance, Caravan caravan, ref IEnumerable<FloatMenuOption> __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return;
            if (fSyncActionsWantOriginal == null || (bool)fSyncActionsWantOriginal.GetValue(null)) return;
            if (__instance == null || !__instance.HasMap || caravan == null || __result == null) return;
            __result = AppendDoorOptions(__result, __instance, caravan);
        }

        private static IEnumerable<FloatMenuOption> AppendDoorOptions(IEnumerable<FloatMenuOption> baseOptions, Settlement settlement, Caravan caravan)
        {
            foreach (var opt in baseOptions)
                yield return opt;

            var mgr = pDoorMgrInst.GetValue(null);
            if (mgr == null || pDoorList.GetValue(mgr) is not IEnumerable doors) yield break;

            Thing origin = null;
            var seenMaps = new HashSet<Map>();
            var dests = new List<Thing>();
            foreach (var obj in doors)
            {
                if (obj is not Thing t || t.Destroyed || t.Map == null) continue;
                if (t.Faction != caravan.Faction) continue;
                if (t.Map == settlement.Map)
                {
                    if (origin == null || t.thingIDNumber < origin.thingIDNumber) origin = t;
                }
                else if (seenMaps.Add(t.Map))
                {
                    dests.Add(t);
                }
            }
            if (origin == null || dests.Count == 0) yield break;
            dests.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));

            int origId = origin.thingIDNumber;
            for (int i = 0; i < dests.Count; i++)
            {
                var d = dests[i];
                int destId = d.thingIDNumber;
                string label = "VEF.TeleportTo".Translate(d.LabelCap);
                yield return new FloatMenuOption(label, () => SyncUseDoorTeleporter(caravan, origId, destId));
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncUseDoorTeleporter(Caravan caravan, int originId, int destId)
        {
            if (caravan == null || !caravan.Spawned || caravan.Faction != Faction.OfPlayer) return;
            var orig = FindDoorById(originId);
            var dest = FindDoorById(destId);
            if (orig == null || dest == null || orig.Map == null || dest.Map == null) return;
            if (orig.Faction != caravan.Faction || dest.Faction != caravan.Faction) return;
            var arrival = (CaravanArrivalAction)ctorDoorArrival.Invoke(new object[] { orig, dest });
            if (caravan.Tile == orig.Map.Tile)
                arrival.Arrived(caravan);
            else
                caravan.pather.StartPath(orig.Map.Tile, arrival, repathImmediately: true);
        }

        private static bool PreMovingBaseAttack(WorldObject __instance, Caravan caravan)
        {
            if (!MP.IsInMultiplayer) return true;
            if (MP.InInterface && !MP.IsExecutingSyncCommand)
            {
                SyncMovingBaseAttack(__instance, caravan);
                return false;
            }
            // In synced/sim execution, run AttackNow inline (skip QueueLongEvent)
            mMbAttackNow.Invoke(__instance, new object[] { caravan });
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncMovingBaseAttack(WorldObject movingBase, Caravan caravan)
        {
            if (movingBase == null || !movingBase.Spawned || caravan == null || !caravan.Spawned) return;
            if (!movingBaseT.IsInstanceOfType(movingBase) || caravan.Faction != Faction.OfPlayer) return;
            mMbAttackNow.Invoke(movingBase, new object[] { caravan });
        }

        private static void PostMovingBaseArrivalExpose(object __instance)
        {
            if (__instance == null || mbArrivalT == null || fMbArrivalBase == null || !mbArrivalT.IsInstanceOfType(__instance)) return;
            var wo = fMbArrivalBase.GetValue(__instance) as WorldObject;
            Scribe_References.Look(ref wo, "mp_movingBase");
            if (Scribe.mode == LoadSaveMode.ResolvingCrossRefs && wo != null && movingBaseT != null && movingBaseT.IsInstanceOfType(wo))
                fMbArrivalBase.SetValue(__instance, wo);
        }
    }

    // =========================================================================
    // 14. VFE Medieval 2 (OskarPotocki.VFE.Medieval2)
    //     - MerchantGuild.CheckDefeated checks Faction == Faction.OfPlayer (always true in MP!)
    //     - MerchantGuild.Goods lazily calls RegenerateStock() on UI open -> instant Rand/ID desync!
    // =========================================================================
    [MpCompatFor("OskarPotocki.VFE.Medieval2")]
    internal class Spider_VfeMedieval2
    {
        private const string Tag = "[MPCompat - VFEM2 Spider] ";
        private static FieldInfo fStock;
        private static MethodInfo mRegenStock;

        public Spider_VfeMedieval2(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(Spider_VfeMedieval2);
                var mgT = AccessTools.TypeByName("VFEMedieval.MerchantGuild");
                if (mgT == null) return;
                int patched = 0;

                var mCheck = AccessTools.DeclaredMethod(mgT, "CheckDefeated");
                if (mCheck != null)
                {
                    h.Patch(mCheck,
                        prefix: new HarmonyMethod(me, nameof(PreCheckDefeated)),
                        finalizer: new HarmonyMethod(me, nameof(FinPopNull)));
                    patched++;
                }

                fStock = AccessTools.Field(mgT, "stock");
                mRegenStock = AccessTools.DeclaredMethod(mgT, "RegenerateStock");
                var mGoods = AccessTools.PropertyGetter(mgT, "Goods");
                var mStay = AccessTools.DeclaredMethod(mgT, "StayInPlace");
                if (fStock != null && mRegenStock != null)
                {
                    if (mStay != null)
                    {
                        h.Patch(mStay, postfix: new HarmonyMethod(me, nameof(PostStayInPlace)));
                        patched++;
                    }
                    if (mGoods != null)
                    {
                        h.Patch(mGoods, prefix: new HarmonyMethod(me, nameof(PreGetGoods)) { priority = Priority.First });
                        patched++;
                    }
                }

                Log.Message($"{Tag}Patched {patched} MerchantGuild hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PreCheckDefeated(MapParent __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance == null || !__instance.HasMap) return;
            var f = SpiderWorldUtil.ResolveMapVisitorFaction(__instance.Map);
            __state = SpiderWorldUtil.TryPush(null, f);
        }

        private static void FinPopNull(bool __state) => SpiderWorldUtil.PopIf(null, __state);

        // Pre-generate stock deterministically during world simulation when the guild stops
        private static void PostStayInPlace(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            if (fStock.GetValue(__instance) == null)
                mRegenStock.Invoke(__instance, null);
        }

        // Never run RegenerateStock() (which consumes Rand & allocates ThingIDs) from unsynced UI
        private static bool PreGetGoods(object __instance, ref IEnumerable<Thing> __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            if (fStock.GetValue(__instance) == null)
            {
                __result = Enumerable.Empty<Thing>();
                return false;
            }
            return true;
        }
    }

    // =========================================================================
    // 15. VFE Classical (OskarPotocki.VFE.Classical)
    //     - Tributum.TickLong NREs every 2000 ticks under Spectator (no IsPlayerHome map)
    // =========================================================================
    [MpCompatFor("OskarPotocki.VFE.Classical")]
    internal class Spider_VfeClassicalTributum
    {
        private const string Tag = "[MPCompat - VFEC Tributum] ";

        public Spider_VfeClassicalTributum(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("VFEC.Perks.Workers.Tributum");
                var m = t != null ? AccessTools.DeclaredMethod(t, "TickLong") : null;
                if (m == null) return;
                var me = typeof(Spider_VfeClassicalTributum);
                MpCompat.harmony.Patch(m,
                    prefix: new HarmonyMethod(me, nameof(PreTributumTickLong)),
                    finalizer: new HarmonyMethod(me, nameof(FinPopNull)));
                Log.Message($"{Tag}Patched Tributum.TickLong multifaction guard.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreTributumTickLong(out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer) return true;
            // Find deterministic real player faction with a home map
            Faction owner = null;
            var maps = Find.Maps;
            for (int i = 0; i < maps.Count; i++)
            {
                var pf = maps[i]?.ParentFaction;
                if (SpiderWorldUtil.IsRealPlayer(pf) && (owner == null || pf.loadID < owner.loadID))
                    owner = pf;
            }
            if (owner == null) return false; // No player home map exists — skip rather than NRE
            __state = SpiderWorldUtil.TryPush(null, owner);
            return true;
        }

        private static void FinPopNull(bool __state) => SpiderWorldUtil.PopIf(null, __state);
    }

    // =========================================================================
    // 16. Temporary Patches (ferny.temporarypatches)
    //     - MedievalOverhaulRuinQuestFix.AnyLivingHostile uses Site.Faction (enemy) as Faction.OfPlayer!
    // =========================================================================
    [MpCompatFor("ferny.temporarypatches")]
    internal class Spider_TemporaryPatchesRuins
    {
        private const string Tag = "[MPCompat - TempPatchesRuins] ";

        public Spider_TemporaryPatchesRuins(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("TemporaryPatches.MedievalOverhaulRuinQuestFix");
                var m = t != null ? AccessTools.DeclaredMethod(t, "AnyLivingHostile", new[] { typeof(Map) }) : null;
                if (m == null) return;
                MpCompat.harmony.Patch(m, prefix: new HarmonyMethod(typeof(Spider_TemporaryPatchesRuins), nameof(PreAnyLivingHostile)) { priority = Priority.First });
                Log.Message($"{Tag}Patched MedievalOverhaulRuinQuestFix.AnyLivingHostile for multifaction.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreAnyLivingHostile(Map map, ref bool __result)
        {
            if (!MP.IsInMultiplayer || map == null) return true;
            var visitor = SpiderWorldUtil.ResolveMapVisitorFaction(map);
            var pawns = map.mapPawns?.AllPawnsSpawned;
            __result = false;
            if (pawns != null && visitor != null)
            {
                for (int i = 0; i < pawns.Count; i++)
                {
                    var p = pawns[i];
                    if (p != null && !p.Dead && !p.Downed && !p.IsPrisoner && !SpiderWorldUtil.IsRealPlayer(p.Faction) && p.HostileTo(visitor))
                    {
                        __result = true;
                        break;
                    }
                }
            }
            return false;
        }
    }

    // =========================================================================
    // 17. Use Bedrolls (Memegoddess.UseBedrolls)
    //     - TempBedGizmo & TravelerBedGizmo right-click cancel lambdas unsynced
    // =========================================================================
    [MpCompatFor("Memegoddess.UseBedrolls")]
    internal class Spider_UseBedrollsGizmos
    {
        private const string Tag = "[MPCompat - UseBedrollsGizmos] ";
        private static Type gizmoType, homeCompType, placedCompType;
        private static FieldInfo fCancelAction, fOwnerPawn, fPlacedBeds;
        private static MethodInfo mHomeRemove;

        public Spider_UseBedrollsGizmos(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(Spider_UseBedrollsGizmos);
                gizmoType = AccessTools.TypeByName("UseBedrolls.BedOwnerGizmo");
                homeCompType = AccessTools.TypeByName("UseBedrolls.HomeBedComp");
                placedCompType = AccessTools.TypeByName("UseBedrolls.PlacedBedsMapComponent");
                var tempT = AccessTools.TypeByName("UseBedrolls.TempBedGizmo");
                var travT = AccessTools.TypeByName("UseBedrolls.TravelerBedGizmo");
                if (gizmoType == null) return;

                fCancelAction = AccessTools.Field(gizmoType, "cancelAction");
                fOwnerPawn = AccessTools.Field(gizmoType, "owner");
                mHomeRemove = homeCompType != null ? AccessTools.DeclaredMethod(homeCompType, "Remove", new[] { typeof(Pawn) }) : null;
                fPlacedBeds = placedCompType != null ? AccessTools.Field(placedCompType, "placedBeds") : null;
                if (fCancelAction == null || fOwnerPawn == null) return;

                int patched = 0;
                var mTemp = tempT != null ? AccessTools.DeclaredMethod(tempT, "Postfix") : null;
                if (mTemp != null && mHomeRemove != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncCancelTempBed)).CancelIfAnyArgNull();
                    h.Patch(mTemp, postfix: new HarmonyMethod(me, nameof(PostTempBedGizmo)) { priority = Priority.Last });
                    patched++;
                }
                var mTrav = travT != null ? AccessTools.DeclaredMethod(travT, "Postfix") : null;
                if (mTrav != null && fPlacedBeds != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncCancelTravelerBed)).CancelIfAnyArgNull();
                    h.Patch(mTrav, postfix: new HarmonyMethod(me, nameof(PostTravelerBedGizmo)) { priority = Priority.Last });
                    patched++;
                }
                Log.Message($"{Tag}Patched {patched} BedOwnerGizmo cancel syncs.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        // Target: TempBedGizmo.Postfix(ref IEnumerable<Gizmo> __result, Building_Bed __instance)
        private static void PostTempBedGizmo(ref IEnumerable<Gizmo> __0)
        {
            if (!MP.IsInMultiplayer || __0 == null) return;
            var list = __0 as List<Gizmo> ?? __0.ToList();
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (gizmoType.IsInstanceOfType(list[i]))
                {
                    var p = fOwnerPawn.GetValue(list[i]) as Pawn;
                    if (p != null) fCancelAction.SetValue(list[i], (Action)(() => SyncCancelTempBed(p)));
                    break;
                }
            }
            __0 = list;
        }

        // Target: TravelerBedGizmo.Postfix(ref IEnumerable<Gizmo> __result, Building_Bed __instance)
        private static void PostTravelerBedGizmo(ref IEnumerable<Gizmo> __0, Building_Bed __1)
        {
            if (!MP.IsInMultiplayer || __0 == null || __1?.Map == null) return;
            var list = __0 as List<Gizmo> ?? __0.ToList();
            var map = __1.Map;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (gizmoType.IsInstanceOfType(list[i]))
                {
                    var p = fOwnerPawn.GetValue(list[i]) as Pawn;
                    if (p != null) fCancelAction.SetValue(list[i], (Action)(() => SyncCancelTravelerBed(map, p)));
                    break;
                }
            }
            __0 = list;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncCancelTempBed(Pawn traveler)
        {
            if (traveler == null || traveler.Destroyed) return;
            mHomeRemove.Invoke(null, new object[] { traveler });
            traveler.ownership?.UnclaimBed();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncCancelTravelerBed(Map map, Pawn owner)
        {
            if (map == null || owner == null) return;
            var comp = map.GetComponent(placedCompType);
            if (comp != null && fPlacedBeds.GetValue(comp) is IDictionary dict)
                dict.Remove(owner);
        }
    }

    // =========================================================================
    // 18. LEVIATHANS: SANDWORM & HIVE LORD + Leo - Events
    //     - Peer 2 destroys boss/event maps because Faction.OfPlayer != visitor faction!
    // =========================================================================
    [MpCompatFor("chezhou.creature.sandworm")]
    internal class Spider_LeviathanSandworm
    {
        public Spider_LeviathanSandworm(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("SandWormLib.SandWormLeviathanSite");
                var mHas = t != null ? AccessTools.DeclaredMethod(t, "HasLivingFreeColonistAbleToContinue", new[] { typeof(Map) }) : null;
                var mAct = t != null ? AccessTools.DeclaredMethod(t, "IsActivePlayerColonist", new[] { typeof(Pawn) }) : null;
                var me = typeof(Spider_LeviathanSandworm);
                if (mHas != null) MpCompat.harmony.Patch(mHas, prefix: new HarmonyMethod(me, nameof(PreHasColonist)), finalizer: new HarmonyMethod(me, nameof(FinPop)));
                if (mAct != null) MpCompat.harmony.Patch(mAct, prefix: new HarmonyMethod(me, nameof(PreIsActive)) { priority = Priority.First });
                Log.Message("[MPCompat - Sandworm] Patched multifaction boss-map participant checks.");
            }
            catch (Exception ex) { Log.Error("[MPCompat - Sandworm] Init failed: " + ex); }
        }

        private static void PreHasColonist(Map map, out bool __state) =>
            __state = SpiderWorldUtil.TryPush(map, SpiderWorldUtil.ResolveMapVisitorFaction(map));
        private static void FinPop(Map map, bool __state) => SpiderWorldUtil.PopIf(map, __state);

        private static bool PreIsActive(Pawn pawn, ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = pawn != null && !pawn.Destroyed && !pawn.Dead && !pawn.Downed &&
                       SpiderWorldUtil.IsRealPlayer(pawn.Faction) && pawn.RaceProps != null && pawn.RaceProps.Humanlike && !pawn.IsSlave;
            return false;
        }
    }

    [MpCompatFor("chezhou.creature.hivelord")]
    internal class Spider_LeviathanHiveLord
    {
        public Spider_LeviathanHiveLord(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("HiveLordLib.HiveLordChallengeParticipants");
                var mAct = t != null ? AccessTools.DeclaredMethod(t, "IsActive", new[] { typeof(Pawn) }) : null;
                var mParty = t != null ? AccessTools.DeclaredMethod(t, "HasLivingPlayerParty", new[] { typeof(Map) }) : null;
                var me = typeof(Spider_LeviathanHiveLord);
                if (mAct != null) MpCompat.harmony.Patch(mAct, prefix: new HarmonyMethod(me, nameof(PreIsActive)) { priority = Priority.First });
                if (mParty != null) MpCompat.harmony.Patch(mParty, prefix: new HarmonyMethod(me, nameof(PreHasParty)) { priority = Priority.First });
                Log.Message("[MPCompat - HiveLord] Patched multifaction boss-map participant checks.");
            }
            catch (Exception ex) { Log.Error("[MPCompat - HiveLord] Init failed: " + ex); }
        }

        private static bool PreIsActive(Pawn pawn, ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = pawn != null && !pawn.Destroyed && !pawn.Dead && !pawn.Downed &&
                       SpiderWorldUtil.IsRealPlayer(pawn.Faction) && pawn.RaceProps != null && pawn.RaceProps.Humanlike && !pawn.IsSlave;
            return false;
        }

        private static bool PreHasParty(Map map, ref bool __result)
        {
            if (!MP.IsInMultiplayer || map == null) return true;
            __result = false;
            var pawns = map.mapPawns?.AllPawns;
            if (pawns != null)
            {
                for (int i = 0; i < pawns.Count; i++)
                {
                    var p = pawns[i];
                    if (p != null && !p.Destroyed && !p.Dead && (SpiderWorldUtil.IsRealPlayer(p.Faction) || p.IsPrisonerOfColony))
                    {
                        __result = true;
                        break;
                    }
                }
            }
            return false;
        }
    }

    [MpCompatFor("Leo.EventsExpanded")]
    internal class Spider_LeoEvents
    {
        public Spider_LeoEvents(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("Leo.Events.Patch_Site_ShouldRemoveMapNow");
                var m = t != null ? AccessTools.DeclaredMethod(t, "Postfix") : null;
                if (m == null) return;
                var me = typeof(Spider_LeoEvents);
                MpCompat.harmony.Patch(m, prefix: new HarmonyMethod(me, nameof(PreSiteRemove)), finalizer: new HarmonyMethod(me, nameof(FinPopNull)));
                Log.Message("[MPCompat - LeoEvents] Patched Patch_Site_ShouldRemoveMapNow multifaction guard.");
            }
            catch (Exception ex) { Log.Error("[MPCompat - LeoEvents] Init failed: " + ex); }
        }

        // Target: Patch_Site_ShouldRemoveMapNow.Postfix(Site __instance, ref bool __result, ref bool alsoRemoveWorldObject)
        private static void PreSiteRemove(Site __0, out bool __state) =>
            __state = __0 != null && __0.HasMap && SpiderWorldUtil.TryPush(null, SpiderWorldUtil.ResolveMapVisitorFaction(__0.Map));
        private static void FinPopNull(bool __state) => SpiderWorldUtil.PopIf(null, __state);
    }

    // =========================================================================
    // 19. VQE Cryptoforge, Ancot Library, Trauma Team, TD Enhancement Pack
    // =========================================================================
    [MpCompatFor("vanillaquestsexpanded.cryptoforge")]
    internal class Spider_Cryptoforge
    {
        public Spider_Cryptoforge(ModContentPack mod)
        {
            try
            {
                var compT = AccessTools.TypeByName("VanillaQuestsExpandedCryptoforge.MapComponent_CryptoBuildingsInMap");
                var mAdd = compT != null ? AccessTools.DeclaredMethod(compT, "AddScannablesToMap") : null;
                if (mAdd != null)
                {
                    MP.RegisterSyncMethod(mAdd).CancelIfAnyArgNull();
                    Log.Message("[MPCompat - Cryptoforge] Synced MapComponent_CryptoBuildingsInMap.AddScannablesToMap.");
                }
            }
            catch (Exception ex) { Log.Error("[MPCompat - Cryptoforge] Init failed: " + ex); }
        }
    }

    [MpCompatFor("Ancot.AncotLibrary")]
    internal class Spider_AncotLibrary
    {
        public Spider_AncotLibrary(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(Spider_AncotLibrary);
                int patched = 0;

                var assignT = AccessTools.TypeByName("AncotLibrary.WorldObjectComp_AssignableToPawn_Caravan");
                if (assignT != null)
                {
                    var mAssign = AccessTools.DeclaredMethod(assignT, "TryAssignPawn", new[] { typeof(Pawn) });
                    var mUnassign = AccessTools.DeclaredMethod(assignT, "TryUnassignPawn", new[] { typeof(Pawn), typeof(bool), typeof(bool) });
                    if (mAssign != null) { MP.RegisterSyncMethod(mAssign).CancelIfAnyArgNull(); patched++; }
                    if (mUnassign != null) { MP.RegisterSyncMethod(mUnassign).CancelIfAnyArgNull(); patched++; }
                }

                var titleT = AccessTools.TypeByName("AncotLibrary.WorldObjectComp_RoyalTitleUpdate");
                var mGiz = titleT != null ? AccessTools.DeclaredMethod(titleT, "GetCaravanGizmos", new[] { typeof(Caravan) }) : null;
                if (mGiz != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncRoyalTitleUpdate)).CancelIfAnyArgNull();
                    h.Patch(mGiz, postfix: new HarmonyMethod(me, nameof(PostRoyalTitleGizmos)) { priority = Priority.Last });
                    patched++;
                }

                Log.Message($"[MPCompat - AncotLibrary] Patched {patched} caravan WorldObjectComp hooks.");
            }
            catch (Exception ex) { Log.Error("[MPCompat - AncotLibrary] Init failed: " + ex); }
        }

        private static IEnumerable<Gizmo> PostRoyalTitleGizmos(IEnumerable<Gizmo> __result, WorldObjectComp __instance, Caravan caravan)
        {
            if (!MP.IsInMultiplayer || __instance?.parent?.Faction == null || caravan == null || __result == null)
                return __result;
            var label = "Ancot.RoyalTitleUpdate".Translate();
            var list = __result.ToList();
            var fac = __instance.parent.Faction;
            var car = caravan;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is Command_Action cmd && cmd.defaultLabel == label)
                {
                    cmd.action = () =>
                    {
                        var opts = new List<FloatMenuOption>();
                        var pawns = car.PawnsListForReading;
                        for (int k = 0; k < pawns.Count; k++)
                        {
                            var p = pawns[k];
                            var cur = p?.royalty?.GetCurrentTitle(fac);
                            if (cur == null || cur.GetNextTitle(fac) == null) continue;
                            opts.Add(new FloatMenuOption(p.LabelCap + " (" + cur.LabelCap + ")", () => SyncRoyalTitleUpdate(p, fac)));
                        }
                        if (opts.Count > 0) Find.WindowStack.Add(new FloatMenu(opts));
                    };
                }
            }
            return list;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncRoyalTitleUpdate(Pawn pawn, Faction faction)
        {
            if (pawn == null || pawn.Destroyed || pawn.Faction != Faction.OfPlayer || faction == null || pawn.royalty == null) return;
            var cur = pawn.royalty.GetCurrentTitle(faction);
            var next = cur?.GetNextTitle(faction);
            if (next != null)
                pawn.royalty.TryUpdateTitle(faction, sendLetter: true, next);
        }
    }

    [MpCompatFor("EdelweissPirate.traumateammissions")]
    internal class Spider_TraumaTeam
    {
        private static Type arrivalType;
        private static FieldInfo fSite;

        public Spider_TraumaTeam(ModContentPack mod)
        {
            try
            {
                arrivalType = AccessTools.TypeByName("TraumaTeam.ArrivalAction_ClientDistress");
                fSite = arrivalType != null ? AccessTools.Field(arrivalType, "site") : null;
                if (arrivalType != null && fSite != null)
                {
                    MP.RegisterSyncWorker<TransportersArrivalAction>(SyncClientDistress, arrivalType, shouldConstruct: false);
                    Log.Message("[MPCompat - TraumaTeam] Registered SyncWorker for ArrivalAction_ClientDistress.");
                }
            }
            catch (Exception ex) { Log.Error("[MPCompat - TraumaTeam] Init failed: " + ex); }
        }

        private static void SyncClientDistress(SyncWorker sync, ref TransportersArrivalAction action)
        {
            if (sync.isWriting)
            {
                sync.Write(fSite.GetValue(action) as WorldObject);
            }
            else
            {
                var site = sync.Read<WorldObject>() as Site;
                var inst = (TransportersArrivalAction)FormatterServices.GetUninitializedObject(arrivalType);
                fSite.SetValue(inst, site);
                action = inst;
            }
        }
    }

    [MpCompatFor("MemeGoddess.TDPack")]
    internal class Spider_TdPodsManifest
    {
        public Spider_TdPodsManifest(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("TD_Enhancement_Pack.PodsLoadManifest");
                var m = t != null ? AccessTools.DeclaredMethod(t, "Postfix") : null;
                if (m != null)
                {
                    MpCompat.harmony.Patch(m, prefix: new HarmonyMethod(typeof(Spider_TdPodsManifest), nameof(SkipInMp)) { priority = Priority.First });
                    Log.Message("[MPCompat - TDPack] Disabled PodsLoadManifest auto-fill in MP.");
                }
            }
            catch (Exception ex) { Log.Error("[MPCompat - TDPack] Init failed: " + ex); }
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;
    }

    // =========================================================================
    // 20. High-Impact P1 Multifaction Attacking / Visiting / Quest Fixes:
    //     RimCities, Custom Base Framework, Whereabouts, RimMarket,
    //     Simple Warrants, Go Explore!, Caravan Mood Buff, Inspiration Tweaks
    // =========================================================================
    [MpCompatFor("Cabbage.RimCities")]
    internal class Spider_RimCitiesMultifaction
    {
        private static FieldInfo fQuestHome;

        public Spider_RimCitiesMultifaction(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(Spider_RimCitiesMultifaction);
                int patched = 0;

                var mDef = AccessTools.DeclaredMethod("Cities.SettlementDefeatUtility_CheckDefeated:Prefix");
                if (mDef != null)
                {
                    h.Patch(mDef, prefix: new HarmonyMethod(me, nameof(PreCheckDefeated)), finalizer: new HarmonyMethod(me, nameof(FinPopNull)));
                    patched++;
                }

                var mCityTick = AccessTools.DeclaredMethod("Cities.MapComponent_City:MapComponentTick");
                if (mCityTick != null)
                {
                    h.Patch(mCityTick, prefix: new HarmonyMethod(me, nameof(PreCityTick)), finalizer: new HarmonyMethod(me, nameof(FinPopNull)));
                    patched++;
                }

                var questT = AccessTools.TypeByName("Cities.Quest");
                if (questT != null)
                {
                    fQuestHome = AccessTools.Field(questT, "home");
                    var mTick = AccessTools.DeclaredMethod(questT, "OnTick");
                    var mExp = AccessTools.DeclaredMethod(questT, "Expire");
                    if (mTick != null) { h.Patch(mTick, prefix: new HarmonyMethod(me, nameof(PreQuestPush)), finalizer: new HarmonyMethod(me, nameof(FinPopNull))); patched++; }
                    if (mExp != null) { h.Patch(mExp, prefix: new HarmonyMethod(me, nameof(PreQuestPush)), finalizer: new HarmonyMethod(me, nameof(FinPopNull))); patched++; }
                }
                Log.Message($"[MPCompat - RimCities MF] Patched {patched} multifaction hooks.");
            }
            catch (Exception ex) { Log.Error("[MPCompat - RimCities MF] Init failed: " + ex); }
        }

        private static void PreCheckDefeated(Settlement __0, out bool __state) =>
            __state = __0 != null && __0.HasMap && SpiderWorldUtil.TryPush(null, SpiderWorldUtil.ResolveMapVisitorFaction(__0.Map));
        private static void PreCityTick(MapComponent __instance, out bool __state) =>
            __state = __instance?.map != null && Find.TickManager.TicksGame % 40000 == 0 && SpiderWorldUtil.TryPush(null, SpiderWorldUtil.ResolveMapVisitorFaction(__instance.map));
        private static void PreQuestPush(object __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance == null) return;
            var home = fQuestHome?.GetValue(__instance) as Map;
            var f = SpiderWorldUtil.IsRealPlayer(home?.ParentFaction) ? home.ParentFaction : FullCust3.LowestRealPlayer();
            __state = SpiderWorldUtil.TryPush(null, f);
        }
        private static void FinPopNull(bool __state) => SpiderWorldUtil.PopIf(null, __state);
    }

    [MpCompatFor("EvilEyeGuy.CustomBaseFramework")]
    internal class Spider_CbfMultifaction
    {
        public Spider_CbfMultifaction(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(Spider_CbfMultifaction);
                int patched = 0;

                var mSieg = AccessTools.DeclaredMethod("CustomBaseFramework.Patch_CBFVerliessieg:Prefix");
                if (mSieg != null)
                {
                    h.Patch(mSieg, prefix: new HarmonyMethod(me, nameof(PreDefeat)), finalizer: new HarmonyMethod(me, nameof(FinPopNull)));
                    patched++;
                }
                var mWurf = AccessTools.DeclaredMethod("CustomBaseFramework.WorldObjectComp_Plan:NachKampfNeuWuerfeln");
                if (mWurf != null)
                {
                    h.Patch(mWurf, prefix: new HarmonyMethod(me, nameof(PrePlanReroll)), finalizer: new HarmonyMethod(me, nameof(FinPopNull)));
                    patched++;
                }
                Log.Message($"[MPCompat - CBF MF] Patched {patched} multifaction hooks.");
            }
            catch (Exception ex) { Log.Error("[MPCompat - CBF MF] Init failed: " + ex); }
        }

        private static void PreDefeat(Settlement __0, out bool __state) =>
            __state = __0 != null && __0.HasMap && SpiderWorldUtil.TryPush(null, SpiderWorldUtil.ResolveMapVisitorFaction(__0.Map));
        private static void PrePlanReroll(WorldObjectComp __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance?.parent is not MapParent mp || !mp.HasMap) return;
            __state = SpiderWorldUtil.TryPush(null, SpiderWorldUtil.ResolveMapVisitorFaction(mp.Map));
        }
        private static void FinPopNull(bool __state) => SpiderWorldUtil.PopIf(null, __state);
    }

    [MpCompatFor("BlackPhoenix.whereabouts")]
    internal class Spider_WhereaboutsMultifaction
    {
        public Spider_WhereaboutsMultifaction(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(Spider_WhereaboutsMultifaction);
                int patched = 0;
                var mcT = AccessTools.TypeByName("Whereabouts.MapComponent_Whereabouts");
                if (mcT != null)
                {
                    foreach (var name in new[] { "Setup", "MapComponentTick", "Notify_Damaged", "CheckTheft" })
                    {
                        var m = AccessTools.DeclaredMethod(mcT, name);
                        if (m != null)
                        {
                            h.Patch(m, prefix: new HarmonyMethod(me, nameof(PreMapComp)), finalizer: new HarmonyMethod(me, nameof(FinPopNull)));
                            patched++;
                        }
                    }
                }
                Log.Message($"[MPCompat - Whereabouts MF] Patched {patched} multifaction hooks.");
            }
            catch (Exception ex) { Log.Error("[MPCompat - Whereabouts MF] Init failed: " + ex); }
        }

        private static void PreMapComp(MapComponent __instance, out bool __state) =>
            __state = __instance?.map != null && SpiderWorldUtil.TryPush(null, SpiderWorldUtil.ResolveMapVisitorFaction(__instance.map));
        private static void FinPopNull(bool __state) => SpiderWorldUtil.PopIf(null, __state);
    }

    [MpCompatFor("forti.rimmarket")]
    internal class Spider_RimMarketMultifaction
    {
        private static MethodInfo mRouteOf;
        private static FieldInfo fRouteHome;

        public Spider_RimMarketMultifaction(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(Spider_RimMarketMultifaction);
                int patched = 0;

                var cbT = AccessTools.TypeByName("RimMarket.Routes.ConvoyBattleUtility");
                var mWin = cbT != null ? AccessTools.DeclaredMethod(cbT, "Win") : null;
                if (mWin != null)
                {
                    h.Patch(mWin, prefix: new HarmonyMethod(me, nameof(PreConvoyWin)), finalizer: new HarmonyMethod(me, nameof(FinPopNull)));
                    patched++;
                }

                var trT = AccessTools.TypeByName("RimMarket.Routes.TradeRouteUtility");
                var convoyT = AccessTools.TypeByName("RimMarket.Routes.TradeConvoy");
                var routeT = AccessTools.TypeByName("RimMarket.Routes.TradeRoute");
                var mArrive = trT != null && convoyT != null ? AccessTools.DeclaredMethod(trT, "TryArrive", new[] { convoyT }) : null;
                mRouteOf = trT != null && convoyT != null ? AccessTools.DeclaredMethod(trT, "RouteOf", new[] { convoyT }) : null;
                fRouteHome = routeT != null ? AccessTools.Field(routeT, "home") : null;
                if (mArrive != null && mRouteOf != null && fRouteHome != null)
                {
                    h.Patch(mArrive, prefix: new HarmonyMethod(me, nameof(PreTryArrive)), finalizer: new HarmonyMethod(me, nameof(FinPopNull)));
                    patched++;
                }

                Log.Message($"[MPCompat - RimMarket MF] Patched {patched} multifaction hooks.");
            }
            catch (Exception ex) { Log.Error("[MPCompat - RimMarket MF] Init failed: " + ex); }
        }

        private static void PreConvoyWin(MapParent battle, out bool __state) =>
            __state = battle != null && battle.HasMap && SpiderWorldUtil.TryPush(null, SpiderWorldUtil.ResolveMapVisitorFaction(battle.Map));

        private static void PreTryArrive(object convoy, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || convoy == null) return;
            var route = mRouteOf.Invoke(null, new[] { convoy });
            var home = route != null ? fRouteHome.GetValue(route) as WorldObject : null;
            __state = SpiderWorldUtil.TryPush(null, home?.Faction);
        }

        private static void FinPopNull(bool __state) => SpiderWorldUtil.PopIf(null, __state);
    }

    [MpCompatFor("pb3n.SimpleWarrants")]
    internal class Spider_SimpleWarrantsReturn
    {
        private static FieldInfo fWarrant, fWarrantLoadId, fAccepted;
        private static FieldInfo fMgrInstance;
        private static readonly ConditionalWeakTable<object, StrongBox<int>> PendingLoadIds = new();

        public Spider_SimpleWarrantsReturn(ModContentPack mod)
        {
            try
            {
                var arrT = AccessTools.TypeByName("SimpleWarrants.TransportersArrivalAction_ReturnWarrant");
                var wT = AccessTools.TypeByName("SimpleWarrants.Warrant");
                var mgrT = AccessTools.TypeByName("SimpleWarrants.WarrantsManager");
                if (arrT == null || wT == null || mgrT == null) return;

                fWarrant = AccessTools.Field(arrT, "warrant");
                fWarrantLoadId = AccessTools.Field(wT, "loadID");
                fMgrInstance = AccessTools.Field(mgrT, "Instance");
                fAccepted = AccessTools.Field(mgrT, "acceptedWarrants");
                var mExpose = AccessTools.DeclaredMethod(arrT, "ExposeData");
                if (fWarrant != null && fWarrantLoadId != null && fMgrInstance != null && fAccepted != null && mExpose != null)
                {
                    MpCompat.harmony.Patch(mExpose, postfix: new HarmonyMethod(typeof(Spider_SimpleWarrantsReturn), nameof(PostExposeData)));
                    Log.Message("[MPCompat - SimpleWarrants] Patched TransportersArrivalAction_ReturnWarrant.ExposeData loadID fallback.");
                }
            }
            catch (Exception ex) { Log.Error("[MPCompat - SimpleWarrants] Init failed: " + ex); }
        }

        private static void PostExposeData(object __instance)
        {
            if (__instance == null) return;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                var w = fWarrant.GetValue(__instance);
                int loadId = w != null ? (int)fWarrantLoadId.GetValue(w) : -1;
                Scribe_Values.Look(ref loadId, "mp_warrantLoadId", -1);
            }
            else if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                int loadId = -1;
                Scribe_Values.Look(ref loadId, "mp_warrantLoadId", -1);
                PendingLoadIds.Remove(__instance);
                if (loadId >= 0)
                    PendingLoadIds.Add(__instance, new StrongBox<int>(loadId));
            }
            else if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (PendingLoadIds.TryGetValue(__instance, out var box))
                {
                    PendingLoadIds.Remove(__instance);
                    if (fWarrant.GetValue(__instance) == null && box.Value >= 0)
                    {
                        var mgr = fMgrInstance.GetValue(null);
                        if (mgr != null && fAccepted.GetValue(mgr) is IList accepted)
                        {
                            for (int i = 0; i < accepted.Count; i++)
                            {
                                var cand = accepted[i];
                                if (cand != null && (int)fWarrantLoadId.GetValue(cand) == box.Value)
                                {
                                    fWarrant.SetValue(__instance, cand);
                                    break;
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    [MpCompatFor("Albion.GoExplore")]
    internal class Spider_GoExploreMultifaction
    {
        public Spider_GoExploreMultifaction(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("LetsGoExplore.WorldObject_VisitableLGE");
                var m = t != null ? AccessTools.DeclaredMethod(t, "CheckGravshipLanded") : null;
                if (m == null) return;
                var me = typeof(Spider_GoExploreMultifaction);
                MpCompat.harmony.Patch(m, prefix: new HarmonyMethod(me, nameof(PreCheckGravship)), finalizer: new HarmonyMethod(me, nameof(FinPopNull)));
                Log.Message("[MPCompat - GoExplore] Patched WorldObject_VisitableLGE.CheckGravshipLanded multifaction guard.");
            }
            catch (Exception ex) { Log.Error("[MPCompat - GoExplore] Init failed: " + ex); }
        }

        private static void PreCheckGravship(WorldObject __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance == null) return;
            var map = Current.Game?.FindMap(__instance.Tile);
            if (map != null)
                __state = SpiderWorldUtil.TryPush(null, SpiderWorldUtil.ResolveMapVisitorFaction(map));
        }
        private static void FinPopNull(bool __state) => SpiderWorldUtil.PopIf(null, __state);
    }

    [MpCompatFor("Syrus.CaravanMoodBuff")]
    internal class Spider_CaravanMoodBuff
    {
        public Spider_CaravanMoodBuff(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(Spider_CaravanMoodBuff);
                int patched = 0;
                foreach (var target in new[]
                {
                    "CaravanMoodBuff.Patch_CaravansBattlefield_CheckWonBattle:ApplyMoodBuff",
                    "CaravanMoodBuff.Patch_FormCaravanComp_CompTickInterval:ApplyMoodBuff"
                })
                {
                    var m = AccessTools.DeclaredMethod(target);
                    if (m != null)
                    {
                        h.Patch(m, prefix: new HarmonyMethod(me, nameof(PreApplyMoodBuff)), finalizer: new HarmonyMethod(me, nameof(FinPopNull)));
                        patched++;
                    }
                }
                Log.Message($"[MPCompat - CaravanMoodBuff] Patched {patched} multifaction mood-buff hooks.");
            }
            catch (Exception ex) { Log.Error("[MPCompat - CaravanMoodBuff] Init failed: " + ex); }
        }

        private static void PreApplyMoodBuff(Map map, out bool __state) =>
            __state = map != null && SpiderWorldUtil.TryPush(null, SpiderWorldUtil.ResolveMapVisitorFaction(map));
        private static void FinPopNull(bool __state) => SpiderWorldUtil.PopIf(null, __state);
    }

    [MpCompatFor("catachat.inspirationtweaks")]
    internal class Spider_InspirationTweaks
    {
        public Spider_InspirationTweaks(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("InspirationTweaks.EndInspired_Research");
                var m = t != null ? AccessTools.DeclaredMethod(t, "Postfix") : null;
                if (m == null) return;
                MpCompat.harmony.Patch(m, prefix: new HarmonyMethod(typeof(Spider_InspirationTweaks), nameof(PreEndResearch)) { priority = Priority.First });
                Log.Message("[MPCompat - InspirationTweaks] Patched EndInspired_Research Find.CurrentMap guard.");
            }
            catch (Exception ex) { Log.Error("[MPCompat - InspirationTweaks] Init failed: " + ex); }
        }

        private static bool PreEndResearch()
        {
            // Only intercept the dangerous nomad/no-home-map fallback to Find.CurrentMap in MP
            if (!MP.IsInMultiplayer || Find.AnyPlayerHomeMap != null)
                return true;
            var maps = Find.Maps;
            for (int i = 0; i < maps.Count; i++)
            {
                var colonists = maps[i]?.mapPawns?.FreeColonists;
                if (colonists == null) continue;
                for (int j = 0; j < colonists.Count; j++)
                {
                    var p = colonists[j];
                    if (p?.Inspired == true && p.InspirationDef?.defName == "Inspired_Research")
                        p.mindState?.inspirationHandler?.EndInspiration(p.Inspiration);
                }
            }
            return false;
        }
    }
}
