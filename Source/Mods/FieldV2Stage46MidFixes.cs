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
    // Phase 3 Wave 3B — Stage 4-6 Mid-Tier Mod Fixes (29 Mods)
    // =========================================================================

    // -------------------------------------------------------------------------
    // 1. wvc.sergkart.biotech.moremechanoidsworkmodes
    // -------------------------------------------------------------------------
    [MpCompatFor("wvc.sergkart.biotech.moremechanoidsworkmodes")]
    internal class FieldV2Wave3bWvcWorkModes
    {
        private const string Tag = "[MPCompat - Wave3B WVCWorkModes] ";

        private static Type tZoneShutdown, tCompSettings, tThinkEnemy, tThinkCanShutdown;
        private static FieldInfo fZoneAllowWorkers, fZoneAllowSafe, fZoneAllowCombatants, fZoneAllowAmbush;
        private static MethodInfo mZoneModeSwitch;

        private static FieldInfo fCompAllowShutdown, fCompRestrictGroup, fCompEscortTarget;
        private static PropertyInfo pCompOverseer, pEnemyDelay;
        private static FieldInfo fEscortIterThis;
        private static MethodInfo mCanShutdownReset, mAnyEnemyHelper;

        private static FieldInfo fWmClipboard, fClipAllow, fClipRestrict, fClipEscort;

        private static readonly Dictionary<(int mapId, int facId, int bucket), bool> EnemyCache = new Dictionary<(int, int, int), bool>();

        public FieldV2Wave3bWvcWorkModes(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bWvcWorkModes);

            tZoneShutdown = AccessTools.TypeByName("WVC_WorkModes.Zone_MechanoidShutdown");
            tCompSettings = AccessTools.TypeByName("WVC_WorkModes.CompMechSettings");
            tThinkEnemy = AccessTools.TypeByName("WVC_WorkModes.ThinkNode_ConditionalEnemyOnMap");
            tThinkCanShutdown = AccessTools.TypeByName("WVC_WorkModes.ThinkNode_CanShutdown");

            MP.RegisterSyncMethod(me, nameof(SyncZoneModeSwitch));
            MP.RegisterSyncMethod(me, nameof(SyncZoneToggleFlag));
            MP.RegisterSyncMethod(me, nameof(SyncMechToggle));
            MP.RegisterSyncMethod(me, nameof(SyncSetEscort));
            MP.RegisterSyncMethod(me, nameof(SyncClearEscorts));
            MP.RegisterSyncMethod(me, nameof(SyncPasteMechSettings));

            if (tThinkCanShutdown != null)
                mCanShutdownReset = AccessTools.Method(tThinkCanShutdown, "ResetCache", Type.EmptyTypes);

            // 1a. Zone_MechanoidShutdown
            if (tZoneShutdown != null)
            {
                fZoneAllowWorkers = AccessTools.Field(tZoneShutdown, "allowWorkers");
                fZoneAllowSafe = AccessTools.Field(tZoneShutdown, "allowSafe");
                fZoneAllowCombatants = AccessTools.Field(tZoneShutdown, "allowCombatants");
                fZoneAllowAmbush = AccessTools.Field(tZoneShutdown, "allowAmbush");
                mZoneModeSwitch = AccessTools.DeclaredMethod(tZoneShutdown, "ModeSwitch");

                Track2SMF.Patch(mZoneModeSwitch, me, prefix: nameof(PreZoneModeSwitch), label: "Wave3B WVC Zone.ModeSwitch");
                Track2SMF.Patch(MpMethodUtil.GetLambda(tZoneShutdown, "GetGizmos", lambdaOrdinal: 3), me, prefix: nameof(PreZoneFlag0), label: "Wave3B WVC Zone allowWorkers");
                Track2SMF.Patch(MpMethodUtil.GetLambda(tZoneShutdown, "GetGizmos", lambdaOrdinal: 4), me, prefix: nameof(PreZoneFlag1), label: "Wave3B WVC Zone allowSafe");
                Track2SMF.Patch(MpMethodUtil.GetLambda(tZoneShutdown, "GetGizmos", lambdaOrdinal: 5), me, prefix: nameof(PreZoneFlag2), label: "Wave3B WVC Zone allowCombatants");
                Track2SMF.Patch(MpMethodUtil.GetLambda(tZoneShutdown, "GetGizmos", lambdaOrdinal: 6), me, prefix: nameof(PreZoneFlag3), label: "Wave3B WVC Zone allowAmbush");
            }

            // 1b. CompMechSettings
            if (tCompSettings != null)
            {
                fCompAllowShutdown = AccessTools.Field(tCompSettings, "allowShutdown");
                fCompRestrictGroup = AccessTools.Field(tCompSettings, "restrictZoneByGroup");
                fCompEscortTarget = AccessTools.Field(tCompSettings, "escortTarget");
                pCompOverseer = AccessTools.Property(tCompSettings, "Overseer");

                Track2SMF.Patch(MpMethodUtil.GetLambda(tCompSettings, "ShutdownSettings", lambdaOrdinal: 0), me, prefix: nameof(PreAllowShutdownGizmo), label: "Wave3B WVC CompMechSettings allowShutdown");
                Track2SMF.Patch(MpMethodUtil.GetLambda(tCompSettings, "ShutdownSettings", lambdaOrdinal: 1), me, prefix: nameof(PreRestrictGroupGizmo), label: "Wave3B WVC CompMechSettings restrictZoneByGroup");
                Track2SMF.Patch(MpMethodUtil.GetLambda(tCompSettings, "SmartEscortSettings", lambdaOrdinal: 1), me, prefix: nameof(PreResetSelectedEscorts), label: "Wave3B WVC CompMechSettings resetEscorts");

                // Static local function <DoAssign>g__AssignPawn|14_1(Pawn localPawn, Pawn item2, CompMechSettings comp)
                var mAssign = AccessTools.DeclaredMethod(tCompSettings, "<DoAssign>g__AssignPawn|14_1");
                if (mAssign == null)
                {
                    foreach (var m in tCompSettings.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
                    {
                        if (m.Name.Contains("AssignPawn")) { mAssign = m; break; }
                    }
                }
                Track2SMF.Patch(mAssign, me, prefix: nameof(PreAssignPawn), label: "Wave3B WVC CompMechSettings AssignPawn");

                // Guard SmartEscortSettings iterator against UI mutation `escortTarget = null`
                var iterType = tCompSettings.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public)
                    .FirstOrDefault(nt => nt.Name.Contains("SmartEscortSettings"));
                if (iterType != null)
                {
                    fEscortIterThis = AccessTools.Field(iterType, "<>4__this");
                    Track2SMF.Patch(
                        AccessTools.DeclaredMethod(iterType, "MoveNext"),
                        me,
                        prefix: nameof(PreEscortIterMoveNext),
                        finalizer: nameof(FinEscortIterMoveNext),
                        label: "Wave3B WVC SmartEscortSettings UI guard");
                }
            }

            // 1c. PawnColumnWorkers (in WVC_WorkModes_Odyssey.dll when Odyssey is active)
            var tColAllow = AccessTools.TypeByName("WVC_WorkModes.PawnColumnWorker_AllowShutdown");
            if (tColAllow != null)
                Track2SMF.Patch(AccessTools.DeclaredMethod(tColAllow, "ClickedIcon", new[] { typeof(Pawn) }), me, prefix: nameof(PreColAllowShutdown), label: "Wave3B WVC Col AllowShutdown");

            var tColRestrict = AccessTools.TypeByName("WVC_WorkModes.PawnColumnWorker_RestrictShutdown");
            if (tColRestrict != null)
                Track2SMF.Patch(AccessTools.DeclaredMethod(tColRestrict, "ClickedIcon", new[] { typeof(Pawn) }), me, prefix: nameof(PreColRestrictShutdown), label: "Wave3B WVC Col RestrictShutdown");

            var tColEscort = AccessTools.TypeByName("WVC_WorkModes.PawnColumnWorker_AssignEscort");
            if (tColEscort != null)
                Track2SMF.Patch(AccessTools.DeclaredMethod(tColEscort, "ResetButton"), me, prefix: nameof(PreColResetEscort), label: "Wave3B WVC Col ResetEscort");

            var tColCopyPaste = AccessTools.TypeByName("WVC_WorkModes.PawnColumnWorker_CopyPasteAllMechsWork");
            if (tColCopyPaste != null)
            {
                fWmClipboard = AccessTools.Field(tColCopyPaste, "wmClipboard");
                if (fWmClipboard != null)
                {
                    var tClip = fWmClipboard.FieldType;
                    fClipAllow = AccessTools.Field(tClip, "allowShutdown");
                    fClipRestrict = AccessTools.Field(tClip, "restrictZoneByGroup");
                    fClipEscort = AccessTools.Field(tClip, "escortTarget");
                }
                Track2SMF.Patch(AccessTools.DeclaredMethod(tColCopyPaste, "PasteTo", new[] { typeof(Pawn) }), me, prefix: nameof(PreColPasteTo), label: "Wave3B WVC Col PasteTo");
            }

            // 1d. Unreset / non-map-keyed cache on ThinkNode_ConditionalEnemyOnMap (JobGiver_GetEnergy_Charger handled in FullCustG1)
            if (tThinkEnemy != null)
            {
                pEnemyDelay = AccessTools.Property(tThinkEnemy, "Delay");
                mAnyEnemyHelper = tThinkEnemy.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                    .FirstOrDefault(m => m.Name.Contains("AnyEnemyOnMap"));
                Track2SMF.Patch(AccessTools.DeclaredMethod(tThinkEnemy, "AnyEnemy", new[] { typeof(Pawn) }), me, prefix: nameof(PreAnyEnemy), label: "Wave3B WVC ThinkNode_ConditionalEnemyOnMap");
            }

            Track2SMF.RegisterReset(() =>
            {
                EnemyCache.Clear();
                try { mCanShutdownReset?.Invoke(null, null); } catch { }
            });
        }

        private static Zone FindZoneById(Map map, int zoneId)
        {
            var zones = map?.zoneManager?.AllZones;
            if (zones == null) return null;
            for (int i = 0; i < zones.Count; i++)
                if (zones[i] != null && zones[i].ID == zoneId) return zones[i];
            return null;
        }

        private static bool PreZoneModeSwitch(Zone __instance, bool __0, Pawn __1, int? __2)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || __instance.Map == null) return true;
            SyncZoneModeSwitch(__instance.Map, __instance.ID, __0, __1?.thingIDNumber ?? -1, __2.HasValue, __2.GetValueOrDefault());
            return false;
        }

        private static void SyncZoneModeSwitch(Map map, int zoneId, bool onOrOff, int pawnId, bool hasGroup, int groupIndex)
        {
            var zone = FindZoneById(map, zoneId);
            if (zone == null || mZoneModeSwitch == null) return;
            var pawn = pawnId >= 0 ? Wave3aUtil.FindPawnByThingId(pawnId) : null;
            int? g = hasGroup ? (int?)groupIndex : null;
            mZoneModeSwitch.Invoke(zone, new object[] { onOrOff, pawn, g });
        }

        private static bool PreZoneFlag0(Zone __instance) => HandleZoneFlag(__instance, 0);
        private static bool PreZoneFlag1(Zone __instance) => HandleZoneFlag(__instance, 1);
        private static bool PreZoneFlag2(Zone __instance) => HandleZoneFlag(__instance, 2);
        private static bool PreZoneFlag3(Zone __instance) => HandleZoneFlag(__instance, 3);

        private static bool HandleZoneFlag(Zone zone, int flagIdx)
        {
            if (!Wave3aUtil.InMpUi() || zone == null || zone.Map == null) return true;
            SoundDefOf.Tick_Tiny.PlayOneShotOnCamera();
            SyncZoneToggleFlag(zone.Map, zone.ID, flagIdx);
            return false;
        }

        private static void SyncZoneToggleFlag(Map map, int zoneId, int flagIdx)
        {
            var zone = FindZoneById(map, zoneId);
            if (zone == null) return;
            FieldInfo f = flagIdx switch
            {
                0 => fZoneAllowWorkers,
                1 => fZoneAllowSafe,
                2 => fZoneAllowCombatants,
                3 => fZoneAllowAmbush,
                _ => null
            };
            if (f == null) return;
            f.SetValue(zone, !(bool)f.GetValue(zone));
        }

        private static bool PreAllowShutdownGizmo(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent is not Pawn mech) return true;
            SoundDefOf.Tick_High.PlayOneShotOnCamera();
            SyncMechToggle(mech, 0);
            return false;
        }

        private static bool PreRestrictGroupGizmo(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent is not Pawn mech) return true;
            SoundDefOf.Tick_High.PlayOneShotOnCamera();
            SyncMechToggle(mech, 1);
            return false;
        }

        private static bool PreColAllowShutdown(Pawn __0)
        {
            if (!Wave3aUtil.InMpUi() || __0 == null) return true;
            SoundDefOf.Tick_High.PlayOneShotOnCamera();
            SyncMechToggle(__0, 0);
            return false;
        }

        private static bool PreColRestrictShutdown(Pawn __0)
        {
            if (!Wave3aUtil.InMpUi() || __0 == null) return true;
            SoundDefOf.Tick_High.PlayOneShotOnCamera();
            SyncMechToggle(__0, 1);
            return false;
        }

        private static void SyncMechToggle(Pawn mech, int which)
        {
            if (mech == null || mech.Destroyed) return;
            var comp = Wave3aUtil.FindCompOfType(mech, tCompSettings);
            if (comp == null) return;
            if (which == 0 && fCompAllowShutdown != null)
            {
                fCompAllowShutdown.SetValue(comp, !(bool)fCompAllowShutdown.GetValue(comp));
                mCanShutdownReset?.Invoke(null, null);
            }
            else if (which == 1 && fCompRestrictGroup != null)
            {
                fCompRestrictGroup.SetValue(comp, !(bool)fCompRestrictGroup.GetValue(comp));
            }
        }

        private static bool PreAssignPawn(Pawn __0, Pawn __1, ThingComp __2)
        {
            if (!Wave3aUtil.InMpUi() || __2?.parent is not Pawn mech) return true;
            SyncSetEscort(mech, __0?.thingIDNumber ?? -1);
            return false;
        }

        private static bool PreColResetEscort(ThingComp __0)
        {
            if (!Wave3aUtil.InMpUi() || __0?.parent is not Pawn mech) return true;
            SyncSetEscort(mech, -1);
            return false;
        }

        private static bool PreResetSelectedEscorts(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi()) return true;
            var mechIds = new List<int>();
            var sel = Find.Selector?.SelectedPawns;
            if (sel != null)
            {
                for (int i = 0; i < sel.Count; i++)
                    if (sel[i] != null && sel[i].RaceProps.IsMechanoid) mechIds.Add(sel[i].thingIDNumber);
            }
            if (mechIds.Count == 0 && __instance?.parent is Pawn p) mechIds.Add(p.thingIDNumber);
            if (mechIds.Count > 0) SyncClearEscorts(mechIds);
            return false;
        }

        private static void SyncSetEscort(Pawn mech, int escortId)
        {
            if (mech == null || mech.Destroyed || fCompEscortTarget == null) return;
            var comp = Wave3aUtil.FindCompOfType(mech, tCompSettings);
            if (comp == null) return;
            var escort = escortId >= 0 ? Wave3aUtil.FindPawnByThingId(escortId) : null;
            fCompEscortTarget.SetValue(comp, escort);
            if (MP.RealPlayerFaction == mech.Faction)
            {
                var displayTarget = escort ?? (pCompOverseer?.GetValue(comp, null) as Pawn);
                if (displayTarget != null)
                    Messages.Message("WVC_WorkModes_AssignToPawnEscortAssigned".Translate(mech.LabelIndefinite().CapitalizeFirst(), displayTarget.LabelIndefinite().CapitalizeFirst()), mech, MessageTypeDefOf.NeutralEvent, historical: false);
            }
        }

        private static void SyncClearEscorts(List<int> mechIds)
        {
            if (mechIds == null || fCompEscortTarget == null) return;
            for (int i = 0; i < mechIds.Count; i++)
            {
                var m = Wave3aUtil.FindPawnByThingId(mechIds[i]);
                if (m == null || m.Destroyed) continue;
                var comp = Wave3aUtil.FindCompOfType(m, tCompSettings);
                if (comp != null)
                {
                    fCompEscortTarget.SetValue(comp, null);
                    if (MP.RealPlayerFaction == m.Faction && pCompOverseer?.GetValue(comp, null) is Pawn ov)
                        Messages.Message("WVC_WorkModes_AssignToPawnEscortAssigned".Translate(m.LabelIndefinite().CapitalizeFirst(), ov.LabelIndefinite().CapitalizeFirst()), m, MessageTypeDefOf.NeutralEvent, historical: false);
                }
            }
        }

        private static void PreEscortIterMoveNext(object __instance, out Pawn __state)
        {
            __state = null;
            if (!Wave3aUtil.InMpUi() || __instance == null || fEscortIterThis == null || fCompEscortTarget == null) return;
            var comp = fEscortIterThis.GetValue(__instance);
            if (comp != null) __state = fCompEscortTarget.GetValue(comp) as Pawn;
        }

        private static void FinEscortIterMoveNext(object __instance, Pawn __state)
        {
            if (__state == null || __instance == null || fEscortIterThis == null || fCompEscortTarget == null) return;
            var comp = fEscortIterThis.GetValue(__instance);
            if (comp != null && fCompEscortTarget.GetValue(comp) == null)
                fCompEscortTarget.SetValue(comp, __state);
        }

        private static bool PreColPasteTo(Pawn __0)
        {
            if (!Wave3aUtil.InMpUi() || __0 == null || fWmClipboard == null) return true;
            var clip = fWmClipboard.GetValue(null);
            if (clip == null) return false;
            bool allow = fClipAllow != null && (bool)fClipAllow.GetValue(clip);
            bool restrict = fClipRestrict != null && (bool)fClipRestrict.GetValue(clip);
            var escort = fClipEscort?.GetValue(clip) as Pawn;
            SyncPasteMechSettings(__0, allow, restrict, escort?.thingIDNumber ?? -1);
            return false;
        }

        private static void SyncPasteMechSettings(Pawn mech, bool allowShutdown, bool restrictGroup, int escortId)
        {
            if (mech == null || mech.Destroyed) return;
            var comp = Wave3aUtil.FindCompOfType(mech, tCompSettings);
            if (comp == null) return;
            var escort = escortId >= 0 ? Wave3aUtil.FindPawnByThingId(escortId) : null;
            fCompAllowShutdown?.SetValue(comp, allowShutdown);
            fCompRestrictGroup?.SetValue(comp, restrictGroup);
            fCompEscortTarget?.SetValue(comp, escort);
            mCanShutdownReset?.Invoke(null, null);
        }

        private static bool PreAnyEnemy(Pawn __0, ref bool __result)
        {
            if (!MP.IsInMultiplayer || __0?.Map == null || mAnyEnemyHelper == null) return true;
            int delay = 250;
            if (pEnemyDelay != null)
            {
                try { delay = Math.Max(1, (int)pEnemyDelay.GetValue(null, null)); }
                catch { delay = 250; }
            }
            int bucket = Find.TickManager.TicksGame / delay;
            var key = (__0.Map.uniqueID, __0.Faction?.loadID ?? -1, bucket);
            if (!EnemyCache.TryGetValue(key, out bool cached))
            {
                if (EnemyCache.Count > 64) EnemyCache.Clear();
                cached = (bool)mAnyEnemyHelper.Invoke(null, new object[] { __0 });
                EnemyCache[key] = cached;
            }
            __result = cached;
            return false;
        }
    }

    // -------------------------------------------------------------------------
    // 2. mlie.amnabisflags
    // -------------------------------------------------------------------------
    [MpCompatFor("mlie.amnabisflags")]
    internal class FieldV2Wave3bAmnabisFlags
    {
        private static Type tCompFlag;
        private static MethodInfo mUnassign, mTryAssignObject;
        private static FieldInfo fGcInstanceId, fFlagsDict;
        private static bool suppressFlagRecycle;

        public FieldV2Wave3bAmnabisFlags(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bAmnabisFlags);
            tCompFlag = AccessTools.TypeByName("Amnabi.CompFlag");
            var tGcFlag = AccessTools.TypeByName("Amnabi.GC_Flag");
            var tFlagsCore = AccessTools.TypeByName("Amnabi.FlagsCore");
            var tWcFlag = AccessTools.TypeByName("Amnabi.WC_Flag");
            var tFlag = AccessTools.TypeByName("Amnabi.Flag");
            var tHarmonyFlags = AccessTools.TypeByName("Amnabi.HarmonyFlags");

            MP.RegisterSyncMethod(me, nameof(SyncFlagUnassign));
            MP.RegisterSyncMethod(me, nameof(SyncFlagAssign));

            if (tCompFlag != null)
            {
                mUnassign = AccessTools.DeclaredMethod(tCompFlag, "unassign", Type.EmptyTypes);
                mTryAssignObject = AccessTools.DeclaredMethod(tCompFlag, "TryAssignObject", new[] { typeof(object), typeof(bool) });
                Track2SMF.Patch(mUnassign, me, prefix: nameof(PreUnassign), label: "Wave3B AmnabiFlags CompFlag.unassign");
                Track2SMF.Patch(mTryAssignObject, me, prefix: nameof(PreTryAssignObject), label: "Wave3B AmnabiFlags CompFlag.TryAssignObject");
            }

            if (tGcFlag != null)
            {
                fGcInstanceId = AccessTools.Field(tGcFlag, "instanceID");
                var ctor = AccessTools.DeclaredConstructor(tGcFlag, new[] { typeof(Game) });
                Track2SMF.PatchPushPopRandMp(ctor, "Wave3B AmnabiFlags GC_Flag.ctor");
                Track2SMF.Patch(AccessTools.DeclaredMethod(tGcFlag, "ExposeData"), me, postfix: nameof(PostGcFlagExpose), label: "Wave3B AmnabiFlags GC_Flag.ExposeData");
            }

            if (tFlagsCore != null)
            {
                fFlagsDict = AccessTools.Field(tFlagsCore, "flagIDToFlag");
                Track2SMF.RegisterReset(() =>
                {
                    suppressFlagRecycle = false;
                    Track2SMF.ClearFieldCollection(fFlagsDict);
                });
            }

            if (tFlag != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tFlag, "recycle", Type.EmptyTypes),
                    me,
                    prefix: nameof(PreFlagRecycle),
                    label: "Wave3B AmnabiFlags Flag.recycle Saving guard");
            }

            if (tWcFlag != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tWcFlag, "ExposeData"),
                    me,
                    prefix: nameof(PreWcFlagExpose),
                    finalizer: nameof(FinWcFlagExpose),
                    prefixPriority: Priority.First,
                    label: "Wave3B AmnabiFlags WC_Flag.ExposeData");

                Track2SMF.PatchPushPopRandMp(AccessTools.DeclaredMethod(tWcFlag, "FinalizeInit"), "Wave3B AmnabiFlags WC_Flag.FinalizeInit");

                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tWcFlag, "factionFlagGen_instance", new[] { typeof(Faction) }),
                    me,
                    prefix: nameof(PreFactionFlagGen),
                    finalizer: nameof(FinPopRand),
                    prefixPriority: Priority.First,
                    label: "Wave3B AmnabiFlags WC_Flag.factionFlagGen_instance");

                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tWcFlag, "settlementFlagGen_instance", new[] { typeof(Settlement) }),
                    me,
                    prefix: nameof(PreSettlementFlagGen),
                    finalizer: nameof(FinPopRand),
                    prefixPriority: Priority.First,
                    label: "Wave3B AmnabiFlags WC_Flag.settlementFlagGen_instance");
            }

            if (tHarmonyFlags != null)
            {
                Track2SMF.PatchPushPopRandMp(
                    AccessTools.DeclaredMethod(tHarmonyFlags, "ExpandableWorldObjectsOnGUI"),
                    "Wave3B AmnabiFlags ExpandableWorldObjectsOnGUI");
            }
        }

        private static bool PreUnassign(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncFlagUnassign(__instance.parent);
            return false;
        }

        private static void SyncFlagUnassign(Thing thing)
        {
            if (thing == null || thing.Destroyed || mUnassign == null) return;
            var comp = Wave3aUtil.FindCompOfType(thing, tCompFlag);
            if (comp != null) mUnassign.Invoke(comp, null);
        }

        private static bool PreTryAssignObject(ThingComp __instance, object __0, bool __1)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            int kind = 0;
            int id = -1;
            string flagStr = "";
            if (__0 is Faction f) { kind = 1; id = f.loadID; }
            else if (__0 is WorldObject wo) { kind = 2; id = wo.ID; }
            else if (__0 is string s) { kind = 3; flagStr = s; }
            else if (__0 != null) return true;
            SyncFlagAssign(__instance.parent, kind, id, flagStr, __1);
            return false;
        }

        private static void SyncFlagAssign(Thing thing, int kind, int id, string flagStr, bool update)
        {
            if (thing == null || thing.Destroyed || mTryAssignObject == null) return;
            var comp = Wave3aUtil.FindCompOfType(thing, tCompFlag);
            if (comp == null) return;
            object target = null;
            if (kind == 1) target = Wave3aUtil.FindFactionByLoadId(id);
            else if (kind == 2) target = Find.WorldObjects?.AllWorldObjects?.FirstOrDefault(w => w != null && w.ID == id);
            else if (kind == 3) target = flagStr;
            mTryAssignObject.Invoke(comp, new object[] { target, update });
        }

        private static void PostGcFlagExpose(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || fGcInstanceId == null) return;
            if (Scribe.mode != LoadSaveMode.Saving && Scribe.mode != LoadSaveMode.LoadingVars) return;
            if (Scribe.mode == LoadSaveMode.LoadingVars && Scribe.loader?.curXmlParent?["mpCompat_amnabi_instanceID"] == null)
                return;
            int val = (int)fGcInstanceId.GetValue(__instance);
            Scribe_Values.Look(ref val, "mpCompat_amnabi_instanceID", 0, forceSave: true);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                fGcInstanceId.SetValue(__instance, val);
        }

        private static bool PreFlagRecycle() => !suppressFlagRecycle;

        private static void PreWcFlagExpose(out List<DictionaryEntry> __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving || fFlagsDict == null) return;
            if (fFlagsDict.GetValue(null) is IDictionary dict)
            {
                __state = Wave3aUtil.SnapshotDict(dict);
                suppressFlagRecycle = true;
            }
        }

        private static void FinWcFlagExpose(List<DictionaryEntry> __state)
        {
            suppressFlagRecycle = false;
            if (__state == null || fFlagsDict == null) return;
            if (fFlagsDict.GetValue(null) is IDictionary dict)
                Wave3aUtil.RestoreDict(dict, __state);
        }

        private static void PreFactionFlagGen(Faction __0, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || !UnityData.IsInMainThread) return;
            int seed = Gen.HashCombineInt(Find.World?.info?.Seed ?? 1337, __0?.loadID ?? 0);
            Rand.PushState(seed);
            __state = true;
        }

        private static void PreSettlementFlagGen(Settlement __0, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || !UnityData.IsInMainThread) return;
            int seed = Gen.HashCombineInt(Find.World?.info?.Seed ?? 7331, __0?.ID ?? 0);
            Rand.PushState(seed);
            __state = true;
        }

        private static void FinPopRand(bool __state)
        {
            if (__state) Rand.PopState();
        }
    }

    // -------------------------------------------------------------------------
    // 3. xmb.ancienturbanruins.mo — MapEntrance rename & label UI guard (MP PersistentDialog syncs map Dialog_NodeTree)
    // -------------------------------------------------------------------------
    [MpCompatFor("xmb.ancienturbanruins.mo")]
    internal class FieldV2Wave3bAncientUrbanRuins
    {
        private static Type tEntrance;
        private static FieldInfo fCustomName;
        private static MethodInfo mSetRenamableLabel;

        public FieldV2Wave3bAncientUrbanRuins(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bAncientUrbanRuins);

            MP.RegisterSyncMethod(me, nameof(SyncRenameMapEntrance));

            tEntrance = AccessTools.TypeByName("AncientMarket_Libraray.MapEntrance");
            if (tEntrance != null)
            {
                fCustomName = AccessTools.Field(tEntrance, "customName");
                mSetRenamableLabel = AccessTools.PropertySetter(tEntrance, "RenamableLabel");

                Track2SMF.Patch(mSetRenamableLabel, me, prefix: nameof(PreSetRenamableLabel), label: "Wave3B AUR MapEntrance.set_RenamableLabel");
                Track2SMF.Patch(
                    AccessTools.PropertyGetter(tEntrance, "Label"),
                    me,
                    prefix: nameof(PreEntranceGetLabel),
                    label: "Wave3B AUR MapEntrance.get_Label UI guard");
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(typeof(MapPortal), nameof(MapPortal.SpawnSetup), new[] { typeof(Map), typeof(bool) }),
                    me,
                    postfix: nameof(PostEntranceSpawnSetup),
                    label: "Wave3B AUR MapPortal.SpawnSetup init customName");
            }
        }

        private static void PostEntranceSpawnSetup(Thing __instance, bool __1)
        {
            if (!MP.IsInMultiplayer || __1 || __instance == null || tEntrance == null || !tEntrance.IsInstanceOfType(__instance) || fCustomName == null) return;
            if (fCustomName.GetValue(__instance) == null)
                fCustomName.SetValue(__instance, __instance.def?.label ?? "Entrance");
        }

        private static bool PreEntranceGetLabel(Thing __instance, ref string __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || fCustomName == null) return true;
            if (fCustomName.GetValue(__instance) == null)
            {
                __result = __instance.def?.label ?? "Entrance";
                return false;
            }
            return true;
        }

        private static bool PreSetRenamableLabel(Thing __instance, string __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncRenameMapEntrance(__instance, __0 ?? "");
            return false;
        }

        private static void SyncRenameMapEntrance(Thing entrance, string newName)
        {
            if (entrance == null || entrance.Destroyed || mSetRenamableLabel == null) return;
            mSetRenamableLabel.Invoke(entrance, new object[] { newName });
        }
    }

    // -------------------------------------------------------------------------
    // 4. cabbage.rimcities — EnterCity gizmo sync + Quest_Defend/Assassinate/Hostages RNG/ExposeData
    // -------------------------------------------------------------------------
    [MpCompatFor("cabbage.rimcities")]
    internal class FieldV2Wave3bRimCities
    {
        private static FieldInfo fCityDispThis, fCityDispCaravan;
        private static PropertyInfo pCityVisitable;
        private static FieldInfo fQuestHandle;
        private static readonly MethodInfo MAllowRegenHandle = AccessTools.Method(typeof(FieldV2Wave3bRimCities), nameof(AllowRegenHandle));

        public FieldV2Wave3bRimCities(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bRimCities);
            MP.RegisterSyncMethod(me, nameof(SyncEnterCity));

            var tCity = AccessTools.TypeByName("Cities.City");
            if (tCity != null)
            {
                pCityVisitable = AccessTools.Property(tCity, "Visitable");
                var mEnter = MpMethodUtil.GetLambda(tCity, "GetCaravanGizmos", lambdaOrdinal: 2);
                if (mEnter != null)
                {
                    fCityDispThis = AccessTools.Field(mEnter.DeclaringType, "<>4__this");
                    fCityDispCaravan = AccessTools.Field(mEnter.DeclaringType, "caravan");
                    Track2SMF.Patch(mEnter, me, prefix: nameof(PreEnterCity), label: "Wave3B RimCities City.EnterCity");
                }
            }

            var tQuestBase = AccessTools.TypeByName("Cities.Quest");
            if (tQuestBase != null)
                fQuestHandle = AccessTools.Field(tQuestBase, "handle");

            var tDefend = AccessTools.TypeByName("Cities.Quest_Defend");
            if (tDefend != null)
            {
                foreach (var ctor in tDefend.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    Track2SMF.PatchPushPopRandMp(ctor, "Wave3B RimCities Quest_Defend.ctor");
            }

            var tAssassinate = AccessTools.TypeByName("Cities.Quest_Assassinate");
            if (tAssassinate != null)
            {
                var mEx = AccessTools.DeclaredMethod(tAssassinate, "ExposeData");
                Track2SMF.Patch(mEx, me, transpiler: nameof(TranspileGuardQuestExpose), label: "Wave3B RimCities Quest_Assassinate.ExposeData");
                Track2SMF.PatchPushPopRandMp(mEx, "Wave3B RimCities Quest_Assassinate.ExposeData Rand");
            }

            var tHostages = AccessTools.TypeByName("Cities.Quest_Hostages");
            if (tHostages != null)
            {
                var mEx = AccessTools.DeclaredMethod(tHostages, "ExposeData");
                Track2SMF.Patch(mEx, me, transpiler: nameof(TranspileGuardQuestExpose), label: "Wave3B RimCities Quest_Hostages.ExposeData");
                Track2SMF.PatchPushPopRandMp(mEx, "Wave3B RimCities Quest_Hostages.ExposeData Rand");
            }
        }

        private static bool PreEnterCity(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var city = fCityDispThis?.GetValue(__instance) as WorldObject;
            var caravan = fCityDispCaravan?.GetValue(__instance) as Caravan;
            if (city == null || caravan == null) return true;
            SyncEnterCity(city, caravan);
            return false;
        }

        private static void SyncEnterCity(WorldObject city, Caravan caravan)
        {
            if (city == null || city.Destroyed || caravan == null || caravan.Destroyed) return;
            if (caravan.Tile != city.Tile) return;
            if (city is Settlement settle && settle.EnterCooldownBlocksEntering()) return;
            if (pCityVisitable != null && !(bool)pCityVisitable.GetValue(city, null)) return;
            bool pushed = false;
            if (caravan.Faction != null)
            {
                FullCust3.Push(null, caravan.Faction);
                pushed = true;
            }
            try
            {
                var map = GetOrGenerateMapUtility.GetOrGenerateMap(city.Tile, null);
                if (map != null)
                    CaravanEnterMapUtility.Enter(caravan, map, CaravanEnterMode.Edge, CaravanDropInventoryMode.DoNotDrop, draftColonists: true);
            }
            finally
            {
                if (pushed) FullCust3.Pop(null);
            }
        }

        private static Quest AllowRegenHandle(Quest handle)
            => (!MP.IsInMultiplayer || Scribe.mode == LoadSaveMode.PostLoadInit) ? handle : null;

        private static IEnumerable<CodeInstruction> TranspileGuardQuestExpose(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                yield return ci;
                if (fQuestHandle != null && ci.opcode == OpCodes.Ldfld && ReferenceEquals(ci.operand, fQuestHandle))
                    yield return new CodeInstruction(OpCodes.Call, MAllowRegenHandle);
            }
        }
    }

    // -------------------------------------------------------------------------
    // 5. vanillaexpanded.vpsycastse — Reset all 7 unreset statics (+ rebuild Darkvision/Haywire on load)
    // -------------------------------------------------------------------------
    [MpCompatFor("vanillaexpanded.vpsycastse")]
    internal class FieldV2Wave3bVpeStatics
    {
        private static Type tHediffDarkvision, tCompHaywire, tHediffCompHaywire;
        private static FieldInfo fCompHaywireTicksLeft;
        private static FieldInfo fCachedInfo, fDarkvisionPawns, fHaywireThings, fMapsWithDecoys, fDarkCells, fResearchCache, fTempCachedComp;

        public FieldV2Wave3bVpeStatics(ModContentPack mod)
        {
            var tFocus = AccessTools.TypeByName("VanillaPsycastsExpanded.NearbyFocusBoostCachingUtility");
            tHediffDarkvision = AccessTools.TypeByName("VanillaPsycastsExpanded.Nightstalker.Hediff_Darkvision");
            var tHaywireMgr = AccessTools.TypeByName("VanillaPsycastsExpanded.Technomancer.HaywireManager");
            tCompHaywire = AccessTools.TypeByName("VanillaPsycastsExpanded.Technomancer.CompHaywire");
            fCompHaywireTicksLeft = tCompHaywire != null ? AccessTools.Field(tCompHaywire, "ticksLeft") : null;
            tHediffCompHaywire = AccessTools.TypeByName("VanillaPsycastsExpanded.Technomancer.HediffComp_Haywire");
            var tDecoy = AccessTools.TypeByName("VanillaPsycastsExpanded.Nightstalker.Decoy");
            var tDarkener = AccessTools.TypeByName("VanillaPsycastsExpanded.Nightstalker.CompDarkener");
            var tRevEng = AccessTools.TypeByName("VanillaPsycastsExpanded.Technomancer.Ability_ReverseEngineer");
            var tTempPatch = AccessTools.TypeByName("VanillaPsycastsExpanded.GenTemperature_TryGetTemperatureForCell_Patch");

            fCachedInfo = tFocus != null ? AccessTools.Field(tFocus, "cachedInfo") : null;
            fDarkvisionPawns = tHediffDarkvision != null ? AccessTools.Field(tHediffDarkvision, "DarkvisionPawns") : null;
            fHaywireThings = tHaywireMgr != null ? AccessTools.Field(tHaywireMgr, "HaywireThings") : null;
            fMapsWithDecoys = tDecoy != null ? AccessTools.Field(tDecoy, "mapsWithDecoys") : null;
            fDarkCells = tDarkener != null ? AccessTools.Field(tDarkener, "darkCells") : null;
            fResearchCache = tRevEng != null ? AccessTools.Field(tRevEng, "researchCache") : null;
            fTempCachedComp = tTempPatch != null ? AccessTools.Field(tTempPatch, "cachedComp") : null;

            Track2SMF.RegisterReset(() =>
            {
                Track2SMF.ClearFieldCollection(fCachedInfo);
                Track2SMF.ClearFieldCollection(fDarkvisionPawns);
                Track2SMF.ClearFieldCollection(fHaywireThings);
                Track2SMF.ClearFieldCollection(fMapsWithDecoys);
                Track2SMF.ClearFieldCollection(fDarkCells);
                Track2SMF.ClearFieldCollection(fResearchCache);
                fTempCachedComp?.SetValue(null, null);
            });

            Track2SMF.RegisterFinalize(RebuildAfterLoad);
        }

        private static void RebuildAfterLoad()
        {
            // Rebuild DarkvisionPawns (PostAdd does not run on load)
            if (fDarkvisionPawns != null && tHediffDarkvision != null && fDarkvisionPawns.GetValue(null) is HashSet<Pawn> dvSet)
            {
                var pawns = PawnsFinder.AllMapsWorldAndTemporary_Alive;
                if (pawns != null)
                {
                    for (int i = 0; i < pawns.Count; i++)
                    {
                        var p = pawns[i];
                        var hs = p?.health?.hediffSet?.hediffs;
                        if (hs == null) continue;
                        for (int j = 0; j < hs.Count; j++)
                        {
                            if (tHediffDarkvision.IsInstanceOfType(hs[j]))
                            {
                                dvSet.Add(p);
                                break;
                            }
                        }
                    }
                }
            }

            // Rebuild HaywireThings from loaded maps
            if (fHaywireThings != null && fHaywireThings.GetValue(null) is HashSet<Thing> hwSet && Find.Maps != null)
            {
                for (int m = 0; m < Find.Maps.Count; m++)
                {
                    var things = Find.Maps[m]?.listerThings?.AllThings;
                    if (things == null) continue;
                    for (int i = 0; i < things.Count; i++)
                    {
                        var th = things[i];
                        if (th == null) continue;
                        if (tCompHaywire != null && fCompHaywireTicksLeft != null)
                        {
                            var hwComp = Wave3aUtil.FindCompOfType(th, tCompHaywire);
                            if (hwComp != null && (int)fCompHaywireTicksLeft.GetValue(hwComp) > 0)
                            {
                                hwSet.Add(th);
                                continue;
                            }
                        }
                        if (tHediffCompHaywire != null && th is Pawn p && p.health?.hediffSet?.hediffs != null)
                        {
                            var hs = p.health.hediffSet.hediffs;
                            for (int h = 0; h < hs.Count; h++)
                            {
                                if (hs[h] is HediffWithComps hwc && hwc.comps != null && hwc.comps.Any(c => tHediffCompHaywire.IsInstanceOfType(c)))
                                {
                                    hwSet.Add(p);
                                    break;
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // 6. leo.eventsexpanded — TurretMalfunction UI prune guard + ArchotechPsychosisFlagCache reset
    // -------------------------------------------------------------------------
    [MpCompatFor("leo.eventsexpanded")]
    internal class FieldV2Wave3bLeoEvents
    {
        public FieldV2Wave3bLeoEvents(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bLeoEvents);
            var tTurret = AccessTools.TypeByName("Leo.Events.MapComponent_TurretMalfunction");
            if (tTurret != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tTurret, "CleanupInvalid"),
                    me,
                    prefix: nameof(PreCleanupInvalid),
                    label: "Wave3B LeoEvents TurretMalfunction.CleanupInvalid");
            }

            var tCache = AccessTools.TypeByName("Leo.Events.ArchotechPsychosisFlagCache");
            if (tCache != null)
            {
                var fHidden = AccessTools.Field(tCache, "HiddenUntilTick");
                var fColor = AccessTools.Field(tCache, "NameColorUntilTick");
                Track2SMF.RegisterReset(() =>
                {
                    Track2SMF.ClearFieldCollection(fHidden);
                    Track2SMF.ClearFieldCollection(fColor);
                });
            }
        }

        private static bool PreCleanupInvalid() => !Wave3aUtil.InMpUi();
    }

    // -------------------------------------------------------------------------
    // 7. regrowth.botr.core — AbandonedCamp.Visit owner push + CameraJumper gate + IgniteUtility gizmo sync
    // -------------------------------------------------------------------------
    [MpCompatFor("regrowth.botr.core")]
    internal class FieldV2Wave3bReGrowthCore
    {
        private static readonly MethodInfo MCameraJump1 = AccessTools.Method(typeof(CameraJumper), nameof(CameraJumper.TryJump), new[] { typeof(GlobalTargetInfo), typeof(CameraJumper.MovementMode) });
        private static readonly MethodInfo MJumpIfOwner = AccessTools.Method(typeof(FieldV2Wave3bReGrowthCore), nameof(JumpIfOwner));
        private static Faction activeVisitFaction;

        public FieldV2Wave3bReGrowthCore(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bReGrowthCore);
            MP.RegisterSyncMethod(me, nameof(SyncIgniteOrder));

            var tCamp = AccessTools.TypeByName("ReGrowthCore.AbandonedCamp");
            if (tCamp != null)
            {
                var mVisit = AccessTools.DeclaredMethod(tCamp, "Visit", new[] { typeof(Caravan) });
                Track2SMF.Patch(
                    mVisit,
                    me,
                    prefix: nameof(PreVisit),
                    transpiler: nameof(TranspileVisitInline),
                    finalizer: nameof(FinVisit),
                    label: "Wave3B ReGrowthCore AbandonedCamp.Visit");

                var mVisitLambda = MpMethodUtil.GetLambda(tCamp, "Visit", lambdaOrdinal: 0);
                Track2SMF.Patch(
                    mVisitLambda,
                    me,
                    transpiler: nameof(TranspileGateCameraJump),
                    label: "Wave3B ReGrowthCore AbandonedCamp.Visit lambda CameraJumper");
            }

            var tIgnite = AccessTools.TypeByName("ReGrowthCore.IgniteUtility");
            if (tIgnite != null)
            {
                var mIgnite = MpMethodUtil.GetLambda(tIgnite, "GetIgniteGizmo", lambdaOrdinal: 0);
                Track2SMF.Patch(mIgnite, me, prefix: nameof(PreIgniteOrder), label: "Wave3B ReGrowthCore IgniteUtility gizmo");
            }

            Track2SMF.RegisterReset(() => activeVisitFaction = null);
        }

        private static void PreVisit(Caravan __0, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __0?.Faction == null) return;
            activeVisitFaction = __0.Faction;
            FullCust3.Push(null, __0.Faction);
            __state = true;
        }

        private static void FinVisit(bool __state)
        {
            activeVisitFaction = null;
            if (__state) FullCust3.Pop(null);
        }

        private static IEnumerable<CodeInstruction> TranspileVisitInline(IEnumerable<CodeInstruction> instructions)
            => Wave3aUtil.TranspileInlineQueueLongEvent(instructions);

        private static void JumpIfOwner(GlobalTargetInfo target, CameraJumper.MovementMode mode)
        {
            if (MP.IsInMultiplayer && activeVisitFaction != null && MP.RealPlayerFaction != activeVisitFaction)
                return;
            CameraJumper.TryJump(target, mode);
        }

        private static IEnumerable<CodeInstruction> TranspileGateCameraJump(IEnumerable<CodeInstruction> instructions)
        {
            int n = 0;
            foreach (var ci in instructions)
            {
                if (MCameraJump1 != null && ci.Calls(MCameraJump1))
                {
                    var repl = new CodeInstruction(OpCodes.Call, MJumpIfOwner);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                    n++;
                    continue;
                }
                yield return ci;
            }
            if (n == 0)
                Log.Warning("[MPCompat - ReGrowthCore] AbandonedCamp.Visit lambda: 0 CameraJumper.TryJump calls replaced.");
        }

        private static bool PreIgniteOrder(LocalTargetInfo __0)
        {
            if (!Wave3aUtil.InMpUi()) return true;
            if (Find.Selector?.SingleSelectedThing is not Pawn pawn) return false;
            SyncIgniteOrder(pawn, __0);
            return false;
        }

        private static void SyncIgniteOrder(Pawn pawn, LocalTargetInfo target)
        {
            if (pawn == null || pawn.Destroyed || pawn.Dead || !target.IsValid) return;
            if (pawn.RaceProps?.Humanlike != true) return;
            var job = new Job(JobDefOf.Ignite, target);
            if (pawn.jobs != null && pawn.jobs.TryTakeOrderedJob(job, JobTag.DraftedOrder))
                pawn.Reserve(target, job, 1, -1, null, false);
        }
    }

    // -------------------------------------------------------------------------
    // 8. vanillaracesexpanded.android — Reset statics + multifaction FinishAndroidProject
    // -------------------------------------------------------------------------
    [MpCompatFor("vanillaracesexpanded.android")]
    internal class FieldV2Wave3bVreAndroid
    {
        private static readonly MethodInfo MGetOfPlayer = AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
        private static readonly MethodInfo MResolveStationFaction = AccessTools.Method(typeof(FieldV2Wave3bVreAndroid), nameof(ResolveStationFaction));

        public FieldV2Wave3bVreAndroid(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bVreAndroid);
            var tStand = AccessTools.TypeByName("VREAndroids.Building_AndroidStand");
            var tUtils = AccessTools.TypeByName("VREAndroids.Utils");
            var tStation = AccessTools.TypeByName("VREAndroids.Building_AndroidCreationStation");

            var fStands = tStand != null ? AccessTools.Field(tStand, "stands") : null;
            var fCachedTypes = tUtils != null ? AccessTools.Field(tUtils, "cachedPawnTypes") : null;

            Track2SMF.RegisterReset(() =>
            {
                Track2SMF.ClearFieldCollection(fStands);
                Track2SMF.ClearFieldCollection(fCachedTypes);
            });

            if (tStation != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tStation, "FinishAndroidProject"),
                    me,
                    transpiler: nameof(TranspileFinishProject),
                    label: "Wave3B VREAndroid FinishAndroidProject OfPlayer");
            }
        }

        private static Faction ResolveStationFaction(Building station)
        {
            if (!MP.IsInMultiplayer) return Faction.OfPlayer;
            if (station?.Faction != null && Track2SMF.IsRealPlayerFaction(station.Faction))
                return station.Faction;
            if (station?.Map?.ParentFaction != null && Track2SMF.IsRealPlayerFaction(station.Map.ParentFaction))
                return station.Map.ParentFaction;
            return FullCust3.LowestRealPlayerIfSpectator(Faction.OfPlayer);
        }

        private static IEnumerable<CodeInstruction> TranspileFinishProject(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MGetOfPlayer != null && ci.Calls(MGetOfPlayer))
                {
                    var loadThis = new CodeInstruction(OpCodes.Ldarg_0);
                    loadThis.labels.AddRange(ci.labels);
                    loadThis.blocks.AddRange(ci.blocks);
                    yield return loadThis;
                    yield return new CodeInstruction(OpCodes.Call, MResolveStationFaction);
                    continue;
                }
                yield return ci;
            }
        }
    }

    // -------------------------------------------------------------------------
    // 9. shunthewitch.cvnmechanoidwarfarecore — CloneVat, Reinforcement(s), PandoraAirstrike, gizmos, Rand
    // -------------------------------------------------------------------------
    [MpCompatFor("shunthewitch.cvnmechanoidwarfarecore")]
    internal class FieldV2Wave3bCvnMechCore
    {
        private const string Tag = "[MPCompat - Wave3B CVN] ";
        private static readonly MethodInfo MGetCurrentMap = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
        private static readonly MethodInfo MDetHomeMap = AccessTools.Method(typeof(FieldV2Wave3bCvnMechCore), nameof(DeterministicHomeMap));

        // CloneVat
        private static MethodInfo mVatSetPawnKind, mVatScanPawn, mVatCancel, mVatToggleKeep, mVatDevComplete, mVatInsertCard, mVatConsumeCorpse;
        private static MethodInfo mVatAddGene, mVatRemoveGene, mVatSetXeno, mVatSetXenoDirect, mVatToggleInherit, mVatToggleRand, mVatAddTrait, mVatRemoveTrait, mVatUnlockTrait;
        private static FieldInfo fDlgEditVat, fDlgEditHair, fDlgEditBody, fDlgEditBeard, fDlgEditBodyTat, fDlgEditFaceTat, fDlgEditSelHediff;
        private static FieldInfo fVatStoredPawn, fVatHair, fVatBody, fVatBeard, fVatBodyTat, fVatFaceTat;
        private static FieldInfo fVatSelGenes, fVatSelXeno, fVatInheritGenes, fVatRandGenes, fVatGenesToRemove, fVatGeneIsXeno, fVatUnlockedXeno;
        private static FieldInfo fVatSelTraits, fVatInheritTraits, fVatRandTraits;
        private static FieldInfo fDlgHediffPartDispThis, fDlgHediffPartDispPart;

        // Reinforcement (supports both Reinforcement.dll & Reinforcement_VF.dll)
        private static readonly List<Type> ReinfDialogTypes = new List<Type>();

        // PandoraAirstrike
        private static Type tPandoraComp;
        private static FieldInfo fPandoraThis, fPandoraUsedBy;
        private static MethodInfo mPandoraLambda;

        // Gizmo comps
        private static Type tDrillComp, tCorpseCleaner, tDeployUtil, tRobotFucker, tTurretCy, tTurretAir, tFunnelGizmo, tCompFunnel, tFunnelTargetEnum;
        private static readonly List<Type> WeatherCompTypes = new List<Type>();
        private static FieldInfo fDrillDisp0This, fDrillDisp0Item, fDrillDisp1This, fDrillDisp1Res, fDrillDisp2This, fDrillDisp2Res;
        private static FieldInfo fDrillSelRes, fDrillSelInd, fDrillSelWork, fDrillWorkDone;
        private static FieldInfo fDrillPropsResources, fDrillPropsBaseWork, fDrillPropsIsFixed;
        private static FieldInfo fDrillResDef, fDrillResFixed, fDrillResWork;
        private static FieldInfo fDrillModSettings, fDrillWorkMul;
        private static PropertyInfo pDrillProps;
        private static MethodInfo mCorpseCleanerLambda, mDeployCellLambda, mDeployEquipLambda, mRobotFuckerLambda;
        private static MethodInfo mTurretExtract, mTurretHoldFire, mTurretAirToggle;
        private static FieldInfo fFunnelOwnerPawn, fFunnelTurretComp;
        private static PropertyInfo pFunnelFocusFire, pFunnelAutoFireAtFocus, pFunnelAutoFire, pFunnelOnlyDraft, pFunnelDroneWork, pFunnelFireAtWill;
        private static MethodInfo mFunnelToggle, mFunnelSet;
        private static readonly Dictionary<Type, FieldInfo> WeatherDispThis = new Dictionary<Type, FieldInfo>();
        private static readonly Dictionary<Type, FieldInfo> WeatherDispOpt = new Dictionary<Type, FieldInfo>();
        private static readonly Dictionary<Type, PropertyInfo> WeatherPropsProp = new Dictionary<Type, PropertyInfo>();
        private static readonly Dictionary<Type, FieldInfo> WeatherPropsInfos = new Dictionary<Type, FieldInfo>();
        private static readonly Dictionary<Type, MethodInfo> WeatherInfoSetter = new Dictionary<Type, MethodInfo>();
        private static readonly Dictionary<Type, MethodInfo> WeatherToggleLambda = new Dictionary<Type, MethodInfo>();
        private static FieldInfo fUseLocalIdsOverride;

        public FieldV2Wave3bCvnMechCore(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bCvnMechCore);

            MP.RegisterSyncMethod(me, nameof(SyncVatSetPawnKind));
            MP.RegisterSyncMethod(me, nameof(SyncVatScanPawn));
            MP.RegisterSyncMethod(me, nameof(SyncVatSimpleAction));
            MP.RegisterSyncMethod(me, nameof(SyncVatDevComplete)).SetDebugOnly();
            MP.RegisterSyncMethod(me, nameof(SyncVatInsertCard));
            MP.RegisterSyncMethod(me, nameof(SyncVatGeneOp));
            MP.RegisterSyncMethod(me, nameof(SyncVatXenotype));
            MP.RegisterSyncMethod(me, nameof(SyncVatTraitOp));
            MP.RegisterSyncMethod(me, nameof(SyncVatAppearance));
            MP.RegisterSyncMethod(me, nameof(SyncVatConsumeCorpseTraits));
            MP.RegisterSyncMethod(me, nameof(SyncVatUnlockXenotype));
            MP.RegisterSyncMethod(me, nameof(SyncVatResetAllGenes));
            MP.RegisterSyncMethod(me, nameof(SyncVatSetFlag));
            MP.RegisterSyncMethod(me, nameof(SyncVatSetGeneXeno));
            MP.RegisterSyncMethod(me, nameof(SyncVatToggleGeneRemoval));
            MP.RegisterSyncMethod(me, nameof(SyncVatClearTraits));
            MP.RegisterSyncMethod(me, nameof(SyncVatToggleCosmeticGene));
            MP.RegisterSyncMethod(me, nameof(SyncVatEditHediff));
            MP.RegisterSyncMethod(me, nameof(SyncVatHediffPart));
            MP.RegisterSyncMethod(me, nameof(SyncVatRemoveHediff));
            MP.RegisterSyncMethod(me, nameof(SyncReinforcementActivate));
            MP.RegisterSyncMethod(me, nameof(SyncPandoraFireSupport));
            MP.RegisterSyncMethod(me, nameof(SyncDrillSelect));
            MP.RegisterSyncMethod(me, nameof(SyncMechWeatherSelect));
            MP.RegisterSyncMethod(me, nameof(SyncMechWeatherToggle));
            MP.RegisterSyncMethod(me, nameof(SyncCorpseCleaner));
            MP.RegisterSyncMethod(me, nameof(SyncDeployCell));
            MP.RegisterSyncMethod(me, nameof(SyncDeployEquip));
            MP.RegisterSyncMethod(me, nameof(SyncRobotFucker));
            MP.RegisterSyncMethod(me, nameof(SyncTurretCy));
            MP.RegisterSyncMethod(me, nameof(SyncFunnelBit));

            // 9a. CloneVat
            var tVat = AccessTools.TypeByName("CloneVat.Building_CustomGrowthVat");
            if (tVat != null)
            {
                mVatSetPawnKind = AccessTools.DeclaredMethod(tVat, "SetPawnKindToProduce", new[] { typeof(PawnKindDef), typeof(Pawn) });
                mVatScanPawn = AccessTools.DeclaredMethod(tVat, "ScanPawn", new[] { typeof(Pawn) });
                mVatCancel = MpMethodUtil.GetLambda(tVat, "GetCancelGrowthGizmo", lambdaOrdinal: 0);
                mVatToggleKeep = AccessTools.DeclaredMethod(tVat, "ToggleKeepProducing", Type.EmptyTypes);
                mVatDevComplete = MpMethodUtil.GetLambda(tVat, "GetDevCompleteGizmo", lambdaOrdinal: 0);
                mVatInsertCard = AccessTools.DeclaredMethod(tVat, "TryInsertDatacard", new[] { typeof(Thing) });
                mVatConsumeCorpse = AccessTools.DeclaredMethod(tVat, "ConsumeCorpseForAllTraits", new[] { typeof(Corpse) });
                mVatAddGene = AccessTools.DeclaredMethod(tVat, "AddGene", new[] { typeof(GeneDef), typeof(bool) });
                mVatRemoveGene = AccessTools.DeclaredMethod(tVat, "RemoveGene", new[] { typeof(GeneDef) });
                mVatSetXeno = AccessTools.DeclaredMethod(tVat, "SetXenotype", new[] { typeof(XenotypeDef) });
                mVatSetXenoDirect = AccessTools.DeclaredMethod(tVat, "SetXenotypeDirect", new[] { typeof(XenotypeDef) });
                mVatToggleInherit = AccessTools.DeclaredMethod(tVat, "ToggleInheritGenes", Type.EmptyTypes);
                mVatToggleRand = AccessTools.DeclaredMethod(tVat, "ToggleRandomizeGenes", Type.EmptyTypes);
                mVatAddTrait = AccessTools.DeclaredMethod(tVat, "AddTrait", new[] { typeof(TraitDef), typeof(int) });
                mVatRemoveTrait = AccessTools.DeclaredMethod(tVat, "RemoveTrait", new[] { typeof(TraitDef) });
                mVatUnlockTrait = AccessTools.DeclaredMethod(tVat, "UnlockTraitDegree", new[] { typeof(TraitDef), typeof(int) });

                fVatStoredPawn = AccessTools.Field(tVat, "storedPawn");
                fVatHair = AccessTools.Field(tVat, "selectedHair");
                fVatBody = AccessTools.Field(tVat, "selectedBodyType");
                fVatBeard = AccessTools.Field(tVat, "selectedBeard");
                fVatBodyTat = AccessTools.Field(tVat, "selectedBodyTattoo");
                fVatFaceTat = AccessTools.Field(tVat, "selectedFaceTattoo");
                fVatSelGenes = AccessTools.Field(tVat, "selectedGenes");
                fVatSelXeno = AccessTools.Field(tVat, "selectedXenotype");
                fVatInheritGenes = AccessTools.Field(tVat, "inheritGenesFromSource");
                fVatRandGenes = AccessTools.Field(tVat, "randomizeGenes");
                fVatGenesToRemove = AccessTools.Field(tVat, "genesToRemove");
                fVatGeneIsXeno = AccessTools.Field(tVat, "geneIsXenogene");
                fVatUnlockedXeno = AccessTools.Field(tVat, "unlockedXenotypes");
                fVatSelTraits = AccessTools.Field(tVat, "selectedTraits");
                fVatInheritTraits = AccessTools.Field(tVat, "inheritTraitsFromSource");
                fVatRandTraits = AccessTools.Field(tVat, "randomizeTraits");

                Track2SMF.Patch(mVatSetPawnKind, me, prefix: nameof(PreVatSetPawnKind), label: "Wave3B CVN Vat.SetPawnKindToProduce");
                Track2SMF.Patch(mVatScanPawn, me, prefix: nameof(PreVatScanPawn), label: "Wave3B CVN Vat.ScanPawn");
                Track2SMF.Patch(mVatCancel, me, prefix: nameof(PreVatCancel), label: "Wave3B CVN Vat.Cancel");
                Track2SMF.Patch(mVatToggleKeep, me, prefix: nameof(PreVatToggleKeep), label: "Wave3B CVN Vat.ToggleKeepProducing");
                Track2SMF.Patch(mVatDevComplete, me, prefix: nameof(PreVatDevComplete), label: "Wave3B CVN Vat.DevComplete");
                Track2SMF.Patch(mVatInsertCard, me, prefix: nameof(PreVatInsertCard), label: "Wave3B CVN Vat.TryInsertDatacard");
                Track2SMF.Patch(mVatConsumeCorpse, me, prefix: nameof(PreVatConsumeCorpse), label: "Wave3B CVN Vat.ConsumeCorpseForAllTraits");
                Track2SMF.Patch(mVatAddGene, me, prefix: nameof(PreVatAddGene), label: "Wave3B CVN Vat.AddGene");
                Track2SMF.Patch(mVatRemoveGene, me, prefix: nameof(PreVatRemoveGene), label: "Wave3B CVN Vat.RemoveGene");
                Track2SMF.Patch(mVatSetXeno, me, prefix: nameof(PreVatSetXeno), label: "Wave3B CVN Vat.SetXenotype");
                Track2SMF.Patch(mVatSetXenoDirect, me, prefix: nameof(PreVatSetXenoDirect), label: "Wave3B CVN Vat.SetXenotypeDirect");
                Track2SMF.Patch(mVatToggleInherit, me, prefix: nameof(PreVatToggleInherit), label: "Wave3B CVN Vat.ToggleInheritGenes");
                Track2SMF.Patch(mVatToggleRand, me, prefix: nameof(PreVatToggleRand), label: "Wave3B CVN Vat.ToggleRandomizeGenes");
                Track2SMF.Patch(mVatAddTrait, me, prefix: nameof(PreVatAddTrait), label: "Wave3B CVN Vat.AddTrait");
                Track2SMF.Patch(mVatRemoveTrait, me, prefix: nameof(PreVatRemoveTrait), label: "Wave3B CVN Vat.RemoveTrait");
                Track2SMF.Patch(mVatUnlockTrait, me, prefix: nameof(PreVatUnlockTrait), label: "Wave3B CVN Vat.UnlockTraitDegree");

                var tDlgEdit = AccessTools.TypeByName("CloneVat.Dialog_EditGenes");
                if (tDlgEdit != null)
                {
                    fDlgEditVat = AccessTools.Field(tDlgEdit, "vat");
                    fDlgEditHair = AccessTools.Field(tDlgEdit, "selectedHair");
                    fDlgEditBody = AccessTools.Field(tDlgEdit, "selectedBodyType");
                    fDlgEditBeard = AccessTools.Field(tDlgEdit, "selectedBeard");
                    fDlgEditBodyTat = AccessTools.Field(tDlgEdit, "selectedBodyTattoo");
                    fDlgEditFaceTat = AccessTools.Field(tDlgEdit, "selectedFaceTattoo");
                    fDlgEditSelHediff = AccessTools.Field(tDlgEdit, "selectedHediff");

                    Track2SMF.Patch(AccessTools.DeclaredMethod(tDlgEdit, "SaveAppearanceChanges"), me, prefix: nameof(PreVatSaveAppearance), label: "Wave3B CVN Dialog_EditGenes.SaveAppearanceChanges");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(tDlgEdit, "ConsumeCorpses", new[] { typeof(XenotypeDef), typeof(int) }), me, prefix: nameof(PreDlgConsumeCorpses), label: "Wave3B CVN Dialog_EditGenes.ConsumeCorpses");
                    Track2SMF.Patch(MpMethodUtil.GetLambda(tDlgEdit, "DrawGeneConfiguration", lambdaOrdinal: 0), me, prefix: nameof(PreDlgResetAllGenes), label: "Wave3B CVN Dialog_EditGenes ResetAll");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(tDlgEdit, "DrawGeneConfiguration", new[] { typeof(Rect) }), me, prefix: nameof(PreDlgGeneConfig), postfix: nameof(PostDlgGeneConfig), label: "Wave3B CVN Dialog_EditGenes GeneConfig flags");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(tDlgEdit, "DrawTraitConfigurationTab", new[] { typeof(Rect) }), me, prefix: nameof(PreDlgTraitConfig), postfix: nameof(PostDlgTraitConfig), label: "Wave3B CVN Dialog_EditGenes TraitConfig flags");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(tDlgEdit, "DrawGeneEntry", new[] { typeof(GeneDef), typeof(float), typeof(float) }), me, prefix: nameof(PreDlgGeneEntry), postfix: nameof(PostDlgGeneEntry), label: "Wave3B CVN Dialog_EditGenes GeneXeno toggle");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(tDlgEdit, "DrawGeneRemovalEntry", new[] { typeof(Gene), typeof(float), typeof(float) }), me, prefix: nameof(PreDlgGeneRemoval), postfix: nameof(PostDlgGeneRemoval), label: "Wave3B CVN Dialog_EditGenes GeneRemoval mark");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(tDlgEdit, "DrawUnlockedTraitDegreeSelection", new[] { typeof(Rect), typeof(float) }), me, prefix: nameof(PreDlgTraitSel), postfix: nameof(PostDlgTraitSel), label: "Wave3B CVN Dialog_EditGenes ClearTraits");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(tDlgEdit, "ToggleCosmeticGene", new[] { typeof(GeneDef), typeof(List<GeneDef>) }), me, prefix: nameof(PreDlgToggleCosmetic), label: "Wave3B CVN Dialog_EditGenes ToggleCosmeticGene");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(tDlgEdit, "ApplyAppearanceToPreview", Type.EmptyTypes), me, prefix: nameof(PreDlgSkipUiPreviewMutate), label: "Wave3B CVN Dialog_EditGenes ApplyAppearanceToPreview UI guard");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(tDlgEdit, "DrawHediffDetails", new[] { typeof(Rect) }), me, prefix: nameof(PreDlgHediffDetails), postfix: nameof(PostDlgHediffDetails), label: "Wave3B CVN Dialog_EditGenes DrawHediffDetails");

                    var mHPartNull = MpMethodUtil.GetLambda(tDlgEdit, "DrawHediffDetails", lambdaOrdinal: 0);
                    var mHPartSet = MpMethodUtil.GetLambda(tDlgEdit, "DrawHediffDetails", lambdaOrdinal: 1);
                    var mHRemove = MpMethodUtil.GetLambda(tDlgEdit, "DrawHediffDetails", lambdaOrdinal: 2);
                    Track2SMF.Patch(mHPartNull, me, prefix: nameof(PreDlgHediffPartNull), label: "Wave3B CVN Dialog_EditGenes HediffPart null");
                    if (mHPartSet != null)
                    {
                        fDlgHediffPartDispThis = AccessTools.Field(mHPartSet.DeclaringType, "<>4__this");
                        fDlgHediffPartDispPart = AccessTools.Field(mHPartSet.DeclaringType, "part");
                        Track2SMF.Patch(mHPartSet, me, prefix: nameof(PreDlgHediffPartSet), label: "Wave3B CVN Dialog_EditGenes HediffPart set");
                    }
                    Track2SMF.Patch(mHRemove, me, prefix: nameof(PreDlgHediffRemove), label: "Wave3B CVN Dialog_EditGenes HediffRemove");
                }

                fUseLocalIdsOverride = AccessTools.Field("Multiplayer.Client.Patches.UniqueIdsPatch:useLocalIdsOverride");
                var tDlgSelPk = AccessTools.TypeByName("CloneVat.Dialog_SelectPawnKind");
                if (tDlgSelPk != null)
                {
                    Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tDlgSelPk, "GeneratePawn", new[] { typeof(PawnKindDef) }),
                        me,
                        prefix: nameof(PreDlgPreviewGeneratePawn),
                        finalizer: nameof(FinDlgPreviewGeneratePawn),
                        label: "Wave3B CVN Dialog_SelectPawnKind.GeneratePawn local ID isolation");
                }
                var tDlgSelPkBook = AccessTools.TypeByName("CloneVat.Dialog_SelectPawnKindBook");
                if (tDlgSelPkBook != null)
                {
                    Track2SMF.Patch(
                        AccessTools.DeclaredMethod(tDlgSelPkBook, "GeneratePawn", new[] { typeof(PawnKindDef) }),
                        me,
                        prefix: nameof(PreDlgPreviewGeneratePawn),
                        finalizer: nameof(FinDlgPreviewGeneratePawn),
                        label: "Wave3B CVN Dialog_SelectPawnKindBook.GeneratePawn local ID isolation");
                }
            }

            // 9b. Reinforcement (iterate ALL assemblies to catch both Reinforcement.dll & Reinforcement_VF.dll)
            var seenReinf = new HashSet<Type>();
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type tGc = null, tDlg = null, tTile = null;
                try
                {
                    tGc = asm.GetType("Reinforcement.GameComponent_ReinforcementArrival", false);
                    tDlg = asm.GetType("Reinforcement.Dialog_ChooseArrivalMode", false);
                    tTile = asm.GetType("Reinforcement.CompFireSupportTileTargetter", false);
                }
                catch { continue; }

                if (tGc != null && seenReinf.Add(tGc))
                {
                    var mDoArr = AccessTools.DeclaredMethod(tGc, "DoArrival");
                    if (CanInspectMethodBody(mDoArr))
                        Track2SMF.Patch(mDoArr, me, transpiler: nameof(TranspileDoArrivalCurrentMap), label: "Wave3B CVN Reinf DoArrival (" + asm.GetName().Name + ")");
                }
                if (tDlg != null && seenReinf.Add(tDlg))
                {
                    ReinfDialogTypes.Add(tDlg);
                    var mAct = AccessTools.DeclaredMethod(tDlg, "ActivateEvent");
                    var mRaid = AccessTools.DeclaredMethod(tDlg, "DoRaidOnTarget");
                    Track2SMF.Patch(mAct, me, prefix: nameof(PreReinfActivate), transpiler: nameof(TranspileDropCurrentMap), label: "Wave3B CVN Reinf ActivateEvent (" + asm.GetName().Name + ")");
                    Track2SMF.Patch(mRaid, me, prefix: nameof(PreReinfDoRaid), transpiler: nameof(TranspileDropCurrentMap), label: "Wave3B CVN Reinf DoRaidOnTarget (" + asm.GetName().Name + ")");
                }
                if (tTile != null && seenReinf.Add(tTile))
                {
                    // Only DoRaidOnTarget and DrawRadiusRing read Find.CurrentMap
                    foreach (var mName in new[] { "DoRaidOnTarget", "DrawRadiusRing" })
                    {
                        var m = AccessTools.DeclaredMethod(tTile, mName);
                        if (CanInspectMethodBody(m))
                            Track2SMF.Patch(m, me, transpiler: nameof(TranspileDropCurrentMap), label: "Wave3B CVN Reinf TileTargetter." + mName);
                    }
                }
            }

            // 9c. PandoraAirstrike
            tPandoraComp = AccessTools.TypeByName("PandoraAirstrike.CompUseEffect_FireSupport");
            if (tPandoraComp != null)
            {
                mPandoraLambda = MpMethodUtil.GetLambda(tPandoraComp, "DoEffect", lambdaOrdinal: 0);
                if (mPandoraLambda != null)
                {
                    fPandoraThis = AccessTools.Field(mPandoraLambda.DeclaringType, "<>4__this");
                    fPandoraUsedBy = AccessTools.Field(mPandoraLambda.DeclaringType, "usedBy");
                    Track2SMF.Patch(mPandoraLambda, me, prefix: nameof(PrePandoraFire), label: "Wave3B CVN PandoraAirstrike FireSupport");
                }
            }

            // 9d. CompResourceDrill (verified against CompProperties_ResourceDrill & CompResourceDrill)
            tDrillComp = AccessTools.TypeByName("CVN_EnhancedResourceDrill.CompResourceDrill");
            if (tDrillComp != null)
            {
                fDrillSelRes = AccessTools.Field(tDrillComp, "SelResource");
                fDrillSelInd = AccessTools.Field(tDrillComp, "SelResourceInd");
                fDrillSelWork = AccessTools.Field(tDrillComp, "SelWorkAmount");
                fDrillWorkDone = AccessTools.Field(tDrillComp, "WorkDone");
                pDrillProps = AccessTools.Property(tDrillComp, "Props");

                var tDrillProps = pDrillProps?.PropertyType;
                if (tDrillProps != null)
                {
                    fDrillPropsResources = AccessTools.Field(tDrillProps, "drillableResources");
                    fDrillPropsBaseWork = AccessTools.Field(tDrillProps, "baseWorkAmount");
                    fDrillPropsIsFixed = AccessTools.Field(tDrillProps, "isFixedWorkAmount");
                }
                var tDrillRes = AccessTools.TypeByName("CVN_EnhancedResourceDrill.DrillableResource");
                if (tDrillRes != null)
                {
                    fDrillResDef = AccessTools.Field(tDrillRes, "thingDef");
                    fDrillResFixed = AccessTools.Field(tDrillRes, "fixedWorkAmount");
                    fDrillResWork = AccessTools.Field(tDrillRes, "workAmount");
                }
                var tDrillMod = AccessTools.TypeByName("CVN_EnhancedResourceDrill.ResourceDrillMod");
                var tDrillSet = AccessTools.TypeByName("CVN_EnhancedResourceDrill.ResourceDrillSetting");
                if (tDrillMod != null && tDrillSet != null)
                {
                    fDrillModSettings = AccessTools.Field(tDrillMod, "settings");
                    fDrillWorkMul = AccessTools.Field(tDrillSet, "workAmountMul");
                }

                var mD2 = MpMethodUtil.GetLambda(tDrillComp, "CompGetGizmosExtra", lambdaOrdinal: 2);
                if (mD2 != null)
                {
                    fDrillDisp0This = AccessTools.Field(mD2.DeclaringType, "<>4__this");
                    fDrillDisp0Item = AccessTools.Field(mD2.DeclaringType, "item");
                    Track2SMF.Patch(mD2, me, prefix: nameof(PreDrillOpt0), label: "Wave3B CVN Drill opt0");
                }
                var mD5 = MpMethodUtil.GetLambda(tDrillComp, "CompGetGizmosExtra", lambdaOrdinal: 5);
                if (mD5 != null)
                {
                    fDrillDisp1This = AccessTools.Field(mD5.DeclaringType, "<>4__this");
                    fDrillDisp1Res = AccessTools.Field(mD5.DeclaringType, "resource");
                    Track2SMF.Patch(mD5, me, prefix: nameof(PreDrillOpt1), label: "Wave3B CVN Drill opt1");
                }
                var mD7 = MpMethodUtil.GetLambda(tDrillComp, "CompGetGizmosExtra", lambdaOrdinal: 7);
                if (mD7 != null)
                {
                    fDrillDisp2This = AccessTools.Field(mD7.DeclaringType, "<>4__this");
                    fDrillDisp2Res = AccessTools.Field(mD7.DeclaringType, "resource");
                    Track2SMF.Patch(mD7, me, prefix: nameof(PreDrillOpt2), label: "Wave3B CVN Drill opt2");
                }
            }

            // 9e. CompMechWeatherController (BOTH MechWeatherController & CVNPatronAbilities)
            foreach (var wName in new[] { "MechWeatherController.CompMechWeatherController", "CVNPatronAbilities.CompMechWeatherController" })
            {
                var tw = AccessTools.TypeByName(wName);
                if (tw == null) continue;
                WeatherCompTypes.Add(tw);
                var pProps = AccessTools.Property(tw, "Props");
                if (pProps != null)
                {
                    WeatherPropsProp[tw] = pProps;
                    var fInfos = AccessTools.Field(pProps.PropertyType, "WeatherInfos");
                    if (fInfos != null) WeatherPropsInfos[tw] = fInfos;
                }
                var mSetInfo = AccessTools.PropertySetter(tw, "WeatherInfo");
                if (mSetInfo != null) WeatherInfoSetter[tw] = mSetInfo;

                var mPick = MpMethodUtil.GetLambda(tw, "CompGetGizmosExtra", lambdaOrdinal: 1);
                if (mPick != null)
                {
                    WeatherDispThis[mPick.DeclaringType] = AccessTools.Field(mPick.DeclaringType, "<>4__this");
                    WeatherDispOpt[mPick.DeclaringType] = AccessTools.Field(mPick.DeclaringType, "option");
                    Track2SMF.Patch(mPick, me, prefix: nameof(PreMechWeatherPick), label: "Wave3B CVN " + wName + " pick");
                }
                var mTog = MpMethodUtil.GetLambda(tw, "CompGetGizmosExtra", lambdaOrdinal: 3);
                if (mTog != null)
                {
                    WeatherToggleLambda[tw] = mTog;
                    Track2SMF.Patch(mTog, me, prefix: nameof(PreMechWeatherToggle), label: "Wave3B CVN " + wName + " toggle");
                }
            }

            // 9f. CompCorpseCleaner, CompDeployUtility, CompRobotFucker, TurretGun_cy, AirDefense_cy, FunnelBit
            tCorpseCleaner = AccessTools.TypeByName("CVN_CorpseCleaner.CompCorpseCleaner");
            if (tCorpseCleaner != null)
            {
                mCorpseCleanerLambda = MpMethodUtil.GetLambda(tCorpseCleaner, "CompGetGizmosExtra", lambdaOrdinal: 0);
                Track2SMF.Patch(mCorpseCleanerLambda, me, prefix: nameof(PreCorpseCleaner), label: "Wave3B CVN CorpseCleaner");
            }

            tDeployUtil = AccessTools.TypeByName("DeployableUtility.CompDeployUtility");
            if (tDeployUtil != null)
            {
                mDeployCellLambda = MpMethodUtil.GetLambda(tDeployUtil, "CompGetWornGizmosExtra", lambdaOrdinal: 3);
                mDeployEquipLambda = MpMethodUtil.GetLambda(tDeployUtil, "CompGetWornGizmosExtra", lambdaOrdinal: 2);
                Track2SMF.Patch(mDeployCellLambda, me, prefix: nameof(PreDeployCell), label: "Wave3B CVN DeployUtility cell");
                Track2SMF.Patch(mDeployEquipLambda, me, prefix: nameof(PreDeployEquip), label: "Wave3B CVN DeployUtility equip");
            }

            tRobotFucker = AccessTools.TypeByName("RobotFuckerExe.CompRobotFucker");
            if (tRobotFucker != null)
            {
                mRobotFuckerLambda = MpMethodUtil.GetLambda(tRobotFucker, "CompGetGizmosExtra", lambdaOrdinal: 1);
                Track2SMF.Patch(mRobotFuckerLambda, me, prefix: nameof(PreRobotFucker), label: "Wave3B CVN CompRobotFucker");
            }

            tTurretCy = AccessTools.TypeByName("CornStarchAdditionOne.Building_TurretGun_cy");
            if (tTurretCy != null)
            {
                mTurretExtract = MpMethodUtil.GetLambda(tTurretCy, "GetGizmos", lambdaOrdinal: 0);
                mTurretHoldFire = MpMethodUtil.GetLambda(tTurretCy, "GetGizmos", lambdaOrdinal: 1);
                Track2SMF.Patch(mTurretExtract, me, prefix: nameof(PreTurretExtract), label: "Wave3B CVN TurretCy ExtractShell");
                Track2SMF.Patch(mTurretHoldFire, me, prefix: nameof(PreTurretHoldFire), label: "Wave3B CVN TurretCy HoldFire");
            }

            tTurretAir = AccessTools.TypeByName("CornStarchAdditionOne.Building_TurretGunAirDefense_cy");
            if (tTurretAir != null)
            {
                mTurretAirToggle = MpMethodUtil.GetLambda(tTurretAir, "GetGizmos", lambdaOrdinal: 0);
                Track2SMF.Patch(mTurretAirToggle, me, prefix: nameof(PreTurretAirToggle), label: "Wave3B CVN TurretAirDefense Toggle");
            }

            tFunnelGizmo = AccessTools.TypeByName("FunnelBit.Gizmo_FunnelBitBase");
            if (tFunnelGizmo != null)
            {
                fFunnelOwnerPawn = AccessTools.Field(tFunnelGizmo, "pawn");
                fFunnelTurretComp = AccessTools.Field(tFunnelGizmo, "turretComp");
                mFunnelToggle = AccessTools.DeclaredMethod(tFunnelGizmo, "ToggleFireAtWill");
                mFunnelSet = AccessTools.DeclaredMethod(tFunnelGizmo, "SetFireAtWill");
                tCompFunnel = fFunnelTurretComp?.FieldType;
                tFunnelTargetEnum = mFunnelToggle?.GetParameters()[0].ParameterType;
                if (tCompFunnel != null)
                {
                    pFunnelFocusFire = AccessTools.Property(tCompFunnel, "FocusFire");
                    pFunnelAutoFireAtFocus = AccessTools.Property(tCompFunnel, "AutoFireAtFocus");
                    pFunnelAutoFire = AccessTools.Property(tCompFunnel, "AutoFire");
                    pFunnelOnlyDraft = AccessTools.Property(tCompFunnel, "OnlyAutoFireWhileDraft");
                    pFunnelDroneWork = AccessTools.Property(tCompFunnel, "DroneWorkEnabled");
                    pFunnelFireAtWill = AccessTools.Property(tCompFunnel, "FireAtWill");
                }
                Track2SMF.Patch(mFunnelToggle, me, prefix: nameof(PreFunnelToggle), label: "Wave3B CVN FunnelBit ToggleFireAtWill");
                Track2SMF.Patch(mFunnelSet, me, prefix: nameof(PreFunnelSet), label: "Wave3B CVN FunnelBit SetFireAtWill");
            }
            // Note: Haloshields, Eclairbeam, and FleckMaker_cy PushPopRand guards are already installed by FieldV2GoreClockFixes.cs:666-699
        }

        private static readonly MethodInfo MResolveArrivalMap = AccessTools.Method(typeof(FieldV2Wave3bCvnMechCore), nameof(ResolveArrivalMap));

        private static bool CanInspectMethodBody(MethodBase m)
        {
            if (m == null) return false;
            try { return m.GetMethodBody() != null; }
            catch { return false; }
        }

        private static Map ResolveArrivalMap(object gc)
        {
            if (!MP.IsInMultiplayer) return Find.CurrentMap;
            var sm = gc != null ? AccessTools.Field(gc.GetType(), "spawnMap")?.GetValue(gc) as Map : null;
            return sm ?? Track2SMF.DeterministicPlayerHomeMap();
        }

        private static IEnumerable<CodeInstruction> TranspileDoArrivalCurrentMap(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MGetCurrentMap != null && ci.Calls(MGetCurrentMap))
                {
                    var ld = new CodeInstruction(OpCodes.Ldarg_0);
                    ld.labels.AddRange(ci.labels);
                    ld.blocks.AddRange(ci.blocks);
                    yield return ld;
                    yield return new CodeInstruction(OpCodes.Call, MResolveArrivalMap);
                    continue;
                }
                yield return ci;
            }
        }

        private static Map DeterministicHomeMap()
            => MP.IsInMultiplayer ? Track2SMF.DeterministicPlayerHomeMap() : Find.CurrentMap;

        private static IEnumerable<CodeInstruction> TranspileDropCurrentMap(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MGetCurrentMap != null && ci.Calls(MGetCurrentMap))
                {
                    var repl = new CodeInstruction(OpCodes.Call, MDetHomeMap);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                    continue;
                }
                yield return ci;
            }
        }

        // --- CloneVat handlers ---
        private static bool PreVatSetPawnKind(Building __instance, PawnKindDef __0, Pawn __1)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            // Only pass pawnId if the pawn is an existing world/map pawn; unspawned UI preview pawns are generated deterministically inside sync
            int realPawnId = (__1 != null && Wave3aUtil.FindPawnByThingId(__1.thingIDNumber) != null) ? __1.thingIDNumber : -1;
            SyncVatSetPawnKind(__instance, __0, realPawnId);
            return false;
        }
        private static void PreDlgPreviewGeneratePawn(out (bool set, bool prev) __state)
        {
            __state = default;
            if (!Wave3aUtil.InMpUi() || fUseLocalIdsOverride == null) return;
            bool prev = (bool)fUseLocalIdsOverride.GetValue(null);
            fUseLocalIdsOverride.SetValue(null, true);
            __state = (true, prev);
        }

        private static void FinDlgPreviewGeneratePawn((bool set, bool prev) __state)
        {
            if (__state.set && fUseLocalIdsOverride != null)
                fUseLocalIdsOverride.SetValue(null, __state.prev);
        }

        private static Pawn GenerateVatPreviewPawn(PawnKindDef pawnKind, Faction fac)
        {
            if (pawnKind == null) return null;
            Rand.PushState(Gen.HashCombineInt(GenText.StableStringHash(pawnKind.defName ?? ""), Find.World?.info?.Seed ?? 0));
            try
            {
                Pawn pawn;
                if (pawnKind.RaceProps.Humanlike)
                {
                    pawn = PawnGenerator.GeneratePawn(pawnKind, fac);
                    if (pawn != null)
                    {
                        var ext = pawnKind.modExtensions?.FirstOrDefault(e => e != null && e.GetType().Name == "GrowthVatPawnKindDefExtension");
                        bool spawnEq = ext != null && (bool)(AccessTools.Field(ext.GetType(), "spawnWithEquipment")?.GetValue(ext) ?? false);
                        if (ext != null && !spawnEq)
                        {
                            pawn.equipment?.DestroyAllEquipment();
                            pawn.apparel?.DestroyAll();
                        }
                    }
                }
                else
                {
                    var req = new PawnGenerationRequest(
                        pawnKind, fac, PawnGenerationContext.NonPlayer,
                        fixedBiologicalAge: 0f, fixedChronologicalAge: 0f, tile: null,
                        forceGenerateNewPawn: true, allowDead: false, allowDowned: true,
                        canGeneratePawnRelations: false, mustBeCapableOfViolence: false,
                        colonistRelationChanceFactor: 1f, forceAddFreeWarmLayerIfNeeded: false,
                        allowGay: true, allowPregnant: false, allowFood: false, allowAddictions: true,
                        inhabitant: false, certainlyBeenInCryptosleep: false,
                        forceRedressWorldPawnIfFormerColonist: false, worldPawnFactionDoesntMatter: false,
                        biocodeWeaponChance: 0f, biocodeApparelChance: 0f,
                        extraPawnForExtraRelationChance: null, relationWithExtraPawnChanceFactor: 1f,
                        validatorPreGear: p => p != null && !p.Spawned,
                        validatorPostGear: p => p != null && !p.Spawned);
                    pawn = PawnGenerator.GeneratePawn(req);
                }
                if (pawn != null)
                {
                    if (pawn.needs == null) pawn.needs = new Pawn_NeedsTracker(pawn);
                    if (pawn.story == null && pawn.RaceProps.Humanlike) pawn.story = new Pawn_StoryTracker(pawn);
                }
                return pawn;
            }
            catch { return null; }
            finally { Rand.PopState(); }
        }
        private static void SyncVatSetPawnKind(Building vat, PawnKindDef kind, int pawnId)
        {
            if (vat == null || vat.Destroyed || kind == null || mVatSetPawnKind == null) return;
            var fac = vat.Faction ?? FullCust3.LowestRealPlayerIfSpectator(Faction.OfPlayer);
            var pawn = pawnId >= 0 ? Wave3aUtil.FindPawnByThingId(pawnId) : GenerateVatPreviewPawn(kind, fac);
            bool pushed = false;
            if (fac != null && Track2SMF.IsRealPlayerFaction(fac)) { FullCust3.Push(vat.Map, fac); pushed = true; }
            try { mVatSetPawnKind.Invoke(vat, new object[] { kind, pawn }); }
            finally { if (pushed) FullCust3.Pop(vat.Map); }
        }

        private static bool PreVatScanPawn(Building __instance, Pawn __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || __0 == null) return true;
            SyncVatScanPawn(__instance, __0);
            return false;
        }
        private static void SyncVatScanPawn(Building vat, Pawn pawn)
        {
            if (vat == null || vat.Destroyed || pawn == null || mVatScanPawn == null) return;
            mVatScanPawn.Invoke(vat, new object[] { pawn });
        }

        private static bool PreVatCancel(Building __instance) => HandleVatSimple(__instance, 0);
        private static bool PreVatToggleKeep(Building __instance) => HandleVatSimple(__instance, 1);
        private static bool PreVatToggleInherit(Building __instance) => HandleVatSimple(__instance, 2);
        private static bool PreVatToggleRand(Building __instance) => HandleVatSimple(__instance, 3);

        private static bool HandleVatSimple(Building vat, int op)
        {
            if (!Wave3aUtil.InMpUi() || vat == null) return true;
            SyncVatSimpleAction(vat, op);
            return false;
        }
        private static void SyncVatSimpleAction(Building vat, int op)
        {
            if (vat == null || vat.Destroyed) return;
            switch (op)
            {
                case 0: mVatCancel?.Invoke(vat, null); break;
                case 1: mVatToggleKeep?.Invoke(vat, null); break;
                case 2: mVatToggleInherit?.Invoke(vat, null); break;
                case 3: mVatToggleRand?.Invoke(vat, null); break;
            }
        }

        private static bool PreVatDevComplete(Building __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncVatDevComplete(__instance);
            return false;
        }
        private static void SyncVatDevComplete(Building vat)
        {
            if (vat != null && !vat.Destroyed) mVatDevComplete?.Invoke(vat, null);
        }

        private static bool PreVatInsertCard(Building __instance, Thing __0, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || __0 == null) return true;
            SyncVatInsertCard(__instance, __0);
            __result = true;
            return false;
        }
        private static void SyncVatInsertCard(Building vat, Thing card)
        {
            if (vat != null && !vat.Destroyed && card != null && !card.Destroyed)
                mVatInsertCard?.Invoke(vat, new object[] { card });
        }

        private static bool PreVatAddGene(Building __instance, GeneDef __0, bool __1)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || __0 == null) return true;
            SyncVatGeneOp(__instance, __0, true, __1);
            return false;
        }
        private static bool PreVatRemoveGene(Building __instance, GeneDef __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || __0 == null) return true;
            SyncVatGeneOp(__instance, __0, false, false);
            return false;
        }
        private static void SyncVatGeneOp(Building vat, GeneDef gene, bool add, bool asXeno)
        {
            if (vat == null || vat.Destroyed || gene == null) return;
            if (add) mVatAddGene?.Invoke(vat, new object[] { gene, asXeno });
            else mVatRemoveGene?.Invoke(vat, new object[] { gene });
        }

        private static bool PreVatSetXeno(Building __instance, XenotypeDef __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncVatXenotype(__instance, __0, false);
            return false;
        }
        private static bool PreVatSetXenoDirect(Building __instance, XenotypeDef __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncVatXenotype(__instance, __0, true);
            return false;
        }
        private static void SyncVatXenotype(Building vat, XenotypeDef xeno, bool direct)
        {
            if (vat == null || vat.Destroyed) return;
            if (direct) mVatSetXenoDirect?.Invoke(vat, new object[] { xeno });
            else mVatSetXeno?.Invoke(vat, new object[] { xeno });
        }

        private static bool PreVatAddTrait(Building __instance, TraitDef __0, int __1) => HandleVatTrait(__instance, __0, __1, 0);
        private static bool PreVatRemoveTrait(Building __instance, TraitDef __0) => HandleVatTrait(__instance, __0, 0, 1);
        private static bool PreVatUnlockTrait(Building __instance, TraitDef __0, int __1) => HandleVatTrait(__instance, __0, __1, 2);
        private static bool HandleVatTrait(Building vat, TraitDef td, int deg, int op)
        {
            if (!Wave3aUtil.InMpUi() || vat == null || td == null) return true;
            SyncVatTraitOp(vat, td, deg, op);
            return false;
        }
        private static void SyncVatTraitOp(Building vat, TraitDef td, int deg, int op)
        {
            if (vat == null || vat.Destroyed || td == null) return;
            if (op == 0) mVatAddTrait?.Invoke(vat, new object[] { td, deg });
            else if (op == 1) mVatRemoveTrait?.Invoke(vat, new object[] { td });
            else if (op == 2) mVatUnlockTrait?.Invoke(vat, new object[] { td, deg });
        }

        private static bool PreVatSaveAppearance(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || fDlgEditVat == null) return true;
            var vat = fDlgEditVat.GetValue(__instance) as Building;
            if (vat == null) return true;
            SyncVatAppearance(
                vat,
                fDlgEditHair?.GetValue(__instance) as HairDef,
                fDlgEditBody?.GetValue(__instance) as BodyTypeDef,
                fDlgEditBeard?.GetValue(__instance) as BeardDef,
                fDlgEditBodyTat?.GetValue(__instance) as TattooDef,
                fDlgEditFaceTat?.GetValue(__instance) as TattooDef);
            return false;
        }
        private static void SyncVatAppearance(Building vat, HairDef hair, BodyTypeDef body, BeardDef beard, TattooDef bodyTat, TattooDef faceTat)
        {
            if (vat == null || vat.Destroyed) return;
            fVatHair?.SetValue(vat, hair);
            fVatBody?.SetValue(vat, body);
            fVatBeard?.SetValue(vat, beard);
            fVatBodyTat?.SetValue(vat, bodyTat);
            fVatFaceTat?.SetValue(vat, faceTat);
            if (fVatStoredPawn?.GetValue(vat) is Pawn sp)
            {
                if (sp.story != null)
                {
                    if (body != null) sp.story.bodyType = body;
                    if (hair != null) sp.story.hairDef = hair;
                }
                if (sp.style != null)
                {
                    if (beard != null) sp.style.beardDef = beard;
                    if (bodyTat != null) sp.style.BodyTattoo = bodyTat;
                    if (faceTat != null) sp.style.FaceTattoo = faceTat;
                }
                PortraitsCache.SetDirty(sp);
                sp.Drawer?.renderer?.SetAllGraphicsDirty();
            }
        }

        private static bool PreVatConsumeCorpse(Building __instance, Corpse __0, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || __0 == null) return true;
            SyncVatConsumeCorpseTraits(__instance, __0);
            __result = false;
            return false;
        }
        private static void SyncVatConsumeCorpseTraits(Building vat, Thing corpseThing)
        {
            if (vat == null || vat.Destroyed || corpseThing is not Corpse c || c.Destroyed || mVatConsumeCorpse == null) return;
            mVatConsumeCorpse.Invoke(vat, new object[] { c });
        }

        private static bool PreDlgConsumeCorpses(object __instance, XenotypeDef __0, int __1, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || __0 == null || fDlgEditVat == null) return true;
            var vat = fDlgEditVat.GetValue(__instance) as Building;
            if (vat == null) return true;
            SyncVatUnlockXenotype(vat, __0, __1);
            __result = false;
            return false;
        }
        private static void SyncVatUnlockXenotype(Building vat, XenotypeDef xeno, int count)
        {
            if (vat == null || vat.Destroyed || vat.Map == null || xeno == null || count <= 0 || fVatUnlockedXeno == null) return;
            var set = fVatUnlockedXeno.GetValue(vat) as HashSet<XenotypeDef>;
            if (set != null && set.Contains(xeno)) return;
            var corpses = vat.Map.listerThings.ThingsInGroup(ThingRequestGroup.Corpse)
                .OfType<Corpse>()
                .Where(c => c != null && !c.Destroyed && c.InnerPawn?.genes?.Xenotype == xeno)
                .Take(count).ToList();
            if (corpses.Count < count) return;
            for (int i = 0; i < corpses.Count; i++) corpses[i].Destroy();
            if (set == null) { set = new HashSet<XenotypeDef>(); fVatUnlockedXeno.SetValue(vat, set); }
            set.Add(xeno);
            Messages.Message(xeno.LabelCap + " unlocked!", MessageTypeDefOf.PositiveEvent);
        }

        private static bool PreDlgResetAllGenes(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || fDlgEditVat == null) return true;
            var vat = fDlgEditVat.GetValue(__instance) as Building;
            if (vat == null) return true;
            SyncVatResetAllGenes(vat);
            return false;
        }
        private static void SyncVatResetAllGenes(Building vat)
        {
            if (vat == null || vat.Destroyed) return;
            (fVatSelGenes?.GetValue(vat) as IList)?.Clear();
            fVatSelXeno?.SetValue(vat, XenotypeDefOf.Baseliner);
            fVatInheritGenes?.SetValue(vat, false);
            fVatRandGenes?.SetValue(vat, false);
            (fVatGenesToRemove?.GetValue(vat) as IList)?.Clear();
        }

        private static void PreDlgGeneConfig(object __instance, out (Building vat, bool inh, bool rand) __state)
        {
            __state = default;
            if (!Wave3aUtil.InMpUi() || __instance == null || fDlgEditVat == null) return;
            var vat = fDlgEditVat.GetValue(__instance) as Building;
            if (vat == null) return;
            __state = (vat, fVatInheritGenes != null && (bool)fVatInheritGenes.GetValue(vat), fVatRandGenes != null && (bool)fVatRandGenes.GetValue(vat));
        }
        private static void PostDlgGeneConfig((Building vat, bool inh, bool rand) __state)
        {
            if (__state.vat == null || !Wave3aUtil.InMpUi()) return;
            if (fVatInheritGenes != null)
            {
                bool cur = (bool)fVatInheritGenes.GetValue(__state.vat);
                if (cur != __state.inh) { fVatInheritGenes.SetValue(__state.vat, __state.inh); SyncVatSetFlag(__state.vat, 0, cur); }
            }
            if (fVatRandGenes != null)
            {
                bool cur = (bool)fVatRandGenes.GetValue(__state.vat);
                if (cur != __state.rand) { fVatRandGenes.SetValue(__state.vat, __state.rand); SyncVatSetFlag(__state.vat, 1, cur); }
            }
        }

        private static void PreDlgTraitConfig(object __instance, out (Building vat, bool inh, bool rand) __state)
        {
            __state = default;
            if (!Wave3aUtil.InMpUi() || __instance == null || fDlgEditVat == null) return;
            var vat = fDlgEditVat.GetValue(__instance) as Building;
            if (vat == null) return;
            __state = (vat, fVatInheritTraits != null && (bool)fVatInheritTraits.GetValue(vat), fVatRandTraits != null && (bool)fVatRandTraits.GetValue(vat));
        }
        private static void PostDlgTraitConfig((Building vat, bool inh, bool rand) __state)
        {
            if (__state.vat == null || !Wave3aUtil.InMpUi()) return;
            if (fVatInheritTraits != null)
            {
                bool cur = (bool)fVatInheritTraits.GetValue(__state.vat);
                if (cur != __state.inh) { fVatInheritTraits.SetValue(__state.vat, __state.inh); SyncVatSetFlag(__state.vat, 2, cur); }
            }
            if (fVatRandTraits != null)
            {
                bool cur = (bool)fVatRandTraits.GetValue(__state.vat);
                if (cur != __state.rand) { fVatRandTraits.SetValue(__state.vat, __state.rand); SyncVatSetFlag(__state.vat, 3, cur); }
            }
        }

        private static void SyncVatSetFlag(Building vat, int flagIdx, bool val)
        {
            if (vat == null || vat.Destroyed) return;
            switch (flagIdx)
            {
                case 0: fVatInheritGenes?.SetValue(vat, val); break;
                case 1: fVatRandGenes?.SetValue(vat, val); break;
                case 2: fVatInheritTraits?.SetValue(vat, val); break;
                case 3: fVatRandTraits?.SetValue(vat, val); break;
            }
        }

        private static void PreDlgGeneEntry(object __instance, GeneDef __0, out (Building vat, GeneDef gene, bool hadKey, bool prevVal) __state)
        {
            __state = default;
            if (!Wave3aUtil.InMpUi() || __instance == null || __0 == null || fDlgEditVat == null || fVatGeneIsXeno == null) return;
            var vat = fDlgEditVat.GetValue(__instance) as Building;
            if (vat == null || fVatGeneIsXeno.GetValue(vat) is not Dictionary<GeneDef, bool> dict) return;
            bool had = dict.TryGetValue(__0, out bool v);
            __state = (vat, __0, had, had ? v : true);
        }
        private static void PostDlgGeneEntry((Building vat, GeneDef gene, bool hadKey, bool prevVal) __state)
        {
            if (__state.vat == null || __state.gene == null || fVatGeneIsXeno == null) return;
            if (fVatGeneIsXeno.GetValue(__state.vat) is not Dictionary<GeneDef, bool> dict) return;
            bool cur = dict.TryGetValue(__state.gene, out bool v) ? v : true;
            if (cur != __state.prevVal)
            {
                if (__state.hadKey) dict[__state.gene] = __state.prevVal;
                else dict.Remove(__state.gene);
                SyncVatSetGeneXeno(__state.vat, __state.gene, cur);
            }
        }
        private static void SyncVatSetGeneXeno(Building vat, GeneDef gene, bool asXeno)
        {
            if (vat == null || vat.Destroyed || gene == null || fVatGeneIsXeno == null) return;
            if (fVatGeneIsXeno.GetValue(vat) is Dictionary<GeneDef, bool> dict)
                dict[gene] = asXeno;
        }

        private static void PreDlgGeneRemoval(object __instance, Gene __0, out (Building vat, Gene gene, bool prevMarked) __state)
        {
            __state = default;
            if (!Wave3aUtil.InMpUi() || __instance == null || __0 == null || fDlgEditVat == null || fVatGenesToRemove == null) return;
            var vat = fDlgEditVat.GetValue(__instance) as Building;
            if (vat == null || fVatGenesToRemove.GetValue(vat) is not List<Gene> list) return;
            __state = (vat, __0, list.Contains(__0));
        }
        private static void PostDlgGeneRemoval((Building vat, Gene gene, bool prevMarked) __state)
        {
            if (__state.vat == null || __state.gene?.def == null || fVatGenesToRemove == null) return;
            if (fVatGenesToRemove.GetValue(__state.vat) is not List<Gene> list) return;
            bool cur = list.Contains(__state.gene);
            if (cur != __state.prevMarked)
            {
                if (__state.prevMarked) list.Add(__state.gene);
                else list.Remove(__state.gene);
                SyncVatToggleGeneRemoval(__state.vat, __state.gene.def, cur);
            }
        }
        private static void SyncVatToggleGeneRemoval(Building vat, GeneDef geneDef, bool mark)
        {
            if (vat == null || vat.Destroyed || geneDef == null || fVatGenesToRemove == null || fVatStoredPawn == null) return;
            if (fVatStoredPawn.GetValue(vat) is not Pawn sp || sp.genes == null) return;
            if (fVatGenesToRemove.GetValue(vat) is not List<Gene> list) return;
            var g = sp.genes.GetGene(geneDef);
            if (g == null) return;
            if (mark) { if (!list.Contains(g)) list.Add(g); }
            else list.Remove(g);
        }

        private static void PreDlgTraitSel(object __instance, out (Building vat, List<object> snap) __state)
        {
            __state = default;
            if (!Wave3aUtil.InMpUi() || __instance == null || fDlgEditVat == null || fVatSelTraits == null) return;
            var vat = fDlgEditVat.GetValue(__instance) as Building;
            if (vat == null || fVatSelTraits.GetValue(vat) is not IList list || list.Count == 0) return;
            var snap = new List<object>(list.Count);
            for (int i = 0; i < list.Count; i++) snap.Add(list[i]);
            __state = (vat, snap);
        }
        private static void PostDlgTraitSel((Building vat, List<object> snap) __state)
        {
            if (__state.vat == null || __state.snap == null || fVatSelTraits == null) return;
            if (fVatSelTraits.GetValue(__state.vat) is IList list && list.Count == 0 && __state.snap.Count > 0)
            {
                for (int i = 0; i < __state.snap.Count; i++) list.Add(__state.snap[i]);
                SyncVatClearTraits(__state.vat);
            }
        }
        private static void SyncVatClearTraits(Building vat)
        {
            if (vat == null || vat.Destroyed) return;
            (fVatSelTraits?.GetValue(vat) as IList)?.Clear();
        }

        private static bool PreDlgToggleCosmetic(object __instance, GeneDef __0, List<GeneDef> __1)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || __0 == null || fDlgEditVat == null) return true;
            var vat = fDlgEditVat.GetValue(__instance) as Building;
            if (vat == null) return true;
            var excl = new List<string>();
            if (__1 != null)
            {
                for (int i = 0; i < __1.Count; i++)
                    if (__1[i] != null) excl.Add(__1[i].defName);
            }
            SyncVatToggleCosmeticGene(vat, __0, excl);
            return false;
        }
        private static void SyncVatToggleCosmeticGene(Building vat, GeneDef gene, List<string> exclDefNames)
        {
            if (vat == null || vat.Destroyed || gene == null || fVatStoredPawn?.GetValue(vat) is not Pawn sp || sp.genes == null) return;
            if (sp.genes.HasActiveGene(gene))
            {
                var g = sp.genes.GetGene(gene);
                if (g != null) sp.genes.RemoveGene(g);
            }
            else
            {
                if (exclDefNames != null)
                {
                    for (int i = 0; i < exclDefNames.Count; i++)
                    {
                        var ed = DefDatabase<GeneDef>.GetNamedSilentFail(exclDefNames[i]);
                        var eg = ed != null ? sp.genes.GetGene(ed) : null;
                        if (eg != null) sp.genes.RemoveGene(eg);
                    }
                }
                sp.genes.AddGene(gene, xenogene: false);
            }
            PortraitsCache.SetDirty(sp);
            sp.Drawer?.renderer?.SetAllGraphicsDirty();
        }

        private static bool PreDlgSkipUiPreviewMutate() => !Wave3aUtil.InMpUi();

        private struct VatHediffSnap
        {
            public Building vat;
            public Hediff hediff;
            public int level;
            public float severity;
            public int ticksToDisappear;
            public bool isPermanent;
            public float immunity;
        }
        private static void PreDlgHediffDetails(object __instance, out VatHediffSnap __state)
        {
            __state = default;
            if (!Wave3aUtil.InMpUi() || __instance == null || fDlgEditVat == null || fDlgEditSelHediff == null) return;
            var vat = fDlgEditVat.GetValue(__instance) as Building;
            var h = fDlgEditSelHediff.GetValue(__instance) as Hediff;
            if (vat == null || h == null) return;
            var sp = fVatStoredPawn?.GetValue(vat) as Pawn;
            var dis = h.TryGetComp<HediffComp_Disappears>();
            var perm = h.TryGetComp<HediffComp_GetsPermanent>();
            var immRec = sp?.health?.immunity?.GetImmunityRecord(h.def);
            __state = new VatHediffSnap
            {
                vat = vat,
                hediff = h,
                level = h is Hediff_Level hl ? hl.level : -1,
                severity = h.Severity,
                ticksToDisappear = dis != null ? dis.ticksToDisappear : -1,
                isPermanent = perm != null && perm.IsPermanent,
                immunity = immRec != null ? immRec.immunity : -1f
            };
        }
        private static void PostDlgHediffDetails(VatHediffSnap __state)
        {
            if (__state.vat == null || __state.hediff == null || !Wave3aUtil.InMpUi()) return;
            var h = __state.hediff;
            var sp = fVatStoredPawn?.GetValue(__state.vat) as Pawn;
            var dis = h.TryGetComp<HediffComp_Disappears>();
            var perm = h.TryGetComp<HediffComp_GetsPermanent>();
            var immRec = sp?.health?.immunity?.GetImmunityRecord(h.def);

            int curLevel = h is Hediff_Level hl ? hl.level : -1;
            float curSev = h.Severity;
            int curTicks = dis != null ? dis.ticksToDisappear : -1;
            bool curPerm = perm != null && perm.IsPermanent;
            float curImm = immRec != null ? immRec.immunity : -1f;

            bool changed = curLevel != __state.level
                || Mathf.Abs(curSev - __state.severity) > 0.0001f
                || curTicks != __state.ticksToDisappear
                || curPerm != __state.isPermanent
                || Mathf.Abs(curImm - __state.immunity) > 0.0001f;
            if (!changed) return;

            // Revert local mutation and dispatch synced edit
            if (h is Hediff_Level hlRev && __state.level >= 0) hlRev.SetLevelTo(__state.level);
            else h.Severity = __state.severity;
            if (dis != null && __state.ticksToDisappear >= 0) dis.ticksToDisappear = __state.ticksToDisappear;
            if (perm != null) perm.IsPermanent = __state.isPermanent;
            if (immRec != null && __state.immunity >= 0f) immRec.immunity = __state.immunity;

            SyncVatEditHediff(__state.vat, h.loadID, curSev, curLevel, curTicks, curPerm, curImm);
        }
        private static Hediff FindVatHediff(Building vat, int hediffLoadId)
        {
            if (fVatStoredPawn?.GetValue(vat) is not Pawn sp || sp.health?.hediffSet?.hediffs == null) return null;
            var list = sp.health.hediffSet.hediffs;
            for (int i = 0; i < list.Count; i++)
                if (list[i] != null && list[i].loadID == hediffLoadId) return list[i];
            return null;
        }
        private static void SyncVatEditHediff(Building vat, int hediffLoadId, float severity, int level, int ticksToDisappear, bool isPerm, float immunity)
        {
            if (vat == null || vat.Destroyed) return;
            var h = FindVatHediff(vat, hediffLoadId);
            if (h == null) return;
            if (h is Hediff_Level hl && level >= 0) hl.SetLevelTo(level);
            else h.Severity = severity;
            var dis = h.TryGetComp<HediffComp_Disappears>();
            if (dis != null && ticksToDisappear >= 0) dis.ticksToDisappear = ticksToDisappear;
            var perm = h.TryGetComp<HediffComp_GetsPermanent>();
            if (perm != null) perm.IsPermanent = isPerm;
            if (immunity >= 0f && fVatStoredPawn?.GetValue(vat) is Pawn sp)
            {
                var immRec = sp.health?.immunity?.GetImmunityRecord(h.def);
                if (immRec != null) immRec.immunity = immunity;
            }
        }

        private static bool PreDlgHediffPartNull(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || fDlgEditVat == null || fDlgEditSelHediff == null) return true;
            var vat = fDlgEditVat.GetValue(__instance) as Building;
            var h = fDlgEditSelHediff.GetValue(__instance) as Hediff;
            if (vat == null || h == null) return true;
            SyncVatHediffPart(vat, h.loadID, -1);
            return false;
        }
        private static bool PreDlgHediffPartSet(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || fDlgHediffPartDispThis == null || fDlgHediffPartDispPart == null) return true;
            var dlg = fDlgHediffPartDispThis.GetValue(__instance);
            var part = fDlgHediffPartDispPart.GetValue(__instance) as BodyPartRecord;
            var vat = dlg != null ? fDlgEditVat?.GetValue(dlg) as Building : null;
            var h = dlg != null ? fDlgEditSelHediff?.GetValue(dlg) as Hediff : null;
            if (vat == null || h == null || part == null) return true;
            SyncVatHediffPart(vat, h.loadID, part.Index);
            return false;
        }
        private static void SyncVatHediffPart(Building vat, int hediffLoadId, int partIndex)
        {
            if (vat == null || vat.Destroyed) return;
            var h = FindVatHediff(vat, hediffLoadId);
            if (h == null) return;
            if (partIndex < 0) { h.Part = null; return; }
            if (fVatStoredPawn?.GetValue(vat) is Pawn sp && sp.RaceProps?.body != null)
                h.Part = sp.RaceProps.body.GetPartAtIndex(partIndex);
        }

        private static bool PreDlgHediffRemove(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || fDlgEditVat == null || fDlgEditSelHediff == null) return true;
            var vat = fDlgEditVat.GetValue(__instance) as Building;
            var h = fDlgEditSelHediff.GetValue(__instance) as Hediff;
            if (vat == null || h == null) return true;
            SyncVatRemoveHediff(vat, h.loadID);
            return false;
        }
        private static void SyncVatRemoveHediff(Building vat, int hediffLoadId)
        {
            if (vat == null || vat.Destroyed || fVatStoredPawn?.GetValue(vat) is not Pawn sp) return;
            var h = FindVatHediff(vat, hediffLoadId);
            if (h != null) sp.health?.RemoveHediff(h);
        }

        // --- Reinforcement handlers ---
        private static bool PreReinfActivate(object __instance, PawnsArrivalModeDef __0)
            => ForwardReinfDialog(__instance, __0, false, IntVec3.Invalid, null);

        private static bool PreReinfDoRaid(object __instance, IntVec3 __0, Map __1)
            => ForwardReinfDialog(__instance, null, true, __0, __1);

        private static bool ForwardReinfDialog(object dlg, PawnsArrivalModeDef mode, bool isRaidTarget, IntVec3 raidTarget, Map raidMap)
        {
            if (!Wave3aUtil.InMpUi() || dlg == null) return true;
            var dt = dlg.GetType();
            int idx = ReinfDialogTypes.IndexOf(dt);
            if (idx < 0) return true;

            var facDef = AccessTools.Field(dt, "factionDef")?.GetValue(dlg) as FactionDef;
            var map = raidMap ?? (AccessTools.Field(dt, "map")?.GetValue(dlg) as Map);
            var incDef = AccessTools.Field(dt, "incidentDef")?.GetValue(dlg) as IncidentDef;
            int raidPoint = (int)(AccessTools.Field(dt, "raidPoint")?.GetValue(dlg) ?? 0);
            var targetPos = isRaidTarget ? raidTarget : (IntVec3)(AccessTools.Field(dt, "targetPos")?.GetValue(dlg) ?? IntVec3.Invalid);
            var radioItem = AccessTools.Field(dt, "radioItem")?.GetValue(dlg) as Thing;
            var pk = AccessTools.Field(dt, "pawnKindDef")?.GetValue(dlg) as PawnKindDef;
            var pks = AccessTools.Field(dt, "pawnKindDefs")?.GetValue(dlg) as List<PawnKindDef>;
            int delay = (int)(AccessTools.Field(dt, "delay")?.GetValue(dlg) ?? 0);
            bool isLord = (bool)(AccessTools.Field(dt, "isAssignLord")?.GetValue(dlg) ?? false);
            var strat = AccessTools.Field(dt, "raidStrategyDef")?.GetValue(dlg) as RaidStrategyDef;

            int flags = (isLord ? 1 : 0) | (isRaidTarget ? 2 : 0) | (radioItem != null ? 4 : 0);
            SyncReinforcementActivate(idx, map, facDef, incDef, raidPoint, targetPos, radioItem, pk, pks, delay, strat, mode, flags);
            return false;
        }

        private static void SyncReinforcementActivate(
            int typeIdx, Map map, FactionDef facDef, IncidentDef incDef, int raidPoint, IntVec3 targetPos,
            Thing radioItem, PawnKindDef pk, List<PawnKindDef> pks, int delay,
            RaidStrategyDef strat, PawnsArrivalModeDef mode, int flags)
        {
            if (typeIdx < 0 || typeIdx >= ReinfDialogTypes.Count) return;
            bool isLord = (flags & 1) != 0;
            bool isRaidTarget = (flags & 2) != 0;
            bool hadRadio = (flags & 4) != 0;
            if (hadRadio && (radioItem == null || radioItem.Destroyed)) return;

            var dt = ReinfDialogTypes[typeIdx];
            var useMap = map ?? Track2SMF.DeterministicPlayerHomeMap();
            if (useMap == null) return;
            var dlg = Activator.CreateInstance(dt, new object[] { facDef, useMap, incDef, raidPoint, targetPos, radioItem, pk, pks, delay, isLord, strat });
            if (dlg == null) return;
            if (isRaidTarget)
                AccessTools.DeclaredMethod(dt, "DoRaidOnTarget")?.Invoke(dlg, new object[] { targetPos, useMap });
            else
                AccessTools.DeclaredMethod(dt, "ActivateEvent")?.Invoke(dlg, new object[] { mode });
        }

        // --- PandoraAirstrike ---
        private static bool PrePandoraFire(object __instance, LocalTargetInfo __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var comp = fPandoraThis?.GetValue(__instance) as ThingComp;
            var usedBy = fPandoraUsedBy?.GetValue(__instance) as Pawn;
            if (comp?.parent == null) return true;
            SyncPandoraFireSupport(comp.parent, usedBy, __0);
            return false;
        }
        private static void SyncPandoraFireSupport(Thing item, Pawn usedBy, LocalTargetInfo target)
        {
            if (item == null || item.Destroyed || mPandoraLambda == null) return;
            var comp = Wave3aUtil.FindCompOfType(item, tPandoraComp);
            if (comp == null) return;
            var closure = Activator.CreateInstance(mPandoraLambda.DeclaringType);
            fPandoraThis?.SetValue(closure, comp);
            fPandoraUsedBy?.SetValue(closure, usedBy);
            mPandoraLambda.Invoke(closure, new object[] { target });
        }

        // --- CompResourceDrill (verbatim CompResourceDrill.cs:124-182 formula) ---
        private static bool PreDrillOpt0(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var comp = fDrillDisp0This?.GetValue(__instance) as ThingComp;
            var item = fDrillDisp0Item?.GetValue(__instance) as ThingDef;
            if (comp?.parent == null || item == null) return true;
            SyncDrillSelect(comp.parent, item, -1);
            return false;
        }
        private static bool PreDrillOpt1(object __instance) => HandleDrillResOpt(__instance, fDrillDisp1This, fDrillDisp1Res);
        private static bool PreDrillOpt2(object __instance) => HandleDrillResOpt(__instance, fDrillDisp2This, fDrillDisp2Res);
        private static bool HandleDrillResOpt(object closure, FieldInfo fThis, FieldInfo fRes)
        {
            if (!Wave3aUtil.InMpUi() || closure == null) return true;
            var comp = fThis?.GetValue(closure) as ThingComp;
            var res = fRes?.GetValue(closure);
            if (comp?.parent == null || res == null || pDrillProps == null || fDrillPropsResources == null) return true;
            var props = pDrillProps.GetValue(comp, null);
            var list = fDrillPropsResources.GetValue(props) as IList;
            int idx = list != null ? list.IndexOf(res) : -1;
            var def = fDrillResDef?.GetValue(res) as ThingDef;
            if (idx < 0 && def == null) return true;
            SyncDrillSelect(comp.parent, def, idx);
            return false;
        }
        private static void SyncDrillSelect(Thing parent, ThingDef resDef, int resIdx)
        {
            if (parent == null || parent.Destroyed || tDrillComp == null || pDrillProps == null) return;
            var comp = Wave3aUtil.FindCompOfType(parent, tDrillComp);
            if (comp == null) return;
            var props = pDrillProps.GetValue(comp, null);
            if (props == null) return;

            int baseWork = fDrillPropsBaseWork != null ? (int)fDrillPropsBaseWork.GetValue(props) : 60;
            bool propsIsFixed = fDrillPropsIsFixed != null && (bool)fDrillPropsIsFixed.GetValue(props);
            var list = fDrillPropsResources?.GetValue(props) as IList;
            var settingsObj = fDrillModSettings?.GetValue(null);
            float workMul = (settingsObj != null && fDrillWorkMul != null) ? (float)fDrillWorkMul.GetValue(settingsObj) : 1f;

            if (resIdx >= 0 && list != null && resIdx < list.Count)
            {
                var r = list[resIdx];
                var rDef = fDrillResDef?.GetValue(r) as ThingDef;
                if (rDef == null) return;
                bool rFixed = fDrillResFixed != null && (bool)fDrillResFixed.GetValue(r);
                int rWork = fDrillResWork != null ? (int)fDrillResWork.GetValue(r) : 0;

                fDrillSelInd?.SetValue(comp, resIdx);
                fDrillSelRes?.SetValue(comp, rDef);
                int selWork;
                if (rFixed)
                {
                    selWork = rWork;
                }
                else
                {
                    int num = rWork > 0 ? rWork : baseWork;
                    selWork = Mathf.RoundToInt((float)(num * rDef.deepCountPerCell * rDef.deepLumpSizeRange.max) / rDef.deepCommonality * (float)rDef.stackLimit / 1000f);
                    selWork = Mathf.RoundToInt((float)selWork * workMul);
                }
                fDrillSelWork?.SetValue(comp, selWork);
                fDrillWorkDone?.SetValue(comp, 0);
            }
            else if (resDef != null)
            {
                fDrillSelRes?.SetValue(comp, resDef);
                int selWork;
                if (propsIsFixed)
                {
                    selWork = baseWork;
                }
                else
                {
                    selWork = Mathf.RoundToInt((float)(baseWork * resDef.deepCountPerCell * resDef.deepLumpSizeRange.max) / resDef.deepCommonality * (float)resDef.stackLimit / 1000f);
                }
                selWork = Mathf.RoundToInt((float)selWork * workMul);
                fDrillSelWork?.SetValue(comp, selWork);
                fDrillWorkDone?.SetValue(comp, 0);
            }
        }

        // --- CompMechWeatherController ---
        private static bool PreMechWeatherPick(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var dt = __instance.GetType();
            if (!WeatherDispThis.TryGetValue(dt, out var fThis) || !WeatherDispOpt.TryGetValue(dt, out var fOpt)) return true;
            var comp = fThis?.GetValue(__instance) as ThingComp;
            var opt = fOpt?.GetValue(__instance);
            if (comp?.parent == null || opt == null) return true;
            var wt = comp.GetType();
            int wTypeIdx = WeatherCompTypes.IndexOf(wt);
            if (wTypeIdx < 0 || !WeatherPropsProp.TryGetValue(wt, out var pProps) || !WeatherPropsInfos.TryGetValue(wt, out var fInfos)) return true;
            var props = pProps.GetValue(comp, null);
            var opts = props != null ? fInfos.GetValue(props) as IList : null;
            int optIdx = opts != null ? opts.IndexOf(opt) : -1;
            if (optIdx < 0) return true;
            SyncMechWeatherSelect(comp.parent, wTypeIdx, optIdx);
            return false;
        }
        private static void SyncMechWeatherSelect(Thing parent, int wTypeIdx, int optIdx)
        {
            if (parent == null || parent.Destroyed || wTypeIdx < 0 || wTypeIdx >= WeatherCompTypes.Count) return;
            var wt = WeatherCompTypes[wTypeIdx];
            var comp = Wave3aUtil.FindCompOfType(parent, wt);
            if (comp == null || !WeatherPropsProp.TryGetValue(wt, out var pProps) || !WeatherPropsInfos.TryGetValue(wt, out var fInfos) || !WeatherInfoSetter.TryGetValue(wt, out var mSet))
                return;
            var props = pProps.GetValue(comp, null);
            var opts = props != null ? fInfos.GetValue(props) as IList : null;
            if (opts != null && optIdx >= 0 && optIdx < opts.Count)
                mSet.Invoke(comp, new[] { opts[optIdx] });
        }

        private static bool PreMechWeatherToggle(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            int idx = WeatherCompTypes.IndexOf(__instance.GetType());
            if (idx < 0) return true;
            SyncMechWeatherToggle(__instance.parent, idx);
            return false;
        }
        private static void SyncMechWeatherToggle(Thing parent, int wTypeIdx)
        {
            if (parent == null || parent.Destroyed || wTypeIdx < 0 || wTypeIdx >= WeatherCompTypes.Count) return;
            var wt = WeatherCompTypes[wTypeIdx];
            var comp = Wave3aUtil.FindCompOfType(parent, wt);
            if (comp != null && WeatherToggleLambda.TryGetValue(wt, out var mTog))
                mTog.Invoke(comp, null);
        }

        // --- CorpseCleaner, DeployUtility, RobotFucker, Turrets, FunnelBit ---
        private static bool PreCorpseCleaner(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncCorpseCleaner(__instance.parent);
            return false;
        }
        private static void SyncCorpseCleaner(Thing parent)
        {
            if (parent == null || parent.Destroyed) return;
            var comp = Wave3aUtil.FindCompOfType(parent, tCorpseCleaner);
            if (comp != null) mCorpseCleanerLambda?.Invoke(comp, null);
        }

        private static bool PreDeployCell(ThingComp __instance, LocalTargetInfo __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncDeployCell(__instance.parent, __0.Cell);
            return false;
        }
        private static void SyncDeployCell(Thing item, IntVec3 cell)
        {
            if (item == null || item.Destroyed) return;
            var comp = Wave3aUtil.FindCompOfType(item, tDeployUtil);
            if (comp != null) mDeployCellLambda?.Invoke(comp, new object[] { new LocalTargetInfo(cell) });
        }

        private static bool PreDeployEquip(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncDeployEquip(__instance.parent);
            return false;
        }
        private static void SyncDeployEquip(Thing item)
        {
            if (item == null || item.Destroyed) return;
            var comp = Wave3aUtil.FindCompOfType(item, tDeployUtil);
            if (comp != null) mDeployEquipLambda?.Invoke(comp, null);
        }

        private static bool PreRobotFucker(ThingComp __instance, LocalTargetInfo __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null || __0.Pawn == null) return true;
            SyncRobotFucker(__instance.parent, __0.Pawn);
            return false;
        }
        private static void SyncRobotFucker(Thing parent, Pawn target)
        {
            if (parent == null || parent.Destroyed || target == null || target.Destroyed) return;
            var comp = Wave3aUtil.FindCompOfType(parent, tRobotFucker);
            if (comp != null) mRobotFuckerLambda?.Invoke(comp, new object[] { new LocalTargetInfo(target) });
        }

        private static bool PreTurretExtract(Building __instance) => HandleTurretCy(__instance, 0);
        private static bool PreTurretHoldFire(Building __instance) => HandleTurretCy(__instance, 1);
        private static bool PreTurretAirToggle(Building __instance) => HandleTurretCy(__instance, 2);
        private static bool HandleTurretCy(Building b, int kind)
        {
            if (!Wave3aUtil.InMpUi() || b == null) return true;
            SyncTurretCy(b, kind);
            return false;
        }
        private static void SyncTurretCy(Building b, int kind)
        {
            if (b == null || b.Destroyed) return;
            if (kind == 0) mTurretExtract?.Invoke(b, null);
            else if (kind == 1) mTurretHoldFire?.Invoke(b, null);
            else if (kind == 2) mTurretAirToggle?.Invoke(b, null);
        }

        private static bool PreFunnelToggle(object __instance, object __0)
            => HandleFunnel(__instance, __0, false, false);
        private static bool PreFunnelSet(object __instance, object __0, bool __1)
            => HandleFunnel(__instance, __0, true, __1);
        private static bool HandleFunnel(object gizmo, object targetEnum, bool hasExplicit, bool val)
        {
            if (!Wave3aUtil.InMpUi() || gizmo == null || targetEnum == null) return true;
            var turretParent = (fFunnelTurretComp?.GetValue(gizmo) as ThingComp)?.parent;
            var ownerPawn = fFunnelOwnerPawn?.GetValue(gizmo) as Pawn;
            if (turretParent == null && ownerPawn == null) return true;
            SyncFunnelBit(turretParent, ownerPawn?.thingIDNumber ?? -1, Convert.ToInt32(targetEnum), hasExplicit, val);
            return false;
        }
        private static void SyncFunnelBit(Thing turretParent, int pawnId, int targetEnumInt, bool hasExplicit, bool val)
        {
            if (tFunnelTargetEnum == null) return;
            var tc = (turretParent != null && !turretParent.Destroyed && tCompFunnel != null)
                ? Wave3aUtil.FindCompOfType(turretParent, tCompFunnel) : null;
            var pawn = pawnId >= 0 ? Wave3aUtil.FindPawnByThingId(pawnId) : null;
            var targetName = Enum.GetName(tFunnelTargetEnum, targetEnumInt);
            if (string.IsNullOrEmpty(targetName)) return;

            PropertyInfo prop = targetName switch
            {
                "TurretFocusFire" => pFunnelFocusFire,
                "TurretAutoFireAtFocus" => pFunnelAutoFireAtFocus,
                "TurretAutoFire" => pFunnelAutoFire,
                "TurretOnlyAutoFireWhileDraft" => pFunnelOnlyDraft,
                "TurretDroneWorkEnabled" => pFunnelDroneWork,
                _ => null
            };
            if (prop != null)
            {
                if (tc == null) return;
                bool next = hasExplicit ? val : !(bool)prop.GetValue(tc, null);
                prop.SetValue(tc, next, null);
                return;
            }
            if (targetName == "PawnFireAtWill" || (targetName == "Auto" && tc == null))
            {
                if (pawn?.drafter != null)
                    pawn.drafter.FireAtWill = hasExplicit ? val : !pawn.drafter.FireAtWill;
                return;
            }
            if (tc != null && pFunnelFireAtWill != null)
            {
                bool next = hasExplicit ? val : !(bool)pFunnelFireAtWill.GetValue(tc, null);
                pFunnelFireAtWill.SetValue(tc, next, null);
            }
        }
    }

    // -------------------------------------------------------------------------
    // 10. mortis.apexmechanoids — RepairStation, GazerEmplacement, Overseer, Containers, Gizmos, DrawHighlight
    // -------------------------------------------------------------------------
    [MpCompatFor("mortis.apexmechanoids")]
    internal class FieldV2Wave3bApexMechanoids
    {
        private static Type tRepairStation, tGazer, tDynamo, tToxicPurifier, tJavelin, tGazerLaser, tRavagerArt, tIngestor;
        private static Type tContainer, tContainerCtrl;
        private static MethodInfo mRepEjectOrClear, mRepSelectPawn, mRepAutoToggle, mRepIntervalCycle;
        private static FieldInfo fRepDispThis, fRepDispPawn;
        private static MethodInfo mGazerTryOrder, mGazerClear;
        private static FieldInfo fOv12Mech, fOv12Loc1, fOv13Mech, fOv13Loc1, fOv11Loc0, fOv10Mech;
        private static MethodInfo mOv12Run, mOv13Run;
        private static FieldInfo fCont351Mech, fCont351Loc1, fCont350This;
        private static FieldInfo fCont282Mech, fCont282Loc1, fCont281Loc0, fCont284Mech, fCont284Loc3, fCont283Loc0, fCont280This;
        private static MethodInfo mContDevDeploy, mContCtrlSendIn;
        private static MethodInfo mDynamoSwitch, mPurifierSafeToggle, mGazerLaserToggle, mRavagerToggle, mIngestorStrip, mIngestorMarked;
        private static FieldInfo fPurifierDispThis, fPurifierDispMode, fPurifierMode;
        private static MethodInfo mPurifierInvCache, mPurifierUpdPower;
        private static FieldInfo fJavelinDispThis, fJavelinDispPicked, fJavelinLoadedKey;
        private static MethodInfo mGazerCanAttack;
        private static MethodInfo mIsUplinkActiveForOut, mForceSetTargetThingOut, mAddQuedOpenStasis, mStartHackStasis;
        private static PropertyInfo pCasketCompAbilities;

        public FieldV2Wave3bApexMechanoids(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bApexMechanoids);

            MP.RegisterSyncMethod(me, nameof(SyncRepairAction));
            MP.RegisterSyncMethod(me, nameof(SyncRepairDevInterval)).SetDebugOnly();
            MP.RegisterSyncMethod(me, nameof(SyncGazerOrder));
            MP.RegisterSyncMethod(me, nameof(SyncGazerClear));
            MP.RegisterSyncMethod(me, nameof(SyncReconnectOverseerCasket));
            MP.RegisterSyncMethod(me, nameof(SyncReconnectOverseerDev)).SetDebugOnly();
            MP.RegisterSyncMethod(me, nameof(SyncContainerDevDeploy)).SetDebugOnly();
            MP.RegisterSyncMethod(me, nameof(SyncContainerSendIn));
            MP.RegisterSyncMethod(me, nameof(SyncContainerCasketHack));
            MP.RegisterSyncMethod(me, nameof(SyncApexCompToggle));
            MP.RegisterSyncMethod(me, nameof(SyncPurifierMode));
            MP.RegisterSyncMethod(me, nameof(SyncJavelinKey));

            // 10a. Building_RepairStation
            tRepairStation = AccessTools.TypeByName("ApexMechanoids.Building_RepairStation");
            if (tRepairStation != null)
            {
                mRepEjectOrClear = MpMethodUtil.GetLambda(tRepairStation, "GetGizmos", lambdaOrdinal: 2);
                mRepSelectPawn = MpMethodUtil.GetLambda(tRepairStation, "GetGizmos", lambdaOrdinal: 5);
                mRepAutoToggle = MpMethodUtil.GetLambda(tRepairStation, "GetGizmos", lambdaOrdinal: 7);
                mRepIntervalCycle = MpMethodUtil.GetLambda(tRepairStation, "GetGizmos", lambdaOrdinal: 8);
                if (mRepSelectPawn != null)
                {
                    fRepDispThis = AccessTools.Field(mRepSelectPawn.DeclaringType, "<>4__this");
                    fRepDispPawn = AccessTools.Field(mRepSelectPawn.DeclaringType, "p");
                }
                Track2SMF.Patch(mRepEjectOrClear, me, prefix: nameof(PreRepEject), label: "Wave3B Apex Repair Eject");
                Track2SMF.Patch(mRepSelectPawn, me, prefix: nameof(PreRepSelect), label: "Wave3B Apex Repair SelectPawn");
                Track2SMF.Patch(mRepAutoToggle, me, prefix: nameof(PreRepAuto), label: "Wave3B Apex Repair AutoToggle");
                Track2SMF.Patch(mRepIntervalCycle, me, prefix: nameof(PreRepInterval), label: "Wave3B Apex Repair Interval");
            }

            // 10b. Building_GazerEmplacement (DrawBeamHighlightField & SunBeam PushPopRand already installed by FieldV2GoreClockFixes.cs:708-722)
            tGazer = AccessTools.TypeByName("ApexMechanoids.Building_GazerEmplacement");
            if (tGazer != null)
            {
                mGazerCanAttack = AccessTools.DeclaredMethod(tGazer, "CanAttackTargetForVerb", new[] { typeof(LocalTargetInfo), typeof(string).MakeByRefType() });
                mGazerTryOrder = AccessTools.DeclaredMethod(tGazer, "TryOrderShot", new[] { typeof(LocalTargetInfo), typeof(string).MakeByRefType() });
                mGazerClear = MpMethodUtil.GetLambda(tGazer, "GetGizmos", lambdaOrdinal: 0);
                Track2SMF.Patch(mGazerTryOrder, me, prefix: nameof(PreGazerOrder), label: "Wave3B Apex Gazer TryOrderShot");
                Track2SMF.Patch(mGazerClear, me, prefix: nameof(PreGazerClear), label: "Wave3B Apex Gazer ClearForcedTarget");
            }

            // Cache explicit overload handles for Casket Hack (C5)
            var tUtils = AccessTools.TypeByName("ApexMechanoids.Utils");
            var tCasket = AccessTools.TypeByName("ApexMechanoids.Building_MechCommandCasket");
            if (tUtils != null && tCasket != null)
            {
                mIsUplinkActiveForOut = AccessTools.DeclaredMethod(tUtils, "IsUplinkActiveFor", new[] { typeof(Pawn), tCasket.MakeByRefType() });
                pCasketCompAbilities = AccessTools.Property(tCasket, "CompAbilities");
                var tCompAb = pCasketCompAbilities?.PropertyType;
                if (tCompAb != null)
                {
                    mForceSetTargetThingOut = AccessTools.DeclaredMethod(tCompAb, "ForceSetTargetThing", new[] { typeof(Thing), typeof(LocalTargetInfo).MakeByRefType() });
                    mAddQuedOpenStasis = AccessTools.DeclaredMethod(tCompAb, "AddQuedActionOpenStasisContainer", new[] { typeof(LocalTargetInfo) });
                    mStartHackStasis = AccessTools.DeclaredMethod(tCompAb, "StartToHackStasisContainer", new[] { typeof(LocalTargetInfo) });
                }
            }

            // 10c. OverwriteSelectOverseer
            var tOver = AccessTools.TypeByName("ApexMechanoids.OverwriteSelectOverseer");
            if (tOver != null)
            {
                mOv12Run = MpMethodUtil.GetLambda(tOver, "GetGizmos", lambdaOrdinal: 3);
                if (mOv12Run != null)
                {
                    fOv12Mech = AccessTools.Field(mOv12Run.DeclaringType, "mechanitor");
                    fOv12Loc1 = AccessTools.Field(mOv12Run.DeclaringType, "CS$<>8__locals2");
                    if (fOv12Loc1 != null)
                    {
                        fOv11Loc0 = AccessTools.Field(fOv12Loc1.FieldType, "CS$<>8__locals1");
                        if (fOv11Loc0 != null) fOv10Mech = AccessTools.Field(fOv11Loc0.FieldType, "mech");
                    }
                    Track2SMF.Patch(mOv12Run, me, prefix: nameof(PreOvCasket), label: "Wave3B Apex Overseer Casket");
                }
                mOv13Run = MpMethodUtil.GetLambda(tOver, "GetGizmos", lambdaOrdinal: 5);
                if (mOv13Run != null)
                {
                    fOv13Mech = AccessTools.Field(mOv13Run.DeclaringType, "mechanitor");
                    fOv13Loc1 = AccessTools.Field(mOv13Run.DeclaringType, "CS$<>8__locals3");
                    Track2SMF.Patch(mOv13Run, me, prefix: nameof(PreOvDirect), label: "Wave3B Apex Overseer Direct");
                }
            }

            // 10d. Comp_MechanoidContainer & Comp_MechanoidContainerControlled
            tContainer = AccessTools.TypeByName("ApexMechanoids.Comp_MechanoidContainer");
            if (tContainer != null)
            {
                mContDevDeploy = MpMethodUtil.GetLambda(tContainer, "CompGetGizmosExtra", lambdaOrdinal: 0);
                Track2SMF.Patch(mContDevDeploy, me, prefix: nameof(PreContDevDeploy), label: "Wave3B Apex Container DevDeploy");

                var mHack = MpMethodUtil.GetLambda(tContainer, "CompGetGizmosExtra", lambdaOrdinal: 3);
                if (mHack != null)
                {
                    fCont351Mech = AccessTools.Field(mHack.DeclaringType, "mechanitor");
                    fCont351Loc1 = AccessTools.Field(mHack.DeclaringType, "CS$<>8__locals1");
                    if (fCont351Loc1 != null) fCont350This = AccessTools.Field(fCont351Loc1.FieldType, "<>4__this");
                    Track2SMF.Patch(mHack, me, prefix: nameof(PreContHackBase), label: "Wave3B Apex Container Hack");
                }
            }

            tContainerCtrl = AccessTools.TypeByName("ApexMechanoids.Comp_MechanoidContainerControlled");
            if (tContainerCtrl != null)
            {
                mContCtrlSendIn = MpMethodUtil.GetLambda(tContainerCtrl, "CompGetGizmosExtra", lambdaOrdinal: 2);
                Track2SMF.Patch(mContCtrlSendIn, me, prefix: nameof(PreContSendIn), label: "Wave3B Apex ContainerCtrl SendIn");

                var mH5 = MpMethodUtil.GetLambda(tContainerCtrl, "CompGetGizmosExtra", lambdaOrdinal: 5);
                if (mH5 != null)
                {
                    fCont282Mech = AccessTools.Field(mH5.DeclaringType, "mechanitor");
                    fCont282Loc1 = AccessTools.Field(mH5.DeclaringType, "CS$<>8__locals2");
                    if (fCont282Loc1 != null)
                    {
                        fCont281Loc0 = AccessTools.Field(fCont282Loc1.FieldType, "CS$<>8__locals1");
                        if (fCont281Loc0 != null) fCont280This = AccessTools.Field(fCont281Loc0.FieldType, "<>4__this");
                    }
                    Track2SMF.Patch(mH5, me, prefix: nameof(PreContHackCtrl5), label: "Wave3B Apex ContainerCtrl Hack5");
                }
                var mH7 = MpMethodUtil.GetLambda(tContainerCtrl, "CompGetGizmosExtra", lambdaOrdinal: 7);
                if (mH7 != null)
                {
                    fCont284Mech = AccessTools.Field(mH7.DeclaringType, "mechanitor");
                    fCont284Loc3 = AccessTools.Field(mH7.DeclaringType, "CS$<>8__locals4");
                    if (fCont284Loc3 != null) fCont283Loc0 = AccessTools.Field(fCont284Loc3.FieldType, "CS$<>8__locals3");
                    Track2SMF.Patch(mH7, me, prefix: nameof(PreContHackCtrl7), label: "Wave3B Apex ContainerCtrl Hack7");
                }
            }

            // 10e. Six gizmo comps
            tDynamo = AccessTools.TypeByName("ApexMechanoids.CompPowerPlantDynamo");
            if (tDynamo != null)
            {
                mDynamoSwitch = MpMethodUtil.GetLambda(tDynamo, "CompGetGizmosExtra", lambdaOrdinal: 0);
                Track2SMF.Patch(mDynamoSwitch, me, prefix: nameof(PreDynamoSwitch), label: "Wave3B Apex Dynamo");
            }

            tToxicPurifier = AccessTools.TypeByName("ApexMechanoids.CompToxicPurifier");
            if (tToxicPurifier != null)
            {
                fPurifierMode = AccessTools.Field(tToxicPurifier, "mode");
                mPurifierInvCache = AccessTools.DeclaredMethod(tToxicPurifier, "InvalidateCellToUnpolluteCache");
                mPurifierUpdPower = AccessTools.DeclaredMethod(tToxicPurifier, "UpdatePowerDemand");
                var mModePick = MpMethodUtil.GetLambda(tToxicPurifier, "CompGetGizmosExtra", lambdaOrdinal: 1);
                if (mModePick != null)
                {
                    fPurifierDispThis = AccessTools.Field(mModePick.DeclaringType, "<>4__this");
                    fPurifierDispMode = AccessTools.Field(mModePick.DeclaringType, "localMode");
                    Track2SMF.Patch(mModePick, me, prefix: nameof(PrePurifierMode), label: "Wave3B Apex Purifier Mode");
                }
                mPurifierSafeToggle = MpMethodUtil.GetLambda(tToxicPurifier, "CompGetGizmosExtra", lambdaOrdinal: 3);
                Track2SMF.Patch(mPurifierSafeToggle, me, prefix: nameof(PrePurifierSafe), label: "Wave3B Apex Purifier SafeMode");
            }

            tJavelin = AccessTools.TypeByName("ApexMechanoids.CompJavelinRocketRack");
            if (tJavelin != null)
            {
                fJavelinLoadedKey = AccessTools.Field(tJavelin, "loadedKey");
                var mPick = MpMethodUtil.GetLambda(tJavelin, "OpenRocketMenu", lambdaOrdinal: 0);
                if (mPick != null)
                {
                    fJavelinDispThis = AccessTools.Field(mPick.DeclaringType, "<>4__this");
                    fJavelinDispPicked = AccessTools.Field(mPick.DeclaringType, "picked");
                    Track2SMF.Patch(mPick, me, prefix: nameof(PreJavelinPick), label: "Wave3B Apex JavelinRocketRack");
                }
            }

            tGazerLaser = AccessTools.TypeByName("ApexMechanoids.CompGazerLaserController");
            if (tGazerLaser != null)
            {
                mGazerLaserToggle = MpMethodUtil.GetLambda(tGazerLaser, "CompGetGizmosExtra", lambdaOrdinal: 1);
                Track2SMF.Patch(mGazerLaserToggle, me, prefix: nameof(PreGazerLaserToggle), label: "Wave3B Apex GazerLaser");
            }

            tRavagerArt = AccessTools.TypeByName("ApexMechanoids.CompRavagerArtilleryController");
            if (tRavagerArt != null)
            {
                mRavagerToggle = MpMethodUtil.GetLambda(tRavagerArt, "CompGetGizmosExtra", lambdaOrdinal: 1);
                Track2SMF.Patch(mRavagerToggle, me, prefix: nameof(PreRavagerToggle), label: "Wave3B Apex RavagerArtillery");
            }

            tIngestor = AccessTools.TypeByName("ApexMechanoids.CompIngestorAbsorbSettings");
            if (tIngestor != null)
            {
                mIngestorStrip = MpMethodUtil.GetLambda(tIngestor, "CompGetGizmosExtra", lambdaOrdinal: 1);
                mIngestorMarked = MpMethodUtil.GetLambda(tIngestor, "CompGetGizmosExtra", lambdaOrdinal: 3);
                Track2SMF.Patch(mIngestorStrip, me, prefix: nameof(PreIngestorStrip), label: "Wave3B Apex Ingestor Strip");
                Track2SMF.Patch(mIngestorMarked, me, prefix: nameof(PreIngestorMarked), label: "Wave3B Apex Ingestor Marked");
            }
        }

        private static bool PreRepEject(Building __instance) => HandleRepair(__instance, 0, null);
        private static bool PreRepAuto(Building __instance) => HandleRepair(__instance, 2, null);
        private static bool PreRepInterval(Building __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncRepairDevInterval(__instance);
            return false;
        }
        private static void SyncRepairDevInterval(Building b)
        {
            if (b != null && !b.Destroyed) mRepIntervalCycle?.Invoke(b, null);
        }
        private static bool PreRepSelect(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var b = fRepDispThis?.GetValue(__instance) as Building;
            var p = fRepDispPawn?.GetValue(__instance) as Pawn;
            if (b == null || p == null) return true;
            SyncRepairAction(b, 1, p.thingIDNumber);
            return false;
        }
        private static bool HandleRepair(Building b, int kind, Pawn p)
        {
            if (!Wave3aUtil.InMpUi() || b == null) return true;
            SyncRepairAction(b, kind, p?.thingIDNumber ?? -1);
            return false;
        }
        private static void SyncRepairAction(Building b, int kind, int pawnId)
        {
            if (b == null || b.Destroyed) return;
            switch (kind)
            {
                case 0: mRepEjectOrClear?.Invoke(b, null); break;
                case 1:
                    var p = pawnId >= 0 ? Wave3aUtil.FindPawnByThingId(pawnId) : null;
                    if (p != null && !p.Destroyed && b is Building_Enterable be) be.SelectPawn(p);
                    break;
                case 2: mRepAutoToggle?.Invoke(b, null); break;
            }
        }

        private static bool PreGazerOrder(Building __instance, LocalTargetInfo __0, ref string __1, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            if (mGazerCanAttack != null)
            {
                var checkArgs = new object[] { __0, null };
                if (!(bool)mGazerCanAttack.Invoke(__instance, checkArgs))
                {
                    __1 = checkArgs[1] as string;
                    __result = false;
                    return false;
                }
            }
            SyncGazerOrder(__instance, __0);
            __1 = null;
            __result = true;
            return false;
        }
        private static void SyncGazerOrder(Building b, LocalTargetInfo target)
        {
            if (b == null || b.Destroyed || mGazerTryOrder == null) return;
            var args = new object[] { target, null };
            mGazerTryOrder.Invoke(b, args);
        }

        private static bool PreGazerClear(Building __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SoundDefOf.Click.PlayOneShotOnCamera();
            SyncGazerClear(__instance);
            return false;
        }
        private static void SyncGazerClear(Building b)
        {
            if (b != null && !b.Destroyed) mGazerClear?.Invoke(b, null);
        }

        private static bool PreOvCasket(object __instance)
            => HandleOverseer(__instance, fOv12Mech, fOv12Loc1, true);
        private static bool PreOvDirect(object __instance)
            => HandleOverseer(__instance, fOv13Mech, fOv13Loc1, false);
        private static bool HandleOverseer(object closure, FieldInfo fM, FieldInfo fLoc, bool viaCasket)
        {
            if (!Wave3aUtil.InMpUi() || closure == null || fM == null || fLoc == null) return true;
            var mechanitor = fM.GetValue(closure) as Pawn;
            var loc1 = fLoc.GetValue(closure);
            var loc0 = loc1 != null ? fOv11Loc0?.GetValue(loc1) : null;
            var mech = loc0 != null ? fOv10Mech?.GetValue(loc0) as Pawn : null;
            if (mech == null || mechanitor == null) return true;
            if (viaCasket) SyncReconnectOverseerCasket(mech.thingIDNumber, mechanitor.thingIDNumber);
            else SyncReconnectOverseerDev(mech.thingIDNumber, mechanitor.thingIDNumber);
            return false;
        }
        private static void SyncReconnectOverseerCasket(int mechId, int mechanitorId)
            => RunReconnectOverseer(mechId, mechanitorId, true);
        private static void SyncReconnectOverseerDev(int mechId, int mechanitorId)
            => RunReconnectOverseer(mechId, mechanitorId, false);
        private static void RunReconnectOverseer(int mechId, int mechanitorId, bool viaCasket)
        {
            var mech = Wave3aUtil.FindPawnByThingId(mechId);
            var mechanitor = Wave3aUtil.FindPawnByThingId(mechanitorId);
            if (mech == null || mech.Destroyed || mechanitor == null || mechanitor.Destroyed) return;
            var mRun = viaCasket ? mOv12Run : mOv13Run;
            if (mRun == null || fOv11Loc0 == null || fOv10Mech == null) return;
            var loc0 = Activator.CreateInstance(fOv11Loc0.FieldType);
            fOv10Mech.SetValue(loc0, mech);
            var loc1Field = viaCasket ? fOv12Loc1 : fOv13Loc1;
            var loc1 = Activator.CreateInstance(loc1Field.FieldType);
            fOv11Loc0.SetValue(loc1, loc0);
            var closure = Activator.CreateInstance(mRun.DeclaringType);
            (viaCasket ? fOv12Mech : fOv13Mech).SetValue(closure, mechanitor);
            loc1Field.SetValue(closure, loc1);
            mRun.Invoke(closure, null);
        }

        private static bool PreContDevDeploy(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncContainerDevDeploy(__instance.parent);
            return false;
        }
        private static void SyncContainerDevDeploy(Thing parent)
        {
            if (parent == null || parent.Destroyed) return;
            var comp = Wave3aUtil.FindCompOfType(parent, tContainer);
            if (comp != null) mContDevDeploy?.Invoke(comp, null);
        }

        private static bool PreContSendIn(ThingComp __instance, LocalTargetInfo __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null || __0.Pawn == null) return true;
            SyncContainerSendIn(__instance.parent, __0.Pawn);
            return false;
        }
        private static void SyncContainerSendIn(Thing parent, Pawn mech)
        {
            if (parent == null || parent.Destroyed || mech == null || mech.Destroyed) return;
            var comp = Wave3aUtil.FindCompOfType(parent, tContainerCtrl);
            if (comp != null) mContCtrlSendIn?.Invoke(comp, new object[] { new LocalTargetInfo(mech) });
        }

        private static bool PreContHackBase(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var mechanitor = fCont351Mech?.GetValue(__instance) as Pawn;
            var loc1 = fCont351Loc1?.GetValue(__instance);
            var comp = loc1 != null ? fCont350This?.GetValue(loc1) as ThingComp : null;
            if (comp?.parent == null || mechanitor == null) return true;
            bool ctrl = Event.current != null && Event.current.control;
            SyncContainerCasketHack(comp.parent, mechanitor, ctrl);
            return false;
        }
        private static bool PreContHackCtrl5(object __instance)
            => HandleContCtrlHack(__instance, fCont282Mech, fCont282Loc1, fCont281Loc0);
        private static bool PreContHackCtrl7(object __instance)
            => HandleContCtrlHack(__instance, fCont284Mech, fCont284Loc3, fCont283Loc0);
        private static bool HandleContCtrlHack(object closure, FieldInfo fM, FieldInfo fL1, FieldInfo fL0)
        {
            if (!Wave3aUtil.InMpUi() || closure == null) return true;
            var mechanitor = fM?.GetValue(closure) as Pawn;
            var l1 = fL1?.GetValue(closure);
            var l0 = l1 != null ? fL0?.GetValue(l1) : null;
            var comp = l0 != null ? fCont280This?.GetValue(l0) as ThingComp : null;
            if (comp?.parent == null || mechanitor == null) return true;
            bool ctrl = Event.current != null && Event.current.control;
            SyncContainerCasketHack(comp.parent, mechanitor, ctrl);
            return false;
        }
        private static void SyncContainerCasketHack(Thing container, Pawn mechanitor, bool queueAction)
        {
            if (container == null || container.Destroyed || mechanitor == null || mechanitor.Destroyed) return;
            if (mIsUplinkActiveForOut == null || pCasketCompAbilities == null || mForceSetTargetThingOut == null) return;
            var args = new object[] { mechanitor, null };
            bool active = (bool)mIsUplinkActiveForOut.Invoke(null, args);
            if (!active || args[1] == null) return;
            var casket = args[1];
            var compAb = pCasketCompAbilities.GetValue(casket, null);
            if (compAb == null) return;
            var targetArgs = new object[] { container, LocalTargetInfo.Invalid };
            mForceSetTargetThingOut.Invoke(compAb, targetArgs);
            var target = (LocalTargetInfo)targetArgs[1];
            if (queueAction)
                mAddQuedOpenStasis?.Invoke(compAb, new object[] { target });
            else
                mStartHackStasis?.Invoke(compAb, new object[] { target });
        }

        private static bool PreDynamoSwitch(ThingComp __instance) => HandleApexToggle(__instance, 0);
        private static bool PrePurifierSafe(ThingComp __instance) => HandleApexToggle(__instance, 1);
        private static bool PreGazerLaserToggle(ThingComp __instance) => HandleApexToggle(__instance, 2);
        private static bool PreRavagerToggle(ThingComp __instance) => HandleApexToggle(__instance, 3);
        private static bool PreIngestorStrip(ThingComp __instance) => HandleApexToggle(__instance, 4);
        private static bool PreIngestorMarked(ThingComp __instance) => HandleApexToggle(__instance, 5);

        private static bool HandleApexToggle(ThingComp comp, int kind)
        {
            if (!Wave3aUtil.InMpUi() || comp?.parent == null) return true;
            SyncApexCompToggle(comp.parent, kind);
            return false;
        }
        private static void SyncApexCompToggle(Thing parent, int kind)
        {
            if (parent == null || parent.Destroyed) return;
            switch (kind)
            {
                case 0: { var c = Wave3aUtil.FindCompOfType(parent, tDynamo); if (c != null) mDynamoSwitch?.Invoke(c, null); break; }
                case 1: { var c = Wave3aUtil.FindCompOfType(parent, tToxicPurifier); if (c != null) mPurifierSafeToggle?.Invoke(c, null); break; }
                case 2: { var c = Wave3aUtil.FindCompOfType(parent, tGazerLaser); if (c != null) mGazerLaserToggle?.Invoke(c, null); break; }
                case 3: { var c = Wave3aUtil.FindCompOfType(parent, tRavagerArt); if (c != null) mRavagerToggle?.Invoke(c, null); break; }
                case 4: { var c = Wave3aUtil.FindCompOfType(parent, tIngestor); if (c != null) mIngestorStrip?.Invoke(c, null); break; }
                case 5: { var c = Wave3aUtil.FindCompOfType(parent, tIngestor); if (c != null) mIngestorMarked?.Invoke(c, null); break; }
            }
        }

        private static bool PrePurifierMode(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var comp = fPurifierDispThis?.GetValue(__instance) as ThingComp;
            var mode = fPurifierDispMode?.GetValue(__instance);
            if (comp?.parent == null || mode == null) return true;
            SyncPurifierMode(comp.parent, Convert.ToInt32(mode));
            return false;
        }
        private static void SyncPurifierMode(Thing parent, int modeInt)
        {
            if (parent == null || parent.Destroyed || fPurifierMode == null) return;
            var comp = Wave3aUtil.FindCompOfType(parent, tToxicPurifier);
            if (comp == null) return;
            fPurifierMode.SetValue(comp, Enum.ToObject(fPurifierMode.FieldType, modeInt));
            mPurifierInvCache?.Invoke(comp, null);
            mPurifierUpdPower?.Invoke(comp, null);
        }

        private static bool PreJavelinPick(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var comp = fJavelinDispThis?.GetValue(__instance) as ThingComp;
            var picked = fJavelinDispPicked?.GetValue(__instance);
            if (comp?.parent == null || picked == null) return true;
            var key = AccessTools.Field(picked.GetType(), "key")?.GetValue(picked) as string
                   ?? AccessTools.Property(picked.GetType(), "Key")?.GetValue(picked, null) as string;
            if (key == null) return true;
            SyncJavelinKey(comp.parent, key);
            return false;
        }
        private static void SyncJavelinKey(Thing parent, string key)
        {
            if (parent == null || parent.Destroyed || fJavelinLoadedKey == null) return;
            var comp = Wave3aUtil.FindCompOfType(parent, tJavelin);
            if (comp != null) fJavelinLoadedKey.SetValue(comp, key);
        }
    }

    // -------------------------------------------------------------------------
    // 11. vanillaexpanded.vanillatradingexpanded — Window_Contracts Complete/Cancel/Submit sync
    // -------------------------------------------------------------------------
    [MpCompatFor("vanillaexpanded.vanillatradingexpanded")]
    internal class FieldV2Wave3bVteContracts
    {
        private const string Tag = "[MPCompat - Wave3B VTE] ";
        private static Type tTradingMgr, tContract;
        private static FieldInfo fTmInstance, fNpcContracts, fPlayerContracts;
        private static FieldInfo fContractMap, fContractItem, fContractStuff, fContractAmount, fContractReward, fContractRewardF, fContractExpires;
        private static MethodInfo mCompleteContract;

        private static readonly MethodInfo MInterceptRemove = AccessTools.Method(typeof(FieldV2Wave3bVteContracts), nameof(InterceptPlayerRemove));
        private static readonly MethodInfo MInterceptAdd = AccessTools.Method(typeof(FieldV2Wave3bVteContracts), nameof(InterceptPlayerAdd));

        public FieldV2Wave3bVteContracts(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bVteContracts);
            tTradingMgr = AccessTools.TypeByName("VanillaTradingExpanded.TradingManager");
            tContract = AccessTools.TypeByName("VanillaTradingExpanded.Contract");
            var tWin = AccessTools.TypeByName("VanillaTradingExpanded.Window_Contracts");
            if (tTradingMgr == null || tContract == null || tWin == null)
            {
                Log.Error(Tag + "Missing VTE contract types");
                return;
            }

            fTmInstance = AccessTools.Field(tTradingMgr, "Instance");
            fNpcContracts = AccessTools.Field(tTradingMgr, "npcSubmittedContracts");
            fPlayerContracts = AccessTools.Field(tTradingMgr, "playerSubmittedContracts");
            mCompleteContract = AccessTools.DeclaredMethod(tTradingMgr, "CompleteContract", new[] { tContract });

            if (fTmInstance == null || fNpcContracts == null || fPlayerContracts == null || mCompleteContract == null)
            {
                Log.Error(Tag + "Missing TradingManager reflection handles (Instance/npcSubmittedContracts/playerSubmittedContracts/CompleteContract)");
                return;
            }

            fContractMap = AccessTools.Field(tContract, "mapToTakeItems");
            fContractItem = AccessTools.Field(tContract, "item");
            fContractStuff = AccessTools.Field(tContract, "stuff");
            fContractAmount = AccessTools.Field(tContract, "amount");
            fContractReward = AccessTools.Field(tContract, "reward");
            fContractRewardF = AccessTools.Field(tContract, "rewardAsFloat");
            fContractExpires = AccessTools.Field(tContract, "expiresInTicks");

            MP.RegisterSyncMethod(me, nameof(SyncCompleteNpcContract));
            MP.RegisterSyncMethod(me, nameof(SyncCancelPlayerContract));
            MP.RegisterSyncMethod(me, nameof(SyncSubmitPlayerContract));

            Track2SMF.Patch(mCompleteContract, me, prefix: nameof(PreCompleteContract), label: "Wave3B VTE CompleteContract");
            Track2SMF.Patch(
                AccessTools.DeclaredMethod(tWin, "DoWindowContents", new[] { typeof(Rect) }),
                me,
                transpiler: nameof(TranspileContractsWindow),
                label: "Wave3B VTE Window_Contracts.DoWindowContents");
        }

        private static bool PreCompleteContract(object __instance, object __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || __0 == null || fNpcContracts == null) return true;
            var list = fNpcContracts.GetValue(__instance) as IList;
            if (list == null) return true;
            int idx = list.IndexOf(__0);
            if (idx < 0) return false;
            var takeMap = fContractMap?.GetValue(__0) as Map;
            SyncCompleteNpcContract(idx, takeMap);
            return false;
        }

        private static void SyncCompleteNpcContract(int idx, Map takeMap)
        {
            var mgr = fTmInstance?.GetValue(null);
            var list = mgr != null ? fNpcContracts?.GetValue(mgr) as IList : null;
            if (list == null || idx < 0 || idx >= list.Count) return;
            var c = list[idx];
            if (c == null) return;
            fContractMap?.SetValue(c, takeMap);
            mCompleteContract?.Invoke(mgr, new[] { c });
        }

        private static bool InterceptPlayerRemove(object listObj, object contract)
        {
            if (!Wave3aUtil.InMpUi())
                return listObj is IList l && l.Contains(contract) && RemoveReturn(l, contract);
            if (listObj is IList list)
            {
                int idx = list.IndexOf(contract);
                if (idx >= 0) SyncCancelPlayerContract(idx);
            }
            return true;
        }

        private static bool RemoveReturn(IList l, object item)
        {
            l.Remove(item);
            return true;
        }

        private static void SyncCancelPlayerContract(int idx)
        {
            var mgr = fTmInstance?.GetValue(null);
            var list = mgr != null ? fPlayerContracts?.GetValue(mgr) as IList : null;
            if (list != null && idx >= 0 && idx < list.Count)
                list.RemoveAt(idx);
        }

        private static void InterceptPlayerAdd(object listObj, object contract)
        {
            if (!Wave3aUtil.InMpUi())
            {
                if (listObj is IList l) l.Add(contract);
                return;
            }
            if (contract == null) return;
            var item = fContractItem?.GetValue(contract) as ThingDef;
            var stuff = fContractStuff?.GetValue(contract) as ThingDef;
            int amount = (int)(fContractAmount?.GetValue(contract) ?? 0);
            int reward = (int)(fContractReward?.GetValue(contract) ?? 0);
            float rewardF = (float)(fContractRewardF?.GetValue(contract) ?? 0f);
            int expires = (int)(fContractExpires?.GetValue(contract) ?? 0);
            SyncSubmitPlayerContract(item, stuff, amount, reward, rewardF, expires);
        }

        private static void SyncSubmitPlayerContract(ThingDef item, ThingDef stuff, int amount, int reward, float rewardAsFloat, int expiresInTicks)
        {
            var mgr = fTmInstance?.GetValue(null);
            var list = mgr != null ? fPlayerContracts?.GetValue(mgr) as IList : null;
            if (list == null || tContract == null || item == null) return;
            var c = Activator.CreateInstance(tContract);
            fContractItem?.SetValue(c, item);
            fContractStuff?.SetValue(c, stuff);
            fContractAmount?.SetValue(c, amount);
            fContractReward?.SetValue(c, reward);
            fContractRewardF?.SetValue(c, rewardAsFloat);
            fContractExpires?.SetValue(c, expiresInTicks);
            list.Add(c);
        }

        private static IEnumerable<CodeInstruction> TranspileContractsWindow(IEnumerable<CodeInstruction> instructions)
        {
            var list = new List<CodeInstruction>(instructions);
            var mListRemove = fPlayerContracts != null ? AccessTools.Method(fPlayerContracts.FieldType, "Remove", new[] { tContract }) : null;
            var mListAdd = fPlayerContracts != null ? AccessTools.Method(fPlayerContracts.FieldType, "Add", new[] { tContract }) : null;

            bool sawPlayerList = false;
            for (int i = 0; i < list.Count; i++)
            {
                var ci = list[i];
                if (ci.opcode == OpCodes.Ldfld && ReferenceEquals(ci.operand, fPlayerContracts))
                    sawPlayerList = true;
                else if (sawPlayerList && mListRemove != null && ci.Calls(mListRemove))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = MInterceptRemove;
                    sawPlayerList = false;
                }
                else if (sawPlayerList && mListAdd != null && ci.Calls(mListAdd))
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = MInterceptAdd;
                    sawPlayerList = false;
                }
                else if (ci.opcode == OpCodes.Ldfld && ReferenceEquals(ci.operand, fNpcContracts))
                {
                    sawPlayerList = false;
                }
            }
            return list;
        }
    }

    // -------------------------------------------------------------------------
    // 12. ancot.ancotlibrary — DroneGizmo, CompMechAutoFight, CompMechCarrier_Custom,
    //     CompTransporterCustom, Dialog_NameWeapon, AncotFleckMaker, SignalAction_FactionChange, TraderStockCustom
    // -------------------------------------------------------------------------
    [MpCompatFor("ancot.ancotlibrary")]
    internal class FieldV2Wave3bAncotLibrary
    {
        private static readonly MethodInfo MGetCurrentMap = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
        private static readonly MethodInfo MDetHomeMap = AccessTools.Method(typeof(FieldV2Wave3bAncotLibrary), nameof(DeterministicHomeMap));
        private static readonly MethodInfo MSetCurTimeSpeed = AccessTools.PropertySetter(typeof(TickManager), nameof(TickManager.CurTimeSpeed));
        private static readonly MethodInfo MSetTimeSpeedSafe = AccessTools.Method(typeof(FieldV2Wave3bAncotLibrary), nameof(SetTimeSpeedSafe));

        private static Type tCompDrone, tWorkModeDef, tAutoFight, tMechCarrier, tTransporterCustom;
        private static FieldInfo fDroneGizmoPowerCell, fDroneGizmoGrouped;
        private static FieldInfo fDroneAutoRepair, fDroneWorkMode, fDronePercentRecharge;
        private static FieldInfo fDg111Wm, fDg111Loc1, fDg110PowerCell, fDg110Grouped;
        private static MethodInfo mAutoFightToggle, mCarrierSpawn, mCarrierRecover, mCarrierDevReset, mTransCancel;

        public FieldV2Wave3bAncotLibrary(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bAncotLibrary);

            MP.RegisterSyncMethod(me, nameof(SyncDroneWorkMode));
            MP.RegisterSyncMethod(me, nameof(SyncDroneAutoRepair));
            MP.RegisterSyncMethod(me, nameof(SyncDroneRecharge));
            MP.RegisterSyncMethod(me, nameof(SyncAutoFightToggle));
            MP.RegisterSyncMethod(me, nameof(SyncMechCarrierAction));
            MP.RegisterSyncMethod(me, nameof(SyncMechCarrierDevReset)).SetDebugOnly();
            MP.RegisterSyncMethod(me, nameof(SyncTransporterCancel));
            MP.RegisterSyncMethod(me, nameof(SyncNameWeapon));

            // 12a. DroneGizmo
            tCompDrone = AccessTools.TypeByName("AncotLibrary.CompDrone");
            tWorkModeDef = AccessTools.TypeByName("AncotLibrary.DroneWorkModeDef");
            var tDroneGizmo = AccessTools.TypeByName("AncotLibrary.DroneGizmo");
            if (tDroneGizmo != null && tCompDrone != null)
            {
                fDroneGizmoPowerCell = AccessTools.Field(tDroneGizmo, "powerCell");
                fDroneGizmoGrouped = AccessTools.Field(tDroneGizmo, "groupedComps");
                fDroneAutoRepair = AccessTools.Field(tCompDrone, "autoRepair");
                fDroneWorkMode = AccessTools.Field(tCompDrone, "workMode");
                fDronePercentRecharge = AccessTools.Field(tCompDrone, "PercentRecharge");

                var mWorkOpt = MpMethodUtil.GetLambda(tDroneGizmo, "GetWorkModeOptions", lambdaOrdinal: 1);
                if (mWorkOpt != null)
                {
                    fDg111Wm = AccessTools.Field(mWorkOpt.DeclaringType, "wm");
                    fDg111Loc1 = AccessTools.Field(mWorkOpt.DeclaringType, "CS$<>8__locals1");
                    if (fDg111Loc1 != null)
                    {
                        fDg110PowerCell = AccessTools.Field(fDg111Loc1.FieldType, "powerCell");
                        fDg110Grouped = AccessTools.Field(fDg111Loc1.FieldType, "groupedComps");
                    }
                    Track2SMF.Patch(mWorkOpt, me, prefix: nameof(PreDroneWorkMode), label: "Wave3B Ancot DroneGizmo WorkMode");
                }

                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tDroneGizmo, "GizmoOnGUI"),
                    me,
                    prefix: nameof(PreDroneGizmoGui),
                    postfix: nameof(PostDroneGizmoGui),
                    label: "Wave3B Ancot DroneGizmo.GizmoOnGUI");
            }

            // 12b. CompMechAutoFight
            tAutoFight = AccessTools.TypeByName("AncotLibrary.CompMechAutoFight");
            if (tAutoFight != null)
            {
                mAutoFightToggle = MpMethodUtil.GetLambda(tAutoFight, "GetGizmos", lambdaOrdinal: 0);
                Track2SMF.Patch(mAutoFightToggle, me, prefix: nameof(PreAutoFight), label: "Wave3B Ancot CompMechAutoFight");
            }

            // 12c. CompMechCarrier_Custom
            tMechCarrier = AccessTools.TypeByName("AncotLibrary.CompMechCarrier_Custom");
            if (tMechCarrier != null)
            {
                mCarrierSpawn = MpMethodUtil.GetLambda(tMechCarrier, "CompGetGizmosExtra", lambdaOrdinal: 1);
                mCarrierRecover = MpMethodUtil.GetLambda(tMechCarrier, "CompGetGizmosExtra", lambdaOrdinal: 3);
                mCarrierDevReset = MpMethodUtil.GetLambda(tMechCarrier, "CompGetGizmosExtra", lambdaOrdinal: 4);
                Track2SMF.Patch(mCarrierSpawn, me, prefix: nameof(PreCarrierSpawn), label: "Wave3B Ancot MechCarrier Spawn");
                Track2SMF.Patch(mCarrierRecover, me, prefix: nameof(PreCarrierRecover), label: "Wave3B Ancot MechCarrier Recover");
                Track2SMF.Patch(mCarrierDevReset, me, prefix: nameof(PreCarrierDevReset), label: "Wave3B Ancot MechCarrier DevReset");
            }

            // 12d. CompTransporterCustom CancelLoad
            tTransporterCustom = AccessTools.TypeByName("AncotLibrary.CompTransporterCustom");
            if (tTransporterCustom != null)
            {
                mTransCancel = MpMethodUtil.GetLambda(tTransporterCustom, "CompGetGizmosExtra", lambdaOrdinal: 1);
                Track2SMF.Patch(mTransCancel, me, prefix: nameof(PreTransCancel), label: "Wave3B Ancot CompTransporterCustom CancelLoad");
            }

            // 12e. Dialog_NameWeapon -> calls WeaponTraitsUtility.SetUniqueName(Thing, string) directly on Accept
            var tWepUtil = AccessTools.TypeByName("AncotLibrary.WeaponTraitsUtility");
            if (tWepUtil != null)
            {
                var mSetName = AccessTools.DeclaredMethod(tWepUtil, "SetUniqueName", new[] { typeof(Thing), typeof(string) });
                Track2SMF.Patch(mSetName, me, prefix: nameof(PreSetWeaponName), label: "Wave3B Ancot WeaponTraitsUtility.SetUniqueName");
            }

            // 12f. AncotFleckMaker.ThrowTrailFleckUp
            Track2SMF.PatchPushPopRandMp(AccessTools.Method("AncotLibrary.AncotFleckMaker:ThrowTrailFleckUp"), "Wave3B Ancot AncotFleckMaker.ThrowTrailFleckUp");

            // 12g. SignalAction_FactionChange
            var tSigFac = AccessTools.TypeByName("AncotLibrary.SignalAction_FactionChange");
            if (tSigFac != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tSigFac, "DoAction"),
                    me,
                    transpiler: nameof(TranspileSuppressPause),
                    label: "Wave3B Ancot SignalAction_FactionChange.DoAction");
            }

            // 12h. ThingSetMaker_TraderStockCustom
            var tTrader = AccessTools.TypeByName("AncotLibrary.ThingSetMaker_TraderStockCustom");
            if (tTrader != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tTrader, "Generate"),
                    me,
                    transpiler: nameof(TranspileDropCurrentMap),
                    label: "Wave3B Ancot ThingSetMaker_TraderStockCustom.Generate");
            }
        }

        private static List<Thing> CollectDroneParents(object primaryComp, object groupedObj)
        {
            var things = new List<Thing>();
            if (primaryComp is ThingComp tc && tc.parent != null) things.Add(tc.parent);
            if (groupedObj is IEnumerable en)
            {
                foreach (var o in en)
                    if (o is ThingComp gc && gc.parent != null && !things.Contains(gc.parent))
                        things.Add(gc.parent);
            }
            return things;
        }

        private static bool PreDroneWorkMode(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || fDg111Wm == null || fDg111Loc1 == null) return true;
            var wmDef = fDg111Wm.GetValue(__instance) as Def;
            var loc1 = fDg111Loc1.GetValue(__instance);
            if (wmDef == null || loc1 == null) return true;
            var things = CollectDroneParents(fDg110PowerCell?.GetValue(loc1), fDg110Grouped?.GetValue(loc1));
            if (things.Count == 0) return true;
            SyncDroneWorkMode(things, wmDef.defName);
            return false;
        }

        private static void SyncDroneWorkMode(List<Thing> things, string defName)
        {
            if (things == null || string.IsNullOrEmpty(defName) || tWorkModeDef == null || fDroneWorkMode == null) return;
            var def = GenDefDatabase.GetDefSilentFail(tWorkModeDef, defName, false);
            if (def == null) return;
            for (int i = 0; i < things.Count; i++)
            {
                var th = things[i];
                if (th == null || th.Destroyed) continue;
                var comp = Wave3aUtil.FindCompOfType(th, tCompDrone);
                if (comp == null) continue;
                fDroneWorkMode.SetValue(comp, def);
                if (th is Pawn p) p.jobs?.StopAll();
            }
        }

        private struct DroneGuiState
        {
            public bool active;
            public bool autoRepair;
            public float recharge;
            public List<(object comp, bool autoRepair, float recharge)> groupedSnap;
        }

        private static void PreDroneGizmoGui(object __instance, out DroneGuiState __state)
        {
            __state = default;
            if (!Wave3aUtil.InMpUi() || __instance == null || fDroneGizmoPowerCell == null) return;
            var comp = fDroneGizmoPowerCell.GetValue(__instance);
            if (comp == null) return;
            __state.active = true;
            __state.autoRepair = fDroneAutoRepair != null && (bool)fDroneAutoRepair.GetValue(comp);
            __state.recharge = fDronePercentRecharge != null ? (float)fDronePercentRecharge.GetValue(comp) : 0f;
            if (fDroneGizmoGrouped?.GetValue(__instance) is IEnumerable en)
            {
                var list = new List<(object, bool, float)>();
                foreach (var gc in en)
                {
                    if (gc == null || ReferenceEquals(gc, comp)) continue;
                    bool ga = fDroneAutoRepair != null && (bool)fDroneAutoRepair.GetValue(gc);
                    float gr = fDronePercentRecharge != null ? (float)fDronePercentRecharge.GetValue(gc) : 0f;
                    list.Add((gc, ga, gr));
                }
                __state.groupedSnap = list;
            }
        }

        private static void PostDroneGizmoGui(object __instance, DroneGuiState __state)
        {
            if (!__state.active || !Wave3aUtil.InMpUi() || __instance == null) return;
            var comp = fDroneGizmoPowerCell.GetValue(__instance);
            if (comp == null) return;
            bool curAuto = fDroneAutoRepair != null && (bool)fDroneAutoRepair.GetValue(comp);
            float curRech = fDronePercentRecharge != null ? (float)fDronePercentRecharge.GetValue(comp) : 0f;

            if (curAuto != __state.autoRepair)
            {
                fDroneAutoRepair.SetValue(comp, __state.autoRepair);
                if (__state.groupedSnap != null)
                {
                    for (int i = 0; i < __state.groupedSnap.Count; i++)
                        fDroneAutoRepair.SetValue(__state.groupedSnap[i].comp, __state.groupedSnap[i].autoRepair);
                }
                var things = CollectDroneParents(comp, fDroneGizmoGrouped?.GetValue(__instance));
                if (things.Count > 0) SyncDroneAutoRepair(things, curAuto);
            }
            if (Mathf.Abs(curRech - __state.recharge) > 0.0001f)
            {
                fDronePercentRecharge.SetValue(comp, __state.recharge);
                if (__state.groupedSnap != null)
                {
                    for (int i = 0; i < __state.groupedSnap.Count; i++)
                        fDronePercentRecharge.SetValue(__state.groupedSnap[i].comp, __state.groupedSnap[i].recharge);
                }
                var things = CollectDroneParents(comp, fDroneGizmoGrouped?.GetValue(__instance));
                if (things.Count > 0) SyncDroneRecharge(things, curRech);
            }
        }

        private static void SyncDroneAutoRepair(List<Thing> things, bool val)
        {
            if (things == null || fDroneAutoRepair == null) return;
            for (int i = 0; i < things.Count; i++)
            {
                if (things[i] == null || things[i].Destroyed) continue;
                var c = Wave3aUtil.FindCompOfType(things[i], tCompDrone);
                if (c != null) fDroneAutoRepair.SetValue(c, val);
            }
        }

        private static void SyncDroneRecharge(List<Thing> things, float val)
        {
            if (things == null || fDronePercentRecharge == null) return;
            for (int i = 0; i < things.Count; i++)
            {
                if (things[i] == null || things[i].Destroyed) continue;
                var c = Wave3aUtil.FindCompOfType(things[i], tCompDrone);
                if (c != null) fDronePercentRecharge.SetValue(c, val);
            }
        }

        private static bool PreAutoFight(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncAutoFightToggle(__instance.parent);
            return false;
        }
        private static void SyncAutoFightToggle(Thing parent)
        {
            if (parent == null || parent.Destroyed) return;
            var comp = Wave3aUtil.FindCompOfType(parent, tAutoFight);
            if (comp != null) mAutoFightToggle?.Invoke(comp, null);
        }

        private static bool PreCarrierSpawn(ThingComp __instance) => HandleCarrier(__instance, 0);
        private static bool PreCarrierRecover(ThingComp __instance) => HandleCarrier(__instance, 1);
        private static bool HandleCarrier(ThingComp comp, int kind)
        {
            if (!Wave3aUtil.InMpUi() || comp?.parent == null) return true;
            SyncMechCarrierAction(comp.parent, kind);
            return false;
        }
        private static void SyncMechCarrierAction(Thing parent, int kind)
        {
            if (parent == null || parent.Destroyed) return;
            var comp = Wave3aUtil.FindCompOfType(parent, tMechCarrier);
            if (comp == null) return;
            if (kind == 0) mCarrierSpawn?.Invoke(comp, null);
            else if (kind == 1) mCarrierRecover?.Invoke(comp, null);
        }

        private static bool PreCarrierDevReset(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncMechCarrierDevReset(__instance.parent);
            return false;
        }
        private static void SyncMechCarrierDevReset(Thing parent)
        {
            if (parent == null || parent.Destroyed) return;
            var comp = Wave3aUtil.FindCompOfType(parent, tMechCarrier);
            if (comp != null) mCarrierDevReset?.Invoke(comp, null);
        }

        private static bool PreTransCancel(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SoundDefOf.Designate_Cancel.PlayOneShotOnCamera();
            SyncTransporterCancel(__instance.parent);
            return false;
        }
        private static void SyncTransporterCancel(Thing parent)
        {
            if (parent == null || parent.Destroyed) return;
            var comp = Wave3aUtil.FindCompOfType(parent, tTransporterCustom);
            if (comp != null) mTransCancel?.Invoke(comp, null);
        }

        private static bool PreSetWeaponName(Thing __0, string __1)
        {
            if (!Wave3aUtil.InMpUi() || __0 == null) return true;
            SyncNameWeapon(__0, __1 ?? "");
            return false;
        }
        private static void SyncNameWeapon(Thing weapon, string name)
        {
            if (weapon == null || weapon.Destroyed) return;
            var comp = weapon.TryGetComp<CompUniqueWeapon>();
            if (comp != null)
            {
                var fName = AccessTools.Field(typeof(CompUniqueWeapon), "name");
                fName?.SetValue(comp, name);
            }
        }

        private static void SetTimeSpeedSafe(TickManager tm, TimeSpeed speed)
        {
            if (MP.IsInMultiplayer) return;
            tm.CurTimeSpeed = speed;
        }

        private static IEnumerable<CodeInstruction> TranspileSuppressPause(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MSetCurTimeSpeed != null && ci.Calls(MSetCurTimeSpeed))
                {
                    var repl = new CodeInstruction(OpCodes.Call, MSetTimeSpeedSafe);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                    continue;
                }
                yield return ci;
            }
        }

        private static Map DeterministicHomeMap()
            => MP.IsInMultiplayer ? Track2SMF.DeterministicPlayerHomeMap() : Find.CurrentMap;

        private static IEnumerable<CodeInstruction> TranspileDropCurrentMap(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MGetCurrentMap != null && ci.Calls(MGetCurrentMap))
                {
                    var repl = new CodeInstruction(OpCodes.Call, MDetHomeMap);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                    continue;
                }
                yield return ci;
            }
        }
    }

    // -------------------------------------------------------------------------
    // 13. ancot.milirarace — CompThingContainer_Milian, WorldObjectCompMiliraSettlement, PawnColumnWorker_EquipmentMilian
    //     (Note: MiliraGameComponent_OverallControl Find.CurrentMap already patched in AuditTrack2SimTicks.cs)
    // -------------------------------------------------------------------------
    [MpCompatFor("ancot.milirarace")]
    internal class FieldV2Wave3bMiliraRace
    {
        private static Type tContainerMilian, tSettlementComp;
        private static MethodInfo mMilianCancelLoad, mHandOverLambda;
        private static FieldInfo fHandOverThis, fHandOverCaravan, fEquipPawn;

        public FieldV2Wave3bMiliraRace(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bMiliraRace);
            MP.RegisterSyncMethod(me, nameof(SyncMilianExitFortress));
            MP.RegisterSyncMethod(me, nameof(SyncHandOverFallenAngel));
            MP.RegisterSyncMethod(me, nameof(SyncMilianStopJobs));

            tContainerMilian = AccessTools.TypeByName("Milira.CompThingContainer_Milian");
            if (tContainerMilian != null)
            {
                mMilianCancelLoad = MpMethodUtil.GetLambda(tContainerMilian, "CompGetGizmosExtra", lambdaOrdinal: 0);
                Track2SMF.Patch(mMilianCancelLoad, me, prefix: nameof(PreMilianExit), label: "Wave3B Milira CompThingContainer_Milian ExitFortress");
            }

            tSettlementComp = AccessTools.TypeByName("Milira.WorldObjectCompMiliraSettlement");
            if (tSettlementComp != null)
            {
                mHandOverLambda = MpMethodUtil.GetLambda(tSettlementComp, "GetCaravanGizmos", lambdaOrdinal: 0);
                if (mHandOverLambda != null)
                {
                    fHandOverThis = AccessTools.Field(mHandOverLambda.DeclaringType, "<>4__this");
                    fHandOverCaravan = AccessTools.Field(mHandOverLambda.DeclaringType, "caravan");
                    Track2SMF.Patch(mHandOverLambda, me, prefix: nameof(PreHandOver), label: "Wave3B Milira WorldObjectCompMiliraSettlement HandOver");
                }
            }

            var tEquipCol = AccessTools.TypeByName("Milira.PawnColumnWorker_EquipmentMilian");
            if (tEquipCol != null)
            {
                var mStop = MpMethodUtil.GetLambda(tEquipCol, "GetEquipmentFloatMenu", lambdaOrdinal: 0);
                if (mStop != null)
                {
                    fEquipPawn = AccessTools.Field(mStop.DeclaringType, "pawn");
                    Track2SMF.Patch(mStop, me, prefix: nameof(PreEquipStopAll), label: "Wave3B Milira PawnColumnWorker_EquipmentMilian StopAll");
                }
            }
        }

        private static bool PreMilianExit(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncMilianExitFortress(__instance.parent);
            return false;
        }
        private static void SyncMilianExitFortress(Thing parent)
        {
            if (parent == null || parent.Destroyed) return;
            var comp = Wave3aUtil.FindCompOfType(parent, tContainerMilian);
            if (comp != null) mMilianCancelLoad?.Invoke(comp, null);
        }

        private static bool PreHandOver(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var comp = fHandOverThis?.GetValue(__instance) as WorldObjectComp;
            var caravan = fHandOverCaravan?.GetValue(__instance) as Caravan;
            if (comp?.parent == null || caravan == null) return true;
            SyncHandOverFallenAngel(comp.parent, caravan);
            return false;
        }
        private static void SyncHandOverFallenAngel(WorldObject settlement, Caravan caravan)
        {
            if (settlement == null || settlement.Destroyed || caravan == null || caravan.Destroyed || mHandOverLambda == null) return;
            WorldObjectComp comp = null;
            if (settlement.AllComps != null)
            {
                for (int i = 0; i < settlement.AllComps.Count; i++)
                    if (tSettlementComp.IsInstanceOfType(settlement.AllComps[i])) { comp = settlement.AllComps[i]; break; }
            }
            if (comp == null) return;
            bool pushed = false;
            if (caravan.Faction != null) { FullCust3.Push(null, caravan.Faction); pushed = true; }
            try
            {
                var closure = Activator.CreateInstance(mHandOverLambda.DeclaringType);
                fHandOverThis?.SetValue(closure, comp);
                fHandOverCaravan?.SetValue(closure, caravan);
                mHandOverLambda.Invoke(closure, null);
            }
            finally
            {
                if (pushed) FullCust3.Pop(null);
            }
        }

        private static bool PreEquipStopAll(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var pawn = fEquipPawn?.GetValue(__instance) as Pawn;
            if (pawn == null) return true;
            SyncMilianStopJobs(pawn);
            return false;
        }
        private static void SyncMilianStopJobs(Pawn pawn)
        {
            if (pawn != null && !pawn.Destroyed) pawn.jobs?.StopAll();
        }
    }

    // -------------------------------------------------------------------------
    // 14. grimworld.framework — GarageDoor/GarageAutodoor (both assemblies), Building_Chamber, EmperorLOTD
    // -------------------------------------------------------------------------
    [MpCompatFor("grimworld.framework")]
    internal class FieldV2Wave3bGrimWorld
    {
        private static readonly MethodInfo MGetOfPlayer = AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
        private static readonly MethodInfo MResolveEmperorFaction = AccessTools.Method(typeof(FieldV2Wave3bGrimWorld), nameof(ResolveEmperorFaction));
        private static MethodInfo mChamberEject, mChamberDevFinish;

        public FieldV2Wave3bGrimWorld(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bGrimWorld);
            MP.RegisterSyncMethod(me, nameof(SyncGarageDoorAction));
            MP.RegisterSyncMethod(me, nameof(SyncChamberEject));
            MP.RegisterSyncMethod(me, nameof(SyncChamberDevFinish)).SetDebugOnly();

            // 14a. GarageDoor (incl. GarageAutodoor inherited StartOpening/StartClosing) across ALL loaded assemblies (Vehicles_of_Grimworld & GWGarageDoors)
            var seen = new HashSet<Type>();
            var doorStaticProps = new List<PropertyInfo>();
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type tDoor = null;
                try
                {
                    tDoor = asm.GetType("Vehicles_of_Grimworld.GarageDoor", false);
                }
                catch { continue; }

                if (tDoor != null && seen.Add(tDoor))
                {
                    Track2SMF.Patch(AccessTools.DeclaredMethod(tDoor, "Cancel"), me, prefix: nameof(PreDoorCancel), label: "Wave3B GW GarageDoor.Cancel (" + asm.GetName().Name + ")");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(tDoor, "RequestOpen"), me, prefix: nameof(PreDoorReqOpen), label: "Wave3B GW GarageDoor.RequestOpen (" + asm.GetName().Name + ")");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(tDoor, "RequestClose"), me, prefix: nameof(PreDoorReqClose), label: "Wave3B GW GarageDoor.RequestClose (" + asm.GetName().Name + ")");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(tDoor, "StartOpening"), me, prefix: nameof(PreDoorStartOpen), label: "Wave3B GW GarageDoor.StartOpening (" + asm.GetName().Name + ")");
                    Track2SMF.Patch(AccessTools.DeclaredMethod(tDoor, "StartClosing"), me, prefix: nameof(PreDoorStartClose), label: "Wave3B GW GarageDoor.StartClosing (" + asm.GetName().Name + ")");
                    var pList = AccessTools.Property(tDoor, "GarageDoors");
                    if (pList != null) doorStaticProps.Add(pList);
                }
            }
            if (doorStaticProps.Count > 0)
            {
                Track2SMF.RegisterReset(() =>
                {
                    for (int i = 0; i < doorStaticProps.Count; i++)
                    {
                        if (doorStaticProps[i].GetValue(null, null) is IList l) l.Clear();
                    }
                });
            }

            // 14b. Chamber.Building_Chamber
            var tChamber = AccessTools.TypeByName("Chamber.Building_Chamber");
            if (tChamber != null)
            {
                mChamberEject = AccessTools.DeclaredMethod(tChamber, "EjectContents", Type.EmptyTypes);
                mChamberDevFinish = MpMethodUtil.GetLambda(tChamber, "GetGizmos", lambdaOrdinal: 2);
                Track2SMF.Patch(mChamberEject, me, prefix: nameof(PreChamberEject), label: "Wave3B GW Building_Chamber.EjectContents");
                Track2SMF.Patch(mChamberDevFinish, me, prefix: nameof(PreChamberDevFinish), label: "Wave3B GW Building_Chamber DevFinish");
            }

            // 14c. gwrulers.CompAbilityEffect_EmperorLOTD
            var tEmp = AccessTools.TypeByName("gwrulers.CompAbilityEffect_EmperorLOTD");
            if (tEmp != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tEmp, "Apply", new[] { typeof(LocalTargetInfo), typeof(LocalTargetInfo) }),
                    me,
                    transpiler: nameof(TranspileEmperorFaction),
                    label: "Wave3B GW CompAbilityEffect_EmperorLOTD.Apply");
            }
        }

        private static bool PreDoorCancel(Building __instance) => HandleGarageDoor(__instance, 0);
        private static bool PreDoorReqOpen(Building __instance) => HandleGarageDoor(__instance, 1);
        private static bool PreDoorReqClose(Building __instance) => HandleGarageDoor(__instance, 2);
        private static bool PreDoorStartOpen(Building __instance) => HandleGarageDoor(__instance, 3);
        private static bool PreDoorStartClose(Building __instance) => HandleGarageDoor(__instance, 4);

        private static bool HandleGarageDoor(Building door, int op)
        {
            if (!Wave3aUtil.InMpUi() || door == null) return true;
            SyncGarageDoorAction(door, op);
            return false;
        }
        private static void SyncGarageDoorAction(Building door, int op)
        {
            if (door == null || door.Destroyed) return;
            var dt = door.GetType();
            string name = op switch
            {
                0 => "Cancel",
                1 => "RequestOpen",
                2 => "RequestClose",
                3 => "StartOpening",
                4 => "StartClosing",
                _ => null
            };
            if (name != null) AccessTools.Method(dt, name, Type.EmptyTypes)?.Invoke(door, null);
        }

        private static bool PreChamberEject(Building __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncChamberEject(__instance);
            return false;
        }
        private static void SyncChamberEject(Building b)
        {
            if (b != null && !b.Destroyed) mChamberEject?.Invoke(b, null);
        }

        private static bool PreChamberDevFinish(Building __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncChamberDevFinish(__instance);
            return false;
        }
        private static void SyncChamberDevFinish(Building b)
        {
            if (b != null && !b.Destroyed) mChamberDevFinish?.Invoke(b, null);
        }

        private static Faction ResolveEmperorFaction(CompAbilityEffect comp)
        {
            if (!MP.IsInMultiplayer) return Faction.OfPlayer;
            var pf = comp?.parent?.pawn?.Faction;
            if (pf != null && Track2SMF.IsRealPlayerFaction(pf)) return pf;
            return FullCust3.LowestRealPlayerIfSpectator(Faction.OfPlayer);
        }

        private static IEnumerable<CodeInstruction> TranspileEmperorFaction(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MGetOfPlayer != null && ci.Calls(MGetOfPlayer))
                {
                    var ld = new CodeInstruction(OpCodes.Ldarg_0);
                    ld.labels.AddRange(ci.labels);
                    ld.blocks.AddRange(ci.blocks);
                    yield return ld;
                    yield return new CodeInstruction(OpCodes.Call, MResolveEmperorFaction);
                    continue;
                }
                yield return ci;
            }
        }
    }

    // -------------------------------------------------------------------------
    // 15. neronix17.toolbox (TabulaRasa) — SlotLoadable, 4 PawnGroupMakers, Comp_Shield Def clone, PawnSpawner/GrownBuilding OfPlayer
    // -------------------------------------------------------------------------
    [MpCompatFor("neronix17.toolbox")]
    internal class FieldV2Wave3bTabulaRasa
    {
        private static readonly MethodInfo MGetCurrentMap = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
        private static readonly MethodInfo MResolveGroupMap = AccessTools.Method(typeof(FieldV2Wave3bTabulaRasa), nameof(ResolveGroupMap));
        private static readonly MethodInfo MMemberwiseClone = AccessTools.Method(typeof(object), "MemberwiseClone");
        private static readonly HashSet<int> ClonedHeatPropComps = new HashSet<int>();

        private static FieldInfo fSlotThing, fSlotPawn;
        private static MethodInfo mSlotLambda;
        private static PropertyInfo pShieldHeatComp;

        public FieldV2Wave3bTabulaRasa(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bTabulaRasa);
            MP.RegisterSyncMethod(me, nameof(SyncSlotLoadableOrder));

            // 15a. FloatMenuProvider_SlotLoadable
            var tSlot = AccessTools.TypeByName("TabulaRasa.FloatMenuProvider_SlotLoadable");
            if (tSlot != null)
            {
                mSlotLambda = MpMethodUtil.GetLambda(tSlot, "GetSingleOptionFor", lambdaOrdinal: 0);
                if (mSlotLambda != null)
                {
                    fSlotThing = AccessTools.Field(mSlotLambda.DeclaringType, "clickedThing");
                    fSlotPawn = AccessTools.Field(mSlotLambda.DeclaringType, "pawn");
                    Track2SMF.Patch(mSlotLambda, me, prefix: nameof(PreSlotLoadable), label: "Wave3B TabulaRasa SlotLoadable");
                }
            }

            // 15b. 4 PawnGroupMaker_* CanGenerate
            foreach (var gmName in new[]
            {
                "TabulaRasa.PawnGroupMaker_Pollution",
                "TabulaRasa.PawnGroupMaker_PollutionExact",
                "TabulaRasa.PawnGroupMaker_Temperature",
                "TabulaRasa.PawnGroupMaker_Complex"
            })
            {
                var tGm = AccessTools.TypeByName(gmName);
                if (tGm == null) continue;
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tGm, "CanGenerate", new[] { typeof(PawnGroupMakerParms) }),
                    me,
                    transpiler: nameof(TranspileGroupMakerMap),
                    label: "Wave3B TabulaRasa " + gmName + ".CanGenerate");
            }

            // 15c. Comp_Shield.UpdateHeatPusher shared Def mutation guard
            var tShield = AccessTools.TypeByName("TabulaRasa.Comp_Shield");
            if (tShield != null)
            {
                pShieldHeatComp = AccessTools.Property(tShield, "HeatComp");
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tShield, "UpdateHeatPusher"),
                    me,
                    prefix: nameof(PreShieldUpdateHeat),
                    label: "Wave3B TabulaRasa Comp_Shield.UpdateHeatPusher");
            }

            // 15d. Comp_PawnSpawner & Plant_GrownBuilding multifaction Faction.OfPlayer push
            var tSpawner = AccessTools.TypeByName("TabulaRasa.Comp_PawnSpawner");
            if (tSpawner != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tSpawner, "SpawnPawn"),
                    me,
                    prefix: nameof(PreCompPushOwner),
                    finalizer: nameof(FinPopOwner),
                    label: "Wave3B TabulaRasa Comp_PawnSpawner.SpawnPawn");
            }

            var tPlant = AccessTools.TypeByName("TabulaRasa.Plant_GrownBuilding");
            if (tPlant != null)
            {
                Track2SMF.Patch(AccessTools.DeclaredMethod(tPlant, "Tick"), me, prefix: nameof(PreThingPushOwner), finalizer: nameof(FinPopOwner), label: "Wave3B TabulaRasa Plant_GrownBuilding.Tick");
                Track2SMF.Patch(AccessTools.DeclaredMethod(tPlant, "TickLong"), me, prefix: nameof(PreThingPushOwner), finalizer: nameof(FinPopOwner), label: "Wave3B TabulaRasa Plant_GrownBuilding.TickLong");
            }

            Track2SMF.RegisterReset(() => ClonedHeatPropComps.Clear());
        }

        private static bool PreSlotLoadable(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var pawn = fSlotPawn?.GetValue(__instance) as Pawn;
            var thing = fSlotThing?.GetValue(__instance) as Thing;
            if (pawn == null || thing == null) return true;
            SyncSlotLoadableOrder(pawn, thing);
            return false;
        }
        private static void SyncSlotLoadableOrder(Pawn pawn, Thing clickedThing)
        {
            if (pawn == null || pawn.Destroyed || clickedThing == null || clickedThing.Destroyed || mSlotLambda == null) return;
            var closure = Activator.CreateInstance(mSlotLambda.DeclaringType);
            fSlotPawn?.SetValue(closure, pawn);
            fSlotThing?.SetValue(closure, clickedThing);
            mSlotLambda.Invoke(closure, null);
        }

        private static Map ResolveGroupMap(PawnGroupMakerParms parms)
        {
            if (!MP.IsInMultiplayer) return Find.CurrentMap;
            if (parms != null && parms.tile.Valid)
            {
                var mp = Find.WorldObjects?.MapParentAt(parms.tile);
                if (mp?.Map != null) return mp.Map;
            }
            return Track2SMF.DeterministicPlayerHomeMap();
        }

        private static IEnumerable<CodeInstruction> TranspileGroupMakerMap(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MGetCurrentMap != null && ci.Calls(MGetCurrentMap))
                {
                    var ld = new CodeInstruction(OpCodes.Ldarg_1);
                    ld.labels.AddRange(ci.labels);
                    ld.blocks.AddRange(ci.blocks);
                    yield return ld;
                    yield return new CodeInstruction(OpCodes.Call, MResolveGroupMap);
                    continue;
                }
                yield return ci;
            }
        }

        private static void PreShieldUpdateHeat(ThingComp __instance)
        {
            if (!MP.IsInMultiplayer || __instance?.parent == null || pShieldHeatComp == null || MMemberwiseClone == null) return;
            var hc = pShieldHeatComp.GetValue(__instance, null) as CompHeatPusher;
            if (hc == null || hc.props == null) return;
            int id = __instance.parent.thingIDNumber;
            if (ClonedHeatPropComps.Add(id))
            {
                var cloned = MMemberwiseClone.Invoke(hc.props, null) as CompProperties;
                if (cloned != null) hc.props = cloned;
            }
        }

        private static void PreCompPushOwner(ThingComp __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!FullCust3.NeedsRealPlayerOverride() || __instance?.parent == null) return;
            var f = Track2SMF.IsRealPlayerFaction(__instance.parent.Faction)
                ? __instance.parent.Faction
                : (Track2SMF.IsRealPlayerFaction(__instance.parent.Map?.ParentFaction) ? __instance.parent.Map.ParentFaction : FullCust3.LowestRealPlayer());
            if (f != null) { var m = __instance.parent.Map; FullCust3.Push(m, f); __state = (true, m); }
        }

        private static void PreThingPushOwner(Thing __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!FullCust3.NeedsRealPlayerOverride() || __instance == null) return;
            var f = Track2SMF.IsRealPlayerFaction(__instance.Faction)
                ? __instance.Faction
                : (Track2SMF.IsRealPlayerFaction(__instance.Map?.ParentFaction) ? __instance.Map.ParentFaction : FullCust3.LowestRealPlayer());
            if (f != null) { var m = __instance.Map; FullCust3.Push(m, f); __state = (true, m); }
        }

        private static void FinPopOwner((bool pushed, Map map) __state)
        {
            if (__state.pushed) FullCust3.Pop(__state.map);
        }
    }

    // -------------------------------------------------------------------------
    // 16. vanillaexpanded.vgeneticse — ArchotechCountdown deterministic tick + scribe, UI Rand, Ability Charge/Pounce inline LongEvent
    // -------------------------------------------------------------------------
    [MpCompatFor("vanillaexpanded.vgeneticse")]
    internal class FieldV2Wave3bVgeFixes
    {
        private static FieldInfo fCountdownTimeLeft, fCountdownWomb;
        private static MethodInfo mCountdownEnded;
        private static int pendingArchoWombId = -1;

        public FieldV2Wave3bVgeFixes(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bVgeFixes);

            var tCountdown = AccessTools.TypeByName("GeneticRim.ArchotechCountdown");
            var tRootPatch = AccessTools.TypeByName("GeneticRim.Root_Play_Update_Patch");
            if (tCountdown != null && tRootPatch != null)
            {
                fCountdownTimeLeft = AccessTools.Field(tCountdown, "timeLeft");
                fCountdownWomb = AccessTools.Field(tCountdown, "womb");
                mCountdownEnded = AccessTools.DeclaredMethod(tCountdown, "CountdownEnded", Type.EmptyTypes);

                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tRootPatch, "TickCountDown"),
                    me,
                    prefix: nameof(PreSkipFrameCountdown),
                    label: "Wave3B VGE Root_Play_Update_Patch.TickCountDown");

                Track2SMF.Patch(
                    AccessTools.Method(typeof(World), nameof(World.WorldTick)),
                    me,
                    postfix: nameof(PostWorldTickCountdown),
                    label: "Wave3B VGE deterministic ArchotechCountdown tick");

                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(typeof(Game), "ExposeSmallComponents"),
                    me,
                    postfix: nameof(PostGameExposeSmallComponents),
                    label: "Wave3B VGE ArchotechCountdown Game.ExposeSmallComponents");

                Track2SMF.RegisterReset(() =>
                {
                    pendingArchoWombId = -1;
                    fCountdownTimeLeft?.SetValue(null, -1000f);
                    fCountdownWomb?.SetValue(null, null);
                });

                Track2SMF.RegisterFinalize(FinalizePendingArchoWomb);
            }

            Track2SMF.PatchPushPopRandMp(AccessTools.Method("GeneticRim.Window_DesignateGrowthCell:RandomizeAll"), "Wave3B VGE Window_DesignateGrowthCell.RandomizeAll");
            Track2SMF.PatchPushPopRandMp(AccessTools.Method("GeneticRim.Command_SetParagonList:ProcessInput"), "Wave3B VGE Command_SetParagonList.ProcessInput");

            var tCharge = AccessTools.TypeByName("GeneticRim.Ability_Charge");
            var tPounce = AccessTools.TypeByName("GeneticRim.Ability_Pounce");
            var mCharge = tCharge != null ? AccessTools.DeclaredMethod(tCharge, "Cast", new[] { typeof(LocalTargetInfo) }) : null;
            var mPounce = tPounce != null ? AccessTools.DeclaredMethod(tPounce, "Cast", new[] { typeof(LocalTargetInfo) }) : null;
            Track2SMF.Patch(mCharge, me, transpiler: nameof(TranspileInline), label: "Wave3B VGE Ability_Charge.Cast");
            Track2SMF.Patch(mPounce, me, transpiler: nameof(TranspileInline), label: "Wave3B VGE Ability_Pounce.Cast");
        }

        private static bool PreSkipFrameCountdown() => !MP.IsInMultiplayer;

        private static void PostGameExposeSmallComponents()
        {
            if (!MP.IsInMultiplayer || fCountdownTimeLeft == null || fCountdownWomb == null) return;
            if (Scribe.mode != LoadSaveMode.Saving && Scribe.mode != LoadSaveMode.LoadingVars) return;
            if (Scribe.mode == LoadSaveMode.LoadingVars && Scribe.loader?.curXmlParent?["mpCompat_vge_archoTimeLeft"] == null)
                return;

            float left = (float)fCountdownTimeLeft.GetValue(null);
            int wombId = (fCountdownWomb.GetValue(null) is Thing wt && !wt.Destroyed) ? wt.thingIDNumber : -1;

            Scribe_Values.Look(ref left, "mpCompat_vge_archoTimeLeft", -1000f, forceSave: true);
            Scribe_Values.Look(ref wombId, "mpCompat_vge_archoWombId", -1, forceSave: true);

            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                fCountdownTimeLeft.SetValue(null, left);
                pendingArchoWombId = wombId;
                if (wombId < 0) fCountdownWomb.SetValue(null, null);
            }
        }

        private static void FinalizePendingArchoWomb()
        {
            if (pendingArchoWombId < 0 || fCountdownWomb == null) return;
            int id = pendingArchoWombId;
            pendingArchoWombId = -1;
            if (!MP.IsInMultiplayer) return;

            Thing found = null;
            var maps = Find.Maps;
            if (maps != null)
            {
                for (int m = 0; m < maps.Count && found == null; m++)
                {
                    var all = maps[m]?.listerThings?.AllThings;
                    if (all == null) continue;
                    for (int i = 0; i < all.Count; i++)
                    {
                        var t = all[i];
                        if (t != null && t.thingIDNumber == id && fCountdownWomb.FieldType.IsInstanceOfType(t))
                        {
                            found = t;
                            break;
                        }
                    }
                }
            }

            fCountdownWomb.SetValue(null, found);
            if (found == null)
                fCountdownTimeLeft?.SetValue(null, -1000f);
        }

        private static void PostWorldTickCountdown()
        {
            if (!MP.IsInMultiplayer || fCountdownTimeLeft == null || fCountdownWomb == null || mCountdownEnded == null) return;
            float left = (float)fCountdownTimeLeft.GetValue(null);
            if (left <= 0f) return;
            left -= 1f / 60f;
            fCountdownTimeLeft.SetValue(null, left);
            if (left <= 0f)
            {
                var wb = fCountdownWomb.GetValue(null) as Building;
                if (wb == null || wb.Destroyed)
                {
                    fCountdownTimeLeft.SetValue(null, -1000f);
                    fCountdownWomb.SetValue(null, null);
                    return;
                }
                bool pushed = false;
                Map pushMap = wb.Map;
                Faction fac = (wb.Faction != null && Track2SMF.IsRealPlayerFaction(wb.Faction))
                    ? wb.Faction
                    : (FullCust3.NeedsRealPlayerOverride() ? FullCust3.LowestRealPlayerIfSpectator(Faction.OfPlayer) : null);
                if (fac != null)
                {
                    FullCust3.Push(pushMap, fac);
                    pushed = true;
                }
                try
                {
                    mCountdownEnded.Invoke(null, null);
                }
                finally
                {
                    if (pushed) FullCust3.Pop(pushMap);
                }
            }
        }

        private static IEnumerable<CodeInstruction> TranspileInline(IEnumerable<CodeInstruction> instructions)
            => Wave3aUtil.TranspileInlineQueueLongEvent(instructions);
    }

    // -------------------------------------------------------------------------
    // 17. dubwise.rimatomics — ITab_FuelStorage, Command_SetCamoMode All, Designator_RemovePipe SW,
    //     NuclearStrike inline LongEvent, Building_PoppedCore UnityRand, fastResearch guard
    // -------------------------------------------------------------------------
    [MpCompatFor("dubwise.rimatomics")]
    internal class FieldV2Wave3bRimatomics
    {
        private static readonly FieldInfo FFastResearch = AccessTools.Field(typeof(DebugSettings), nameof(DebugSettings.fastResearch));
        private static readonly MethodInfo MGetFastResearchSafe = AccessTools.Method(typeof(FieldV2Wave3bRimatomics), nameof(GetFastResearchSafe));

        private static Type tIFuelFilter, tICamoSelect, tMapCompRimatomics, tDesigRemovePipe;
        private static PropertyInfo pFuelLifeFilter;
        private static FieldInfo fCamoDispItem, fCamoDispThis, fCmdCamoParent, fMapCamoMode, fDesigRemovalMode;
        private static MethodInfo mICamoSetMode;

        public FieldV2Wave3bRimatomics(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bRimatomics);
            MP.RegisterSyncMethod(me, nameof(SyncFuelLifeFilter));
            MP.RegisterSyncMethod(me, nameof(SyncSetAllCamoMode));

            // 17a. ITab_FuelStorage.FuelLifeFilter
            tIFuelFilter = AccessTools.TypeByName("Rimatomics.IFuelFilter");
            var tFuelTab = AccessTools.TypeByName("Rimatomics.ITab_FuelStorage");
            if (tIFuelFilter != null && tFuelTab != null)
            {
                pFuelLifeFilter = AccessTools.Property(tIFuelFilter, "FuelLifeFilter");
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tFuelTab, "FuelLifeFilter"),
                    me,
                    prefix: nameof(PreFuelLifeFilter),
                    postfix: nameof(PostFuelLifeFilter),
                    label: "Wave3B Rimatomics ITab_FuelStorage.FuelLifeFilter");
            }

            // 17b. Command_SetCamoMode "All" branch (lambda 1)
            tICamoSelect = AccessTools.TypeByName("Rimatomics.ICamoSelect");
            tMapCompRimatomics = AccessTools.TypeByName("Rimatomics.MapComponent_Rimatomics");
            var tCmdCamo = AccessTools.TypeByName("Rimatomics.Command_SetCamoMode");
            if (tCmdCamo != null && tICamoSelect != null)
            {
                fCmdCamoParent = AccessTools.Field(tCmdCamo, "parent");
                mICamoSetMode = AccessTools.Method(tICamoSelect, "SetMode", new[] { typeof(string) });
                if (tMapCompRimatomics != null) fMapCamoMode = AccessTools.Field(tMapCompRimatomics, "MapCamoMode");

                var mAll = MpMethodUtil.GetLambda(tCmdCamo, "ProcessInput", lambdaOrdinal: 1);
                if (mAll != null)
                {
                    fCamoDispItem = AccessTools.Field(mAll.DeclaringType, "item");
                    fCamoDispThis = AccessTools.Field(mAll.DeclaringType, "<>4__this");
                    Track2SMF.Patch(mAll, me, prefix: nameof(PreCamoAll), label: "Wave3B Rimatomics Command_SetCamoMode All");
                }
            }

            // 17c. Designator_RemovePipe SyncWorker (with bool hasValue sentinel)
            tDesigRemovePipe = AccessTools.TypeByName("Rimatomics.Designator_RemovePipe");
            if (tDesigRemovePipe != null)
            {
                fDesigRemovalMode = AccessTools.Field(tDesigRemovePipe, "RemovalMode");
                if (fDesigRemovalMode != null)
                    MP.RegisterSyncWorker<Designator>(SyncDesignatorRemovePipe, tDesigRemovePipe, shouldConstruct: true);
            }

            // 17d. NuclearStrike.StartStrike inline QueueLongEvent
            var tNuke = AccessTools.TypeByName("Rimatomics.NuclearStrike");
            if (tNuke != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tNuke, "StartStrike"),
                    me,
                    transpiler: nameof(TranspileInline),
                    label: "Wave3B Rimatomics NuclearStrike.StartStrike");
            }

            // 17e. Building_PoppedCore.Tick UnityEngine.Random
            var mPoppedTick = AccessTools.Method("Rimatomics.Building_PoppedCore:Tick");
            if (mPoppedTick != null)
                PatchingUtilities.PatchUnityRand(mPoppedTick, patchPushPop: false);

            // 17f. GameComp_RimatomicsResearch.ResearchPerformed fastResearch guard
            var tResComp = AccessTools.TypeByName("Rimatomics.GameComp_RimatomicsResearch");
            if (tResComp != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tResComp, "ResearchPerformed"),
                    me,
                    transpiler: nameof(TranspileNoFastResearch),
                    label: "Wave3B Rimatomics ResearchPerformed fastResearch");
            }
        }

        private static void PreFuelLifeFilter(object __2, out FloatRange __state)
        {
            __state = default;
            if (!Wave3aUtil.InMpUi() || __2 == null || pFuelLifeFilter == null) return;
            __state = (FloatRange)pFuelLifeFilter.GetValue(__2, null);
        }

        private static void PostFuelLifeFilter(object __2, FloatRange __state)
        {
            if (!Wave3aUtil.InMpUi() || __2 == null || pFuelLifeFilter == null) return;
            var cur = (FloatRange)pFuelLifeFilter.GetValue(__2, null);
            if (Mathf.Abs(cur.min - __state.min) <= 0.0001f && Mathf.Abs(cur.max - __state.max) <= 0.0001f) return;
            pFuelLifeFilter.SetValue(__2, __state, null);
            if (__2 is Thing th)
                SyncFuelLifeFilter(th, cur.min, cur.max);
        }

        private static void SyncFuelLifeFilter(Thing thing, float min, float max)
        {
            if (thing == null || thing.Destroyed || pFuelLifeFilter == null || !tIFuelFilter.IsInstanceOfType(thing)) return;
            pFuelLifeFilter.SetValue(thing, new FloatRange(min, max), null);
        }

        private static bool PreCamoAll(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var mode = fCamoDispItem?.GetValue(__instance) as string;
            var cmd = fCamoDispThis?.GetValue(__instance);
            var parent = cmd != null ? fCmdCamoParent?.GetValue(cmd) as Thing : null;
            if (mode == null || parent?.Map == null) return true;
            SoundDefOf.Click.PlayOneShotOnCamera();
            SyncSetAllCamoMode(parent.Map, mode);
            return false;
        }

        private static void SyncSetAllCamoMode(Map map, string mode)
        {
            if (map == null || mode == null || tICamoSelect == null || mICamoSetMode == null) return;
            var buildings = map.listerBuildings?.allBuildingsColonist;
            if (buildings != null)
            {
                for (int i = 0; i < buildings.Count; i++)
                    if (tICamoSelect.IsInstanceOfType(buildings[i]))
                        mICamoSetMode.Invoke(buildings[i], new object[] { mode });
            }
            if (tMapCompRimatomics != null && fMapCamoMode != null)
            {
                var mc = map.GetComponent(tMapCompRimatomics);
                if (mc != null) fMapCamoMode.SetValue(mc, mode);
            }
        }

        private static void SyncDesignatorRemovePipe(SyncWorker sync, ref Designator desig)
        {
            if (sync.isWriting)
            {
                bool hasValue = desig != null;
                sync.Write(hasValue);
                if (hasValue)
                    sync.Write(Convert.ToInt32(fDesigRemovalMode.GetValue(desig)));
            }
            else
            {
                bool hasValue = sync.Read<bool>();
                if (!hasValue) { desig = null; return; }
                int mode = sync.Read<int>();
                if (desig == null) desig = (Designator)Activator.CreateInstance(tDesigRemovePipe);
                fDesigRemovalMode.SetValue(desig, Enum.ToObject(fDesigRemovalMode.FieldType, mode));
            }
        }

        private static IEnumerable<CodeInstruction> TranspileInline(IEnumerable<CodeInstruction> instructions)
            => Wave3aUtil.TranspileInlineQueueLongEvent(instructions);

        private static bool GetFastResearchSafe() => !MP.IsInMultiplayer && DebugSettings.fastResearch;

        private static IEnumerable<CodeInstruction> TranspileNoFastResearch(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (FFastResearch != null && ci.opcode == OpCodes.Ldsfld && ReferenceEquals(ci.operand, FFastResearch))
                {
                    var repl = new CodeInstruction(OpCodes.Call, MGetFastResearchSafe);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                    continue;
                }
                yield return ci;
            }
        }
    }

    // -------------------------------------------------------------------------
    // 18. hlx.ultratechalteredcarbon — ONLY gaps NOT covered by Source_Referenced/AlteredCarbon.cs!
    // -------------------------------------------------------------------------
    [MpCompatFor("hlx.ultratechalteredcarbon")]
    internal class FieldV2Wave3bAlteredCarbon
    {
        private static readonly FieldInfo FFastCrafting = AccessTools.Field(typeof(DebugSettings), nameof(DebugSettings.fastCrafting));
        private static readonly MethodInfo MFastCraftingSafe = AccessTools.Method(typeof(FieldV2Wave3bAlteredCarbon), nameof(GetFastCraftingSafe));
        private static readonly MethodInfo MSelectorSelect = AccessTools.Method(typeof(Selector), nameof(Selector.Select), new[] { typeof(object), typeof(bool), typeof(bool) });
        private static readonly MethodInfo MSelectOwnerSafe = AccessTools.Method(typeof(FieldV2Wave3bAlteredCarbon), nameof(SelectOwnerSafe));

        private static FieldInfo fGestatorCorpse;
        private static MethodInfo mGestatorCancel;
        private static FieldInfo fEdCancelRecipe, fEdCancelThis, fEdWipeThis, fEdWipeTarget, fEdDupThis, fEdDupTarget;
        private static MethodInfo mEdCanAdd, mEdResetBio, mEdUnbound, mEdWipe, mEdDup;
        private static FieldInfo fTabStackThis, fTabStackStack;
        private static PropertyInfo pTabCompCache;
        private static FieldInfo fCacheInner;
        private static Type tCompCache, tHediffStack;
        private static MethodInfo mStackDevDupStack, mStackDevDupPawn;
        private static FieldInfo fSleeveCustKind;
        private static FieldInfo fNeuralAllowedAreas;

        public FieldV2Wave3bAlteredCarbon(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bAlteredCarbon);

            MP.RegisterSyncMethod(me, nameof(SyncGestatorCancelRepurpose));
            MP.RegisterSyncMethod(me, nameof(SyncNeuralEditorCancelBills));
            MP.RegisterSyncMethod(me, nameof(SyncNeuralEditorAddBill));
            MP.RegisterSyncMethod(me, nameof(SyncDropCachedStack));
            MP.RegisterSyncMethod(me, nameof(SyncNeuralStackDevDup)).SetDebugOnly();

            // 18a. Building_SleeveCasket.GetInspectString: protect shared def.building.bed_humanlike from UI mutation
            var tCasket = AccessTools.TypeByName("AlteredCarbon.Building_SleeveCasket");
            if (tCasket != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tCasket, "GetInspectString"),
                    me,
                    prefix: nameof(PreCasketInspect),
                    finalizer: nameof(FinCasketInspect),
                    label: "Wave3B AC Building_SleeveCasket.GetInspectString bed_humanlike guard");
            }

            // 18b. Building_SleeveGestator CancelRepurposingCorpse lambda (clears corpseToRepurpose!)
            var tGestator = AccessTools.TypeByName("AlteredCarbon.Building_SleeveGestator");
            if (tGestator != null)
            {
                fGestatorCorpse = AccessTools.Field(tGestator, "corpseToRepurpose");
                mGestatorCancel = AccessTools.DeclaredMethod(tGestator, "OrderToCancel", Type.EmptyTypes);
                var mCancelRepurp = MpMethodUtil.GetLambda(tGestator, "GetGizmos", lambdaOrdinal: 0);
                Track2SMF.Patch(mCancelRepurp, me, prefix: nameof(PreGestatorCancelRepurpose), label: "Wave3B AC Gestator CancelRepurpose");
            }

            // 18c. Building_NeuralConnector.TryAcceptPawn Find.Selector.Select guard
            var tConn = AccessTools.TypeByName("AlteredCarbon.Building_NeuralConnector");
            if (tConn != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tConn, "TryAcceptPawn"),
                    me,
                    transpiler: nameof(TranspileSelectorSelectSafe),
                    label: "Wave3B AC NeuralConnector.TryAcceptPawn Selector guard");
            }

            // 18d. Building_NeuralEditor unsynced bill add/cancel lambdas
            var tEditor = AccessTools.TypeByName("AlteredCarbon.Building_NeuralEditor");
            if (tEditor != null)
            {
                mEdCanAdd = AccessTools.DeclaredMethod(tEditor, "CanAddOperationOn", new[] { typeof(Thing) });
                mEdResetBio = AccessTools.DeclaredMethod(tEditor, "InstallResetBiocodingBill", new[] { typeof(LocalTargetInfo) });
                mEdUnbound = AccessTools.DeclaredMethod(tEditor, "InstallUnboundPersonaBill", new[] { typeof(LocalTargetInfo) });
                mEdWipe = MpMethodUtil.GetLambda(tEditor, "InstallWipeStackBill", lambdaOrdinal: 0);
                mEdDup = MpMethodUtil.GetLambda(tEditor, "InstallDuplicateStackBill", lambdaOrdinal: 0);

                Track2SMF.Patch(mEdResetBio, me, prefix: nameof(PreEdResetBio), label: "Wave3B AC NeuralEditor ResetBiocoding");
                Track2SMF.Patch(mEdUnbound, me, prefix: nameof(PreEdUnbound), label: "Wave3B AC NeuralEditor UnboundPersona");

                if (mEdWipe != null)
                {
                    fEdWipeThis = AccessTools.Field(mEdWipe.DeclaringType, "<>4__this");
                    fEdWipeTarget = AccessTools.Field(mEdWipe.DeclaringType, "x");
                    Track2SMF.Patch(mEdWipe, me, prefix: nameof(PreEdWipe), label: "Wave3B AC NeuralEditor WipeStack");
                }
                if (mEdDup != null)
                {
                    fEdDupThis = AccessTools.Field(mEdDup.DeclaringType, "<>4__this");
                    fEdDupTarget = AccessTools.Field(mEdDup.DeclaringType, "x");
                    Track2SMF.Patch(mEdDup, me, prefix: nameof(PreEdDup), label: "Wave3B AC NeuralEditor DupStack");
                }

                var mCancelGiz = MpMethodUtil.GetLambda(tEditor, "GetCancelGizmo", parentArgs: new[] { typeof(string), typeof(string), typeof(RecipeDef) }, lambdaOrdinal: 1);
                if (mCancelGiz != null)
                {
                    fEdCancelRecipe = AccessTools.Field(mCancelGiz.DeclaringType, "recipe");
                    fEdCancelThis = AccessTools.Field(mCancelGiz.DeclaringType, "<>4__this");
                    Track2SMF.Patch(mCancelGiz, me, prefix: nameof(PreEdCancelBills), label: "Wave3B AC NeuralEditor CancelBills");
                }
            }

            // 18e. ITab_StackStorageContents Eject stack lambda
            var tStackTab = AccessTools.TypeByName("AlteredCarbon.ITab_StackStorageContents");
            tCompCache = AccessTools.TypeByName("AlteredCarbon.CompNeuralCache");
            if (tStackTab != null && tCompCache != null)
            {
                pTabCompCache = AccessTools.Property(tStackTab, "CompNeuralCache");
                fCacheInner = AccessTools.Field(tCompCache, "innerContainer");
                var mEjectStack = MpMethodUtil.GetLambda(tStackTab, "DrawThingRow", lambdaOrdinal: 0);
                if (mEjectStack != null)
                {
                    fTabStackThis = AccessTools.Field(mEjectStack.DeclaringType, "<>4__this");
                    fTabStackStack = AccessTools.Field(mEjectStack.DeclaringType, "neuralStack");
                    Track2SMF.Patch(mEjectStack, me, prefix: nameof(PreDropCachedStack), label: "Wave3B AC ITab_StackStorageContents Eject");
                }
            }

            // 18f. Hediff_NeuralStack DEV duplicate gizmos
            tHediffStack = AccessTools.TypeByName("AlteredCarbon.Hediff_NeuralStack");
            if (tHediffStack != null)
            {
                mStackDevDupStack = MpMethodUtil.GetLambda(tHediffStack, "GetGizmos", lambdaOrdinal: 1);
                mStackDevDupPawn = MpMethodUtil.GetLambda(tHediffStack, "GetGizmos", lambdaOrdinal: 2);
                Track2SMF.Patch(mStackDevDupStack, me, prefix: nameof(PreDevDupStack), label: "Wave3B AC Hediff_NeuralStack DevDupStack");
                Track2SMF.Patch(mStackDevDupPawn, me, prefix: nameof(PreDevDupPawn), label: "Wave3B AC Hediff_NeuralStack DevDupPawn");
            }

            // 18g. Window_SleeveCustomization Init PushPopRand + protect shared PawnKindDef.race
            var tSleeveWin = AccessTools.TypeByName("AlteredCarbon.Window_SleeveCustomization");
            if (tSleeveWin != null)
            {
                fSleeveCustKind = AccessTools.Field(tSleeveWin, "currentPawnKindDef");
                Track2SMF.PatchPushPopRandMp(AccessTools.DeclaredMethod(tSleeveWin, "Init"), "Wave3B AC Window_SleeveCustomization.Init");
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tSleeveWin, "DoWindowContents", new[] { typeof(Rect) }),
                    me,
                    prefix: nameof(PreSleeveWinProtectRace),
                    finalizer: nameof(FinSleeveWinProtectRace),
                    label: "Wave3B AC Window_SleeveCustomization protect PawnKindDef.race");
            }
            var tPartPicker = AccessTools.TypeByName("AlteredCarbon.Window_BodyPartPicker");
            if (tPartPicker != null && tSleeveWin != null)
            {
                Track2SMF.PatchPushPopRandMp(
                    AccessTools.Constructor(tPartPicker, new[] { typeof(Pawn), tSleeveWin }),
                    "Wave3B AC Window_BodyPartPicker..ctor");
            }

            // 18h. NeuralData.ExposeData snapshot/restore allowedAreas on Saving
            var tNeuralData = AccessTools.TypeByName("AlteredCarbon.NeuralData");
            if (tNeuralData != null)
            {
                fNeuralAllowedAreas = AccessTools.Field(tNeuralData, "allowedAreas");
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tNeuralData, "ExposeData"),
                    me,
                    prefix: nameof(PreNeuralExpose),
                    finalizer: nameof(FinNeuralExpose),
                    prefixPriority: Priority.First,
                    label: "Wave3B AC NeuralData.ExposeData allowedAreas snapshot");
            }

            // 18i. JobDriver_DoBill_MakeNewToils_Patch ignore DebugSettings.fastCrafting in MP
            var tDoBillPatch = AccessTools.TypeByName("AlteredCarbon.JobDriver_DoBill_MakeNewToils_Patch");
            if (tDoBillPatch != null)
            {
                var mWorkTick = MpMethodUtil.GetLambda(tDoBillPatch, "DoRecipeWorkFixed", lambdaOrdinal: 1);
                Track2SMF.Patch(mWorkTick, me, transpiler: nameof(TranspileNoFastCrafting), label: "Wave3B AC DoRecipeWorkFixed fastCrafting");
            }
        }

        private static void PreCasketInspect(Building __instance, out bool? __state)
        {
            __state = (MP.IsInMultiplayer && __instance?.def?.building != null) ? __instance.def.building.bed_humanlike : (bool?)null;
        }
        private static void FinCasketInspect(Building __instance, bool? __state)
        {
            if (__state.HasValue && __instance?.def?.building != null)
                __instance.def.building.bed_humanlike = __state.Value;
        }

        private static bool PreGestatorCancelRepurpose(Building __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncGestatorCancelRepurpose(__instance);
            return false;
        }
        private static void SyncGestatorCancelRepurpose(Building b)
        {
            if (b == null || b.Destroyed) return;
            mGestatorCancel?.Invoke(b, null);
            fGestatorCorpse?.SetValue(b, null);
        }

        private static void SelectOwnerSafe(Selector selector, object obj, bool playSound, bool forceDesignatorDeselect)
        {
            if (MP.IsInMultiplayer)
            {
                if (obj is Thing th && (th.Faction != MP.RealPlayerFaction || th.Map != Find.CurrentMap))
                    return;
            }
            selector?.Select(obj, playSound, forceDesignatorDeselect);
        }

        private static IEnumerable<CodeInstruction> TranspileSelectorSelectSafe(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MSelectorSelect != null && ci.Calls(MSelectorSelect))
                {
                    var repl = new CodeInstruction(OpCodes.Call, MSelectOwnerSafe);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                    continue;
                }
                yield return ci;
            }
        }

        private static bool PreEdResetBio(Building __instance, LocalTargetInfo __0) => HandleEdBill(__instance, __0.Thing, 0);
        private static bool PreEdUnbound(Building __instance, LocalTargetInfo __0) => HandleEdBill(__instance, __0.Thing, 1);
        private static bool PreEdWipe(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var ed = fEdWipeThis?.GetValue(__instance) as Building;
            var targ = (LocalTargetInfo)(fEdWipeTarget?.GetValue(__instance) ?? LocalTargetInfo.Invalid);
            return HandleEdBill(ed, targ.Thing, 2);
        }
        private static bool PreEdDup(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var ed = fEdDupThis?.GetValue(__instance) as Building;
            var targ = (LocalTargetInfo)(fEdDupTarget?.GetValue(__instance) ?? LocalTargetInfo.Invalid);
            return HandleEdBill(ed, targ.Thing, 3);
        }
        private static bool HandleEdBill(Building ed, Thing targ, int kind)
        {
            if (!Wave3aUtil.InMpUi() || ed == null || targ == null) return true;
            SyncNeuralEditorAddBill(ed, targ, kind);
            return false;
        }
        private static void SyncNeuralEditorAddBill(Building ed, Thing targ, int kind)
        {
            if (ed == null || ed.Destroyed || targ == null || targ.Destroyed) return;
            var lti = new LocalTargetInfo(targ);
            if (kind == 0) mEdResetBio?.Invoke(ed, new object[] { lti });
            else if (kind == 1) mEdUnbound?.Invoke(ed, new object[] { lti });
            else if (kind == 2 && mEdWipe != null)
            {
                if (mEdCanAdd != null && !(bool)mEdCanAdd.Invoke(ed, new object[] { targ })) return;
                var c = Activator.CreateInstance(mEdWipe.DeclaringType);
                fEdWipeThis?.SetValue(c, ed);
                fEdWipeTarget?.SetValue(c, lti);
                mEdWipe.Invoke(c, null);
            }
            else if (kind == 3 && mEdDup != null)
            {
                if (mEdCanAdd != null && !(bool)mEdCanAdd.Invoke(ed, new object[] { targ })) return;
                var c = Activator.CreateInstance(mEdDup.DeclaringType);
                fEdDupThis?.SetValue(c, ed);
                fEdDupTarget?.SetValue(c, lti);
                mEdDup.Invoke(c, null);
            }
        }

        private static bool PreEdCancelBills(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var ed = fEdCancelThis?.GetValue(__instance) as Building;
            var recipe = fEdCancelRecipe?.GetValue(__instance) as RecipeDef;
            if (ed == null || recipe == null) return true;
            SyncNeuralEditorCancelBills(ed, recipe);
            return false;
        }
        private static void SyncNeuralEditorCancelBills(Building ed, RecipeDef recipe)
        {
            if (ed is not IBillGiver giver || recipe == null || giver.BillStack == null) return;
            var toDel = giver.BillStack.Bills.Where(b => b?.recipe?.label == recipe.label).ToList();
            for (int i = 0; i < toDel.Count; i++)
                giver.BillStack.Delete(toDel[i]);
        }

        private static bool PreDropCachedStack(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var tab = fTabStackThis?.GetValue(__instance);
            var stack = fTabStackStack?.GetValue(__instance) as Thing;
            var cacheComp = tab != null ? pTabCompCache?.GetValue(tab, null) as ThingComp : null;
            if (cacheComp?.parent == null || stack == null) return true;
            SyncDropCachedStack(cacheComp.parent, stack.thingIDNumber);
            return false;
        }
        private static void SyncDropCachedStack(Thing cacheBuilding, int stackThingId)
        {
            if (cacheBuilding == null || cacheBuilding.Destroyed || tCompCache == null || fCacheInner == null) return;
            var comp = Wave3aUtil.FindCompOfType(cacheBuilding, tCompCache);
            var inner = comp != null ? fCacheInner.GetValue(comp) as ThingOwner : null;
            if (inner == null) return;
            for (int i = 0; i < inner.Count; i++)
            {
                if (inner[i] != null && inner[i].thingIDNumber == stackThingId)
                {
                    inner.TryDrop(inner[i], cacheBuilding.InteractionCell, cacheBuilding.Map, ThingPlaceMode.Near, out _);
                    return;
                }
            }
        }

        private static bool PreDevDupStack(Hediff __instance) => HandleDevDup(__instance, false);
        private static bool PreDevDupPawn(Hediff __instance) => HandleDevDup(__instance, true);
        private static bool HandleDevDup(Hediff h, bool dupPawn)
        {
            if (!Wave3aUtil.InMpUi() || h?.pawn == null) return true;
            SyncNeuralStackDevDup(h.pawn, h.loadID, dupPawn);
            return false;
        }
        private static void SyncNeuralStackDevDup(Pawn pawn, int hediffLoadId, bool dupPawn)
        {
            if (pawn == null || pawn.Destroyed) return;
            var hs = pawn.health?.hediffSet?.hediffs;
            if (hs == null) return;
            for (int i = 0; i < hs.Count; i++)
            {
                if (hs[i] != null && hs[i].loadID == hediffLoadId && tHediffStack.IsInstanceOfType(hs[i]))
                {
                    if (dupPawn) mStackDevDupPawn?.Invoke(hs[i], null);
                    else mStackDevDupStack?.Invoke(hs[i], null);
                    return;
                }
            }
        }

        private static void PreSleeveWinProtectRace(object __instance, out (PawnKindDef pk, ThingDef race) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance == null || fSleeveCustKind == null) return;
            if (fSleeveCustKind.GetValue(__instance) is PawnKindDef pk)
                __state = (pk, pk.race);
        }
        private static void FinSleeveWinProtectRace((PawnKindDef pk, ThingDef race) __state)
        {
            if (__state.pk != null && __state.race != null && __state.pk.race != __state.race)
                __state.pk.race = __state.race;
        }

        private static void PreNeuralExpose(object __instance, out List<DictionaryEntry> __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving || __instance == null || fNeuralAllowedAreas == null) return;
            if (fNeuralAllowedAreas.GetValue(__instance) is IDictionary dict)
                __state = Wave3aUtil.SnapshotDict(dict);
        }
        private static void FinNeuralExpose(object __instance, List<DictionaryEntry> __state)
        {
            if (__state == null || __instance == null || fNeuralAllowedAreas == null) return;
            if (fNeuralAllowedAreas.GetValue(__instance) is IDictionary dict)
                Wave3aUtil.RestoreDict(dict, __state);
        }

        private static bool GetFastCraftingSafe() => !MP.IsInMultiplayer && DebugSettings.fastCrafting;

        private static IEnumerable<CodeInstruction> TranspileNoFastCrafting(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (FFastCrafting != null && ci.opcode == OpCodes.Ldsfld && ReferenceEquals(ci.operand, FFastCrafting))
                {
                    var repl = new CodeInstruction(OpCodes.Call, MFastCraftingSafe);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                    continue;
                }
                yield return ci;
            }
        }
    }

    // -------------------------------------------------------------------------
    // 19. xmb.ancientthreat.mo — GameComponent_AAT.GameComponentTick Find.CurrentMap
    // -------------------------------------------------------------------------
    [MpCompatFor("xmb.ancientthreat.mo")]
    internal class FieldV2Wave3bAncientThreat
    {
        private static readonly MethodInfo MGetCurrentMap = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
        private static readonly MethodInfo MDetHomeMap = AccessTools.Method(typeof(FieldV2Wave3bAncientThreat), nameof(DeterministicHomeMap));

        public FieldV2Wave3bAncientThreat(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bAncientThreat);
            var tGc = AccessTools.TypeByName("AncientAmorphousThreat.GameComponent_AAT");
            if (tGc != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tGc, "GameComponentTick"),
                    me,
                    transpiler: nameof(TranspileDropCurrentMap),
                    label: "Wave3B AncientThreat GameComponent_AAT.GameComponentTick");
            }
        }

        private static Map DeterministicHomeMap()
            => MP.IsInMultiplayer ? Track2SMF.DeterministicPlayerHomeMap() : Find.CurrentMap;

        private static IEnumerable<CodeInstruction> TranspileDropCurrentMap(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MGetCurrentMap != null && ci.Calls(MGetCurrentMap))
                {
                    var repl = new CodeInstruction(OpCodes.Call, MDetHomeMap);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                    continue;
                }
                yield return ci;
            }
        }
    }

    // -------------------------------------------------------------------------
    // 20. rabiosus.vfautoparking — QueueParking, ParkingZone.ChooseDirection, Designator SyncWorkers, TaxiNetwork edits & ReverseArrival
    // -------------------------------------------------------------------------
    [MpCompatFor("rabiosus.vfautoparking")]
    internal class FieldV2Wave3bAutoParking
    {
        private static Type tCompParking, tParkingZone, tTaxiNet, tTaxiConn, tRunwayUse, tDesigDrawTaxi, tDesigPlaceMarker, tDesigRemoveMarkers;
        private static MethodInfo mQueueParking;
        private static FieldInfo fZoneDispDir, fZoneDispThis, fZoneFacing, fZoneOrdered;
        private static MethodInfo mTaxiEditConn, mTaxiCycleDir, mTaxiCut, mTaxiDeleteIn, mTaxiMovePoint, mTaxiSetMarker, mTaxiRemovePoint, mTaxiRemoveMarker, mTaxiMoveMarker, mTaxiMarkerAt;
        private static PropertyInfo pConnTerminal, pConnCell, pConnJoin, pTaxiSegments;
        private static FieldInfo fMarkerCell, fMarkerUse, fMarkerRevArr;
        private static FieldInfo fDrawStrokeMap, fDrawStart, fPlaceUse, fPlaceFacing, fPlacePressedMarker;
        private static MethodInfo mDrawEndpoint;
        private static ConstructorInfo cPlaceMarkerCtor, cRemoveMarkersCtor;

        private static object pendingRevMarker;
        private static bool pendingRevPrev;
        private static bool pendingRevActive;

        public FieldV2Wave3bAutoParking(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bAutoParking);

            MP.RegisterSyncMethod(me, nameof(SyncQueueParking));
            MP.RegisterSyncMethod(me, nameof(SyncParkingZoneDir));
            MP.RegisterSyncMethod(me, nameof(SyncTaxiEditConnection));
            MP.RegisterSyncMethod(me, nameof(SyncTaxiCycleDirection));
            MP.RegisterSyncMethod(me, nameof(SyncTaxiCut));
            MP.RegisterSyncMethod(me, nameof(SyncTaxiDeleteIn));
            MP.RegisterSyncMethod(me, nameof(SyncTaxiMovePoint));
            MP.RegisterSyncMethod(me, nameof(SyncTaxiSetMarker));
            MP.RegisterSyncMethod(me, nameof(SyncTaxiRemovePoint));
            MP.RegisterSyncMethod(me, nameof(SyncTaxiRemoveMarker));
            MP.RegisterSyncMethod(me, nameof(SyncTaxiMoveMarker));

            tCompParking = AccessTools.TypeByName("VehicleAutoParking.Core.CompParkingController");
            if (tCompParking != null)
            {
                mQueueParking = AccessTools.DeclaredMethod(tCompParking, "QueueParking", new[] { typeof(bool), typeof(bool) });
                Track2SMF.Patch(mQueueParking, me, prefix: nameof(PreQueueParking), label: "Wave3B AutoParking QueueParking");
            }

            tParkingZone = AccessTools.TypeByName("VehicleAutoParking.Core.ParkingZone");
            if (tParkingZone != null)
            {
                fZoneFacing = AccessTools.Field(tParkingZone, "facing");
                fZoneOrdered = AccessTools.Field(tParkingZone, "orderedCells");
                var mDir = MpMethodUtil.GetLambda(tParkingZone, "ChooseDirection", lambdaOrdinal: 0);
                if (mDir != null)
                {
                    fZoneDispDir = AccessTools.Field(mDir.DeclaringType, "direction");
                    fZoneDispThis = AccessTools.Field(mDir.DeclaringType, "<>4__this");
                    Track2SMF.Patch(mDir, me, prefix: nameof(PreZoneChooseDir), label: "Wave3B AutoParking ParkingZone.ChooseDirection");
                }
            }

            tTaxiNet = AccessTools.TypeByName("VehicleAutoParking.Core.TaxiNetwork");
            tTaxiConn = AccessTools.TypeByName("VehicleAutoParking.Core.TaxiConnection");
            tRunwayUse = AccessTools.TypeByName("VehicleAutoParking.Core.RunwayUse");
            var tRunwayMarker = AccessTools.TypeByName("VehicleAutoParking.Core.RunwayMarker");

            if (tTaxiNet != null)
            {
                pTaxiSegments = AccessTools.Property(tTaxiNet, "Segments");
                if (tTaxiConn != null)
                {
                    pConnTerminal = AccessTools.Property(tTaxiConn, "Terminal");
                    pConnCell = AccessTools.Property(tTaxiConn, "Cell");
                    pConnJoin = AccessTools.Property(tTaxiConn, "Join");
                }
                if (tRunwayMarker != null)
                {
                    fMarkerCell = AccessTools.Field(tRunwayMarker, "Cell");
                    fMarkerUse = AccessTools.Field(tRunwayMarker, "Use");
                    fMarkerRevArr = AccessTools.Field(tRunwayMarker, "ReverseArrival");
                }

                mTaxiEditConn = AccessTools.DeclaredMethod(tTaxiNet, "EditConnection");
                mTaxiCycleDir = AccessTools.DeclaredMethod(tTaxiNet, "CycleDirection");
                mTaxiCut = AccessTools.DeclaredMethod(tTaxiNet, "Cut");
                mTaxiDeleteIn = AccessTools.DeclaredMethod(tTaxiNet, "DeleteIn", new[] { typeof(CellRect) });
                mTaxiMovePoint = AccessTools.DeclaredMethod(tTaxiNet, "MovePoint", new[] { typeof(IntVec3), typeof(IntVec3) });
                mTaxiSetMarker = AccessTools.DeclaredMethod(tTaxiNet, "SetMarker");
                mTaxiRemovePoint = AccessTools.DeclaredMethod(tTaxiNet, "RemovePoint", new[] { typeof(IntVec3) });
                mTaxiRemoveMarker = AccessTools.DeclaredMethod(tTaxiNet, "RemoveMarker");
                mTaxiMoveMarker = AccessTools.DeclaredMethod(tTaxiNet, "MoveMarker");
                mTaxiMarkerAt = AccessTools.DeclaredMethod(tTaxiNet, "MarkerAt", new[] { typeof(IntVec3) });

                Track2SMF.Patch(mTaxiEditConn, me, prefix: nameof(PreTaxiEditConn), label: "Wave3B AutoParking TaxiNetwork.EditConnection");
                Track2SMF.Patch(mTaxiCycleDir, me, prefix: nameof(PreTaxiCycleDir), label: "Wave3B AutoParking TaxiNetwork.CycleDirection");
                Track2SMF.Patch(mTaxiCut, me, prefix: nameof(PreTaxiCut), label: "Wave3B AutoParking TaxiNetwork.Cut");
                Track2SMF.Patch(mTaxiDeleteIn, me, prefix: nameof(PreTaxiDeleteIn), label: "Wave3B AutoParking TaxiNetwork.DeleteIn");
                Track2SMF.Patch(mTaxiMovePoint, me, prefix: nameof(PreTaxiMovePoint), label: "Wave3B AutoParking TaxiNetwork.MovePoint");
                Track2SMF.Patch(mTaxiSetMarker, me, prefix: nameof(PreTaxiSetMarker), label: "Wave3B AutoParking TaxiNetwork.SetMarker");
                Track2SMF.Patch(mTaxiRemovePoint, me, prefix: nameof(PreTaxiRemovePoint), label: "Wave3B AutoParking TaxiNetwork.RemovePoint");
                Track2SMF.Patch(mTaxiRemoveMarker, me, prefix: nameof(PreTaxiRemoveMarker), label: "Wave3B AutoParking TaxiNetwork.RemoveMarker");
                Track2SMF.Patch(mTaxiMoveMarker, me, prefix: nameof(PreTaxiMoveMarker), label: "Wave3B AutoParking TaxiNetwork.MoveMarker");
            }

            tDesigDrawTaxi = AccessTools.TypeByName("VehicleAutoParking.Core.Designator_DrawTaxiLine");
            if (tDesigDrawTaxi != null)
            {
                fDrawStrokeMap = AccessTools.Field(tDesigDrawTaxi, "strokeMap");
                fDrawStart = AccessTools.Field(tDesigDrawTaxi, "start");
                mDrawEndpoint = AccessTools.DeclaredMethod(tDesigDrawTaxi, "Endpoint", new[] { typeof(IntVec3) });
                if (fDrawStrokeMap != null && fDrawStart != null)
                    MP.RegisterSyncWorker<Designator>(SyncDesignatorDrawTaxi, tDesigDrawTaxi, shouldConstruct: true);

                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tDesigDrawTaxi, "DesignateSingleCell", new[] { typeof(IntVec3) }),
                    me,
                    prefix: nameof(PreDrawTaxiSingleCell),
                    postfix: nameof(PostDrawTaxiSingleCell),
                    prefixPriority: Priority.First + 2,
                    label: "Wave3B AutoParking Designator_DrawTaxiLine.DesignateSingleCell");
                Track2SMF.Patch(
                    mDrawEndpoint,
                    me,
                    prefix: nameof(PreDrawTaxiEndpoint),
                    label: "Wave3B AutoParking Designator_DrawTaxiLine.Endpoint");
            }

            tDesigPlaceMarker = AccessTools.TypeByName("VehicleAutoParking.Core.Designator_PlaceRunwayMarker");
            if (tDesigPlaceMarker != null && tRunwayUse != null)
            {
                fPlaceUse = AccessTools.Field(tDesigPlaceMarker, "use");
                fPlaceFacing = AccessTools.Field(tDesigPlaceMarker, "facing");
                fPlacePressedMarker = AccessTools.Field(tDesigPlaceMarker, "pressedMarker");
                cPlaceMarkerCtor = AccessTools.Constructor(tDesigPlaceMarker, new[] { tRunwayUse });
                if (fPlaceUse != null && fPlaceFacing != null && cPlaceMarkerCtor != null)
                    MP.RegisterSyncWorker<Designator>(SyncDesignatorPlaceMarker, tDesigPlaceMarker, shouldConstruct: false);

                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tDesigPlaceMarker, "SelectedProcessInput", new[] { typeof(Event) }),
                    me,
                    prefix: nameof(PrePlaceMarkerInput),
                    finalizer: nameof(FinPlaceMarkerInput),
                    label: "Wave3B AutoParking Designator_PlaceRunwayMarker.SelectedProcessInput");
            }

            tDesigRemoveMarkers = AccessTools.TypeByName("VehicleAutoParking.Core.Designator_RemoveRunwayMarkers");
            if (tDesigRemoveMarkers != null)
            {
                cRemoveMarkersCtor = AccessTools.Constructor(tDesigRemoveMarkers, Type.EmptyTypes);
                if (cRemoveMarkersCtor != null)
                    MP.RegisterSyncWorker<Designator>(SyncDesignatorRemoveMarkers, tDesigRemoveMarkers, shouldConstruct: false);
            }

            Track2SMF.RegisterReset(() =>
            {
                pendingRevMarker = null;
                pendingRevPrev = false;
                pendingRevActive = false;
            });
        }

        private static void SyncDesignatorDrawTaxi(SyncWorker sync, ref Designator desig)
        {
            if (sync.isWriting)
            {
                bool hasValue = desig != null;
                sync.Write(hasValue);
                if (hasValue)
                {
                    sync.Write((IntVec3)fDrawStart.GetValue(desig));
                    sync.Write(fDrawStrokeMap.GetValue(desig) as Map);
                }
            }
            else
            {
                bool hasValue = sync.Read<bool>();
                if (!hasValue) { desig = null; return; }
                var startCell = sync.Read<IntVec3>();
                var strokeMap = sync.Read<Map>();
                if (desig == null) desig = (Designator)Activator.CreateInstance(tDesigDrawTaxi);
                fDrawStart.SetValue(desig, startCell);
                fDrawStrokeMap.SetValue(desig, strokeMap);
            }
        }

        private static void PreDrawTaxiSingleCell(Designator __instance, ref IntVec3 __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || fDrawStrokeMap == null || fDrawStart == null || mDrawEndpoint == null) return;
            var map = __instance.Map;
            if (!ReferenceEquals(fDrawStrokeMap.GetValue(__instance), map))
            {
                fDrawStart.SetValue(__instance, IntVec3.Invalid);
                fDrawStrokeMap.SetValue(__instance, null);
            }
            __0 = (IntVec3)mDrawEndpoint.Invoke(__instance, new object[] { __0 });
        }

        private static void PostDrawTaxiSingleCell(Designator __instance, IntVec3 __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || fDrawStrokeMap == null || fDrawStart == null) return;
            var map = __instance.Map;
            if (map != null && __0.InBounds(map))
            {
                fDrawStrokeMap.SetValue(__instance, map);
                fDrawStart.SetValue(__instance, __0);
            }
        }

        private static bool PreDrawTaxiEndpoint(IntVec3 __0, ref IntVec3 __result)
        {
            if (MP.IsInMultiplayer && MP.IsExecutingSyncCommand)
            {
                __result = __0;
                return false;
            }
            return true;
        }

        private static void SyncDesignatorPlaceMarker(SyncWorker sync, ref Designator desig)
        {
            if (sync.isWriting)
            {
                bool hasValue = desig != null;
                sync.Write(hasValue);
                if (hasValue)
                {
                    sync.Write(Convert.ToInt32(fPlaceUse.GetValue(desig)));
                    sync.Write((Rot4)fPlaceFacing.GetValue(desig));
                }
            }
            else
            {
                bool hasValue = sync.Read<bool>();
                if (!hasValue) { desig = null; return; }
                int useInt = sync.Read<int>();
                var fac = sync.Read<Rot4>();
                var useEnum = Enum.ToObject(tRunwayUse, useInt);
                if (desig == null) desig = (Designator)cPlaceMarkerCtor.Invoke(new object[] { useEnum });
                fPlaceFacing.SetValue(desig, fac);
            }
        }

        private static void PrePlaceMarkerInput(Designator __instance)
        {
            pendingRevActive = false;
            pendingRevMarker = null;
            if (!Wave3aUtil.InMpUi() || __instance == null || fPlacePressedMarker == null || mTaxiMarkerAt == null || fMarkerRevArr == null || fMarkerUse == null) return;
            if (fPlacePressedMarker.GetValue(__instance) != null) return;
            var net = __instance.Map?.GetComponent(tTaxiNet);
            if (net == null) return;
            var marker = mTaxiMarkerAt.Invoke(net, new object[] { Verse.UI.MouseCell() });
            if (marker == null || fMarkerUse.GetValue(marker)?.ToString() != "Both") return;
            pendingRevMarker = marker;
            pendingRevPrev = (bool)fMarkerRevArr.GetValue(marker);
            pendingRevActive = true;
        }

        private static void FinPlaceMarkerInput()
        {
            if (pendingRevActive && pendingRevMarker != null && fMarkerRevArr != null)
                fMarkerRevArr.SetValue(pendingRevMarker, pendingRevPrev);
            pendingRevActive = false;
            pendingRevMarker = null;
        }

        private static bool PreQueueParking(ThingComp __instance, bool __0, bool __1)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncQueueParking(__instance.parent, __0, __1);
            return false;
        }
        private static void SyncQueueParking(Thing vehicle, bool fromCaravan, bool unloadCargo)
        {
            if (vehicle == null || vehicle.Destroyed || mQueueParking == null) return;
            var comp = Wave3aUtil.FindCompOfType(vehicle, tCompParking);
            if (comp != null) mQueueParking.Invoke(comp, new object[] { fromCaravan, unloadCargo });
        }

        private static bool PreZoneChooseDir(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var zone = fZoneDispThis?.GetValue(__instance) as Zone;
            if (zone?.Map == null || fZoneDispDir == null) return true;
            var dir = (Rot4)fZoneDispDir.GetValue(__instance);
            SyncParkingZoneDir(zone.Map, zone.ID, dir);
            return false;
        }
        private static void SyncParkingZoneDir(Map map, int zoneId, Rot4 dir)
        {
            var zones = map?.zoneManager?.AllZones;
            if (zones == null) return;
            for (int i = 0; i < zones.Count; i++)
            {
                if (zones[i] != null && zones[i].ID == zoneId && tParkingZone.IsInstanceOfType(zones[i]))
                {
                    fZoneFacing?.SetValue(zones[i], dir);
                    fZoneOrdered?.SetValue(zones[i], null);
                    return;
                }
            }
        }

        private static bool PreTaxiEditConn(MapComponent __instance, object __0, bool __1, bool __2)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.map == null || __0 == null || pConnTerminal == null) return true;
            int term = Convert.ToInt32(pConnTerminal.GetValue(__0, null));
            var cell = (IntVec3)pConnCell.GetValue(__0, null);
            var join = (IntVec3)pConnJoin.GetValue(__0, null);
            SyncTaxiEditConnection(__instance.map, term, cell, join, __1, __2);
            return false;
        }
        private static void SyncTaxiEditConnection(Map map, int termInt, IntVec3 cell, IntVec3 join, bool toggle, bool reverse)
        {
            if (map == null || tTaxiNet == null || tTaxiConn == null || mTaxiEditConn == null) return;
            var net = map.GetComponent(tTaxiNet);
            if (net == null) return;
            var termType = pConnTerminal.PropertyType;
            var conn = Activator.CreateInstance(tTaxiConn, new object[] { Enum.ToObject(termType, termInt), cell, join });
            mTaxiEditConn.Invoke(net, new object[] { conn, toggle, reverse });
        }

        private static bool PreTaxiCycleDir(MapComponent __instance, object __0, bool __1)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.map == null || __0 == null || pTaxiSegments == null) return true;
            var segs = pTaxiSegments.GetValue(__instance, null) as IList;
            if (segs == null) return true;
            int idx = segs.IndexOf(__0);
            if (idx < 0) return false;
            SyncTaxiCycleDirection(__instance.map, idx, __1);
            return false;
        }
        private static void SyncTaxiCycleDirection(Map map, int segIdx, bool reverse)
        {
            if (map == null || tTaxiNet == null || mTaxiCycleDir == null || pTaxiSegments == null) return;
            var net = map.GetComponent(tTaxiNet);
            var segs = net != null ? pTaxiSegments.GetValue(net, null) as IList : null;
            if (segs != null && segIdx >= 0 && segIdx < segs.Count)
                mTaxiCycleDir.Invoke(net, new object[] { segs[segIdx], reverse });
        }

        private static bool PreTaxiCut(MapComponent __instance, object __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.map == null || __0 == null || pTaxiSegments == null) return true;
            var segs = pTaxiSegments.GetValue(__instance, null) as IList;
            if (segs == null) return true;
            int idx = segs.IndexOf(__0);
            if (idx < 0) return false;
            SyncTaxiCut(__instance.map, idx);
            return false;
        }
        private static void SyncTaxiCut(Map map, int segIdx)
        {
            if (map == null || tTaxiNet == null || mTaxiCut == null || pTaxiSegments == null) return;
            var net = map.GetComponent(tTaxiNet);
            var segs = net != null ? pTaxiSegments.GetValue(net, null) as IList : null;
            if (segs != null && segIdx >= 0 && segIdx < segs.Count)
                mTaxiCut.Invoke(net, new object[] { segs[segIdx] });
        }

        private static bool PreTaxiDeleteIn(MapComponent __instance, CellRect __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.map == null) return true;
            SyncTaxiDeleteIn(__instance.map, __0.minX, __0.minZ, __0.Width, __0.Height);
            return false;
        }
        private static void SyncTaxiDeleteIn(Map map, int minX, int minZ, int width, int height)
        {
            var net = map?.GetComponent(tTaxiNet);
            if (net != null) mTaxiDeleteIn?.Invoke(net, new object[] { new CellRect(minX, minZ, width, height) });
        }

        private static bool PreTaxiMovePoint(MapComponent __instance, IntVec3 __0, IntVec3 __1, ref bool __result)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.map == null) return true;
            SyncTaxiMovePoint(__instance.map, __0, __1);
            __result = true;
            return false;
        }
        private static void SyncTaxiMovePoint(Map map, IntVec3 from, IntVec3 to)
        {
            var net = map?.GetComponent(tTaxiNet);
            if (net != null) mTaxiMovePoint?.Invoke(net, new object[] { from, to });
        }

        private static bool PreTaxiSetMarker(MapComponent __instance, IntVec3 __0, Rot4 __1, object __2)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.map == null || __2 == null) return true;
            bool hasRev = false;
            bool newRev = false;
            if (pendingRevActive && pendingRevMarker != null && fMarkerRevArr != null)
            {
                bool curRev = (bool)fMarkerRevArr.GetValue(pendingRevMarker);
                if (curRev != pendingRevPrev)
                {
                    hasRev = true;
                    newRev = curRev;
                    fMarkerRevArr.SetValue(pendingRevMarker, pendingRevPrev);
                }
                pendingRevActive = false;
                pendingRevMarker = null;
            }
            SyncTaxiSetMarker(__instance.map, __0, __1, Convert.ToInt32(__2), hasRev, newRev);
            return false;
        }
        private static void SyncTaxiSetMarker(Map map, IntVec3 cell, Rot4 facing, int useInt, bool hasReverse, bool reverseArrival)
        {
            var net = map?.GetComponent(tTaxiNet);
            if (net == null || tRunwayUse == null) return;
            mTaxiSetMarker?.Invoke(net, new object[] { cell, facing, Enum.ToObject(tRunwayUse, useInt) });
            if (hasReverse && mTaxiMarkerAt != null && fMarkerRevArr != null)
            {
                var marker = mTaxiMarkerAt.Invoke(net, new object[] { cell });
                if (marker != null) fMarkerRevArr.SetValue(marker, reverseArrival);
            }
        }

        private static bool PreTaxiRemovePoint(MapComponent __instance, IntVec3 __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.map == null) return true;
            SyncTaxiRemovePoint(__instance.map, __0);
            return false;
        }
        private static void SyncTaxiRemovePoint(Map map, IntVec3 p)
        {
            var net = map?.GetComponent(tTaxiNet);
            if (net != null) mTaxiRemovePoint?.Invoke(net, new object[] { p });
        }

        private static IntVec3 GetMarkerCell(object marker)
        {
            if (marker == null || fMarkerCell == null) return IntVec3.Invalid;
            return (IntVec3)fMarkerCell.GetValue(marker);
        }

        private static bool PreTaxiRemoveMarker(MapComponent __instance, object __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.map == null || __0 == null) return true;
            var cell = GetMarkerCell(__0);
            if (!cell.IsValid) return true;
            SyncTaxiRemoveMarker(__instance.map, cell);
            return false;
        }
        private static void SyncTaxiRemoveMarker(Map map, IntVec3 cell)
        {
            var net = map?.GetComponent(tTaxiNet);
            if (net == null || mTaxiMarkerAt == null) return;
            var marker = mTaxiMarkerAt.Invoke(net, new object[] { cell });
            if (marker != null) mTaxiRemoveMarker?.Invoke(net, new[] { marker });
        }

        private static bool PreTaxiMoveMarker(MapComponent __instance, object __0, IntVec3 __1)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.map == null || __0 == null) return true;
            var cell = GetMarkerCell(__0);
            if (!cell.IsValid) return true;
            SyncTaxiMoveMarker(__instance.map, cell, __1);
            return false;
        }
        private static void SyncDesignatorRemoveMarkers(SyncWorker sync, ref Designator desig)
        {
            if (sync.isWriting)
            {
                sync.Write(desig != null);
            }
            else
            {
                bool hasValue = sync.Read<bool>();
                desig = (hasValue && cRemoveMarkersCtor != null) ? (cRemoveMarkersCtor.Invoke(null) as Designator) : null;
            }
        }

        private static void SyncTaxiMoveMarker(Map map, IntVec3 fromCell, IntVec3 dest)
        {
            var net = map?.GetComponent(tTaxiNet);
            if (net == null || mTaxiMarkerAt == null) return;
            var marker = mTaxiMarkerAt.Invoke(net, new object[] { fromCell });
            if (marker != null) mTaxiMoveMarker?.Invoke(net, new object[] { marker, dest });
        }
    }

    // -------------------------------------------------------------------------
    // 21. veltaris.mechanoidskins — Building_MechanoidSculpture, Plushie DEV, ITab_Sculpture, Comp_MechanoidSkin DEV
    // -------------------------------------------------------------------------
    [MpCompatFor("veltaris.mechanoidskins")]
    internal class FieldV2Wave3bMechanoidSkins
    {
        private static Type tSculpture, tPlushie, tData, tSkinDef, tCompMechSkin;
        private static FieldInfo fSculpData, fSavedData;
        private static MethodInfo mSculpUpdateGfx, mSculpRotL, mSculpRotR, mSculpSetRand, mSculpOutline, mSculpRotateTo, mSculpDesignate, mPasteTo;
        private static MethodInfo mPlushDevShow, mPlushDevRand, mPlushDevReset;
        private static PropertyInfo pTabSculpture;
        private static MethodInfo mDataSetSkin;
        private static MethodInfo mCompDev0, mCompDev1, mCompDev2;
        private static FieldInfo fDataShowOutline, fDataScale, fDataUseDetailed, fDataOffset, fDataOffsetN, fDataOffsetS, fDataOffsetE, fDataOffsetW;

        public FieldV2Wave3bMechanoidSkins(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bMechanoidSkins);

            MP.RegisterSyncMethod(me, nameof(SyncSculpSimple));
            MP.RegisterSyncMethod(me, nameof(SyncSculpRotateTo));
            MP.RegisterSyncMethod(me, nameof(SyncSculpDesignateColor));
            MP.RegisterSyncMethod(me, nameof(SyncSculpSetSkin));
            MP.RegisterSyncMethod(me, nameof(SyncSculpDataValues));
            MP.RegisterSyncMethod(me, nameof(SyncSculpPaste)).ExposeParameter(1);
            MP.RegisterSyncMethod(me, nameof(SyncPlushieDev)).SetDebugOnly();
            MP.RegisterSyncMethod(me, nameof(SyncCompMechSkinDev)).SetDebugOnly();

            tSculpture = AccessTools.TypeByName("AV_MechanoidSkins.Sculpture.Building_MechanoidSculpture");
            tPlushie = AccessTools.TypeByName("AV_MechanoidSkins.Sculpture.Building_MechanoidPlushie");
            tData = AccessTools.TypeByName("AV_MechanoidSkins.Sculpture.MechSculptureData");
            tSkinDef = AccessTools.TypeByName("AV_MechanoidSkins.SkinDef");
            var tUtil = AccessTools.TypeByName("AV_MechanoidSkins.Sculpture.MechSculptureUtility");
            var tTab = AccessTools.TypeByName("AV_MechanoidSkins.Sculpture.ITab_Sculpture");
            tCompMechSkin = AccessTools.TypeByName("AV_MechanoidSkins.Comp_MechanoidSkin");

            if (tSculpture != null)
            {
                fSculpData = AccessTools.Field(tSculpture, "sculptureData");
                mSculpUpdateGfx = AccessTools.DeclaredMethod(tSculpture, "UpdateGraphics");
                mSculpRotateTo = AccessTools.DeclaredMethod(tSculpture, "RotateTo", new[] { typeof(Rot4) });
                mSculpDesignate = AccessTools.DeclaredMethod(tSculpture, "DesignateThing", new[] { typeof(Thing), typeof(ColorDef) });
                mSculpRotL = MpMethodUtil.GetLambda(tSculpture, "GetGizmos", lambdaOrdinal: 0);
                mSculpRotR = MpMethodUtil.GetLambda(tSculpture, "GetGizmos", lambdaOrdinal: 1);
                var mPaste = MpMethodUtil.GetLambda(tSculpture, "GetGizmos", lambdaOrdinal: 5);
                mSculpSetRand = AccessTools.DeclaredMethod(tSculpture, "SetRandomSkin", Type.EmptyTypes);
                mSculpOutline = MpMethodUtil.GetLambda(tSculpture, "GetGizmos", lambdaOrdinal: 8);

                if (tUtil != null)
                {
                    fSavedData = AccessTools.Field(tUtil, "SavedData");
                    mPasteTo = AccessTools.DeclaredMethod(tUtil, "PasteTo");
                }

                Track2SMF.Patch(mSculpRotL, me, prefix: nameof(PreSculpRotL), label: "Wave3B MechSkins RotLeft");
                Track2SMF.Patch(mSculpRotR, me, prefix: nameof(PreSculpRotR), label: "Wave3B MechSkins RotRight");
                Track2SMF.Patch(mPaste, me, prefix: nameof(PreSculpPaste), label: "Wave3B MechSkins Paste");
                Track2SMF.Patch(mSculpSetRand, me, prefix: nameof(PreSculpRand), label: "Wave3B MechSkins SetRandomSkin");
                Track2SMF.Patch(mSculpOutline, me, prefix: nameof(PreSculpOutline), label: "Wave3B MechSkins ShowOutline");
                Track2SMF.Patch(mSculpRotateTo, me, prefix: nameof(PreSculpRotateTo), label: "Wave3B MechSkins RotateTo");
                Track2SMF.Patch(mSculpDesignate, me, prefix: nameof(PreSculpDesignate), label: "Wave3B MechSkins DesignateThing");
            }

            if (tData != null)
            {
                mDataSetSkin = AccessTools.DeclaredMethod(tData, "SetSkin");
                fDataShowOutline = AccessTools.Field(tData, "ShowOutline");
                fDataScale = AccessTools.Field(tData, "Scale");
                fDataUseDetailed = AccessTools.Field(tData, "UseDetailedOffset");
                fDataOffset = AccessTools.Field(tData, "Offset");
                fDataOffsetN = AccessTools.Field(tData, "Offset_North");
                fDataOffsetS = AccessTools.Field(tData, "Offset_South");
                fDataOffsetE = AccessTools.Field(tData, "Offset_East");
                fDataOffsetW = AccessTools.Field(tData, "Offset_West");
            }

            if (tTab != null)
            {
                pTabSculpture = AccessTools.Property(tTab, "building_MechanoidSculpture");
                Track2SMF.Patch(AccessTools.DeclaredMethod(tTab, "SetCurrentSkin"), me, prefix: nameof(PreTabSetSkin), label: "Wave3B MechSkins ITab.SetCurrentSkin");
                Track2SMF.Patch(AccessTools.DeclaredMethod(tTab, "FillTab"), me, prefix: nameof(PreTabFill), postfix: nameof(PostTabFill), label: "Wave3B MechSkins ITab.FillTab");
            }

            if (tPlushie != null)
            {
                mPlushDevShow = MpMethodUtil.GetLambda(tPlushie, "GetGizmos", lambdaOrdinal: 1);
                mPlushDevRand = MpMethodUtil.GetLambda(tPlushie, "GetGizmos", lambdaOrdinal: 2);
                mPlushDevReset = MpMethodUtil.GetLambda(tPlushie, "GetGizmos", lambdaOrdinal: 3);
                Track2SMF.Patch(mPlushDevShow, me, prefix: nameof(PrePlushDev0), label: "Wave3B MechSkins Plushie Dev0");
                Track2SMF.Patch(mPlushDevRand, me, prefix: nameof(PrePlushDev1), label: "Wave3B MechSkins Plushie Dev1");
                Track2SMF.Patch(mPlushDevReset, me, prefix: nameof(PrePlushDev2), label: "Wave3B MechSkins Plushie Dev2");
            }

            if (tCompMechSkin != null)
            {
                mCompDev0 = MpMethodUtil.GetLambda(tCompMechSkin, "CompGetGizmosExtra", lambdaOrdinal: 0);
                mCompDev1 = MpMethodUtil.GetLambda(tCompMechSkin, "CompGetGizmosExtra", lambdaOrdinal: 1);
                mCompDev2 = MpMethodUtil.GetLambda(tCompMechSkin, "CompGetGizmosExtra", lambdaOrdinal: 2);
                Track2SMF.Patch(mCompDev0, me, prefix: nameof(PreCompDev0), label: "Wave3B MechSkins Comp Dev0");
                Track2SMF.Patch(mCompDev1, me, prefix: nameof(PreCompDev1), label: "Wave3B MechSkins Comp Dev1");
                Track2SMF.Patch(mCompDev2, me, prefix: nameof(PreCompDev2), label: "Wave3B MechSkins Comp Dev2");
            }
        }

        private static bool PreSculpRotL(Building __instance) => HandleSculpSimple(__instance, 0);
        private static bool PreSculpRotR(Building __instance) => HandleSculpSimple(__instance, 1);
        private static bool PreSculpRand(Building __instance) => HandleSculpSimple(__instance, 2);
        private static bool PreSculpOutline(Building __instance) => HandleSculpSimple(__instance, 3);
        private static bool HandleSculpSimple(Building b, int op)
        {
            if (!Wave3aUtil.InMpUi() || b == null) return true;
            SyncSculpSimple(b, op);
            return false;
        }
        private static void SyncSculpSimple(Building b, int op)
        {
            if (b == null || b.Destroyed) return;
            if (op == 0) mSculpRotL?.Invoke(b, null);
            else if (op == 1) mSculpRotR?.Invoke(b, null);
            else if (op == 2) mSculpSetRand?.Invoke(b, null);
            else if (op == 3) mSculpOutline?.Invoke(b, null);
        }

        private static bool PreSculpRotateTo(Building __instance, Rot4 __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncSculpRotateTo(__instance, __0);
            return false;
        }
        private static void SyncSculpRotateTo(Building b, Rot4 rot)
        {
            if (b != null && !b.Destroyed) mSculpRotateTo?.Invoke(b, new object[] { rot });
        }

        private static bool PreSculpDesignate(Building __instance, Thing __0, ColorDef __1)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || __0 == null || __1 == null) return true;
            SyncSculpDesignateColor(__instance, __0, __1, DebugSettings.godMode);
            return false;
        }
        private static void SyncSculpDesignateColor(Building sculp, Thing target, ColorDef color, bool godMode)
        {
            if (sculp == null || sculp.Destroyed || target == null || target.Destroyed || color == null || mSculpDesignate == null) return;
            bool prevGod = DebugSettings.godMode;
            DebugSettings.godMode = godMode;
            try { mSculpDesignate.Invoke(sculp, new object[] { target, color }); }
            finally { DebugSettings.godMode = prevGod; }
        }

        private static bool PreSculpPaste(Building __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || fSavedData == null) return true;
            if (fSavedData.GetValue(null) is not IExposable saved) return false;
            SyncSculpPaste(__instance, new Wave3aExposableBox(saved));
            return false;
        }
        private static void SyncSculpPaste(Building b, Wave3aExposableBox box)
        {
            if (b == null || b.Destroyed || box?.item == null || fSculpData == null || fSavedData == null || mPasteTo == null) return;
            var prev = fSavedData.GetValue(null);
            fSavedData.SetValue(null, box.item);
            try
            {
                var data = fSculpData.GetValue(b);
                var args = new object[] { data };
                mPasteTo.Invoke(null, args);
                fSculpData.SetValue(b, args[0]);
                mSculpUpdateGfx?.Invoke(b, null);
            }
            finally { fSavedData.SetValue(null, prev); }
        }

        private static bool PreTabSetSkin(object __instance, Def __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || __0 == null) return true;
            var b = pTabSculpture?.GetValue(__instance, null) as Building;
            if (b == null) return true;
            SyncSculpSetSkin(b, __0.defName);
            return false;
        }
        private static void SyncSculpSetSkin(Building b, string skinDefName)
        {
            if (b == null || b.Destroyed || string.IsNullOrEmpty(skinDefName) || tSkinDef == null || fSculpData == null || mDataSetSkin == null) return;
            var def = GenDefDatabase.GetDefSilentFail(tSkinDef, skinDefName, false);
            var data = fSculpData.GetValue(b);
            if (def == null || data == null) return;
            mDataSetSkin.Invoke(data, new object[] { def, false });
            mSculpUpdateGfx?.Invoke(b, null);
        }

        private struct SculpTabSnapshot
        {
            public Building b;
            public bool showOutline, useDetailed;
            public float scale;
            public Vector3 off, offN, offS, offE, offW;
        }

        private static void PreTabFill(object __instance, out SculpTabSnapshot __state)
        {
            __state = default;
            if (!Wave3aUtil.InMpUi() || __instance == null || pTabSculpture == null || fSculpData == null) return;
            var b = pTabSculpture.GetValue(__instance, null) as Building;
            var d = b != null ? fSculpData.GetValue(b) : null;
            if (d == null) return;
            __state = new SculpTabSnapshot
            {
                b = b,
                showOutline = (bool)fDataShowOutline.GetValue(d),
                useDetailed = (bool)fDataUseDetailed.GetValue(d),
                scale = (float)fDataScale.GetValue(d),
                off = (Vector3)fDataOffset.GetValue(d),
                offN = (Vector3)fDataOffsetN.GetValue(d),
                offS = (Vector3)fDataOffsetS.GetValue(d),
                offE = (Vector3)fDataOffsetE.GetValue(d),
                offW = (Vector3)fDataOffsetW.GetValue(d)
            };
        }

        private static void PostTabFill(SculpTabSnapshot __state)
        {
            if (__state.b == null || !Wave3aUtil.InMpUi()) return;
            var d = fSculpData.GetValue(__state.b);
            if (d == null) return;
            bool curOutline = (bool)fDataShowOutline.GetValue(d);
            bool curDet = (bool)fDataUseDetailed.GetValue(d);
            float curScale = (float)fDataScale.GetValue(d);
            var curOff = (Vector3)fDataOffset.GetValue(d);
            var curN = (Vector3)fDataOffsetN.GetValue(d);
            var curS = (Vector3)fDataOffsetS.GetValue(d);
            var curE = (Vector3)fDataOffsetE.GetValue(d);
            var curW = (Vector3)fDataOffsetW.GetValue(d);

            if (curOutline == __state.showOutline && curDet == __state.useDetailed
                && Mathf.Abs(curScale - __state.scale) < 0.0001f
                && curOff == __state.off && curN == __state.offN && curS == __state.offS && curE == __state.offE && curW == __state.offW)
                return;

            // Revert locally and sync across all peers
            fDataShowOutline.SetValue(d, __state.showOutline);
            fDataUseDetailed.SetValue(d, __state.useDetailed);
            fDataScale.SetValue(d, __state.scale);
            fDataOffset.SetValue(d, __state.off);
            fDataOffsetN.SetValue(d, __state.offN);
            fDataOffsetS.SetValue(d, __state.offS);
            fDataOffsetE.SetValue(d, __state.offE);
            fDataOffsetW.SetValue(d, __state.offW);

            SyncSculpDataValues(__state.b, curOutline, curDet, curScale, curOff, curN, curS, curE, curW);
        }

        private static void SyncSculpDataValues(Building b, bool outline, bool detailed, float scale, Vector3 off, Vector3 offN, Vector3 offS, Vector3 offE, Vector3 offW)
        {
            if (b == null || b.Destroyed || fSculpData == null) return;
            var d = fSculpData.GetValue(b);
            if (d == null) return;
            fDataShowOutline.SetValue(d, outline);
            fDataUseDetailed.SetValue(d, detailed);
            fDataScale.SetValue(d, scale);
            fDataOffset.SetValue(d, off);
            fDataOffsetN.SetValue(d, offN);
            fDataOffsetS.SetValue(d, offS);
            fDataOffsetE.SetValue(d, offE);
            fDataOffsetW.SetValue(d, offW);
            mSculpUpdateGfx?.Invoke(b, null);
        }

        private static bool PrePlushDev0(Building __instance) => HandlePlushDev(__instance, 0);
        private static bool PrePlushDev1(Building __instance) => HandlePlushDev(__instance, 1);
        private static bool PrePlushDev2(Building __instance) => HandlePlushDev(__instance, 2);
        private static bool HandlePlushDev(Building b, int kind)
        {
            if (!Wave3aUtil.InMpUi() || b == null) return true;
            SyncPlushieDev(b, kind);
            return false;
        }
        private static void SyncPlushieDev(Building b, int kind)
        {
            if (b == null || b.Destroyed) return;
            if (kind == 0) mPlushDevShow?.Invoke(b, null);
            else if (kind == 1) mPlushDevRand?.Invoke(b, null);
            else if (kind == 2) mPlushDevReset?.Invoke(b, null);
        }

        private static bool PreCompDev0(ThingComp __instance) => HandleCompDev(__instance, 0);
        private static bool PreCompDev1(ThingComp __instance) => HandleCompDev(__instance, 1);
        private static bool PreCompDev2(ThingComp __instance) => HandleCompDev(__instance, 2);
        private static bool HandleCompDev(ThingComp c, int kind)
        {
            if (!Wave3aUtil.InMpUi() || c?.parent == null) return true;
            SyncCompMechSkinDev(c.parent, kind);
            return false;
        }
        private static void SyncCompMechSkinDev(Thing parent, int kind)
        {
            if (parent == null || parent.Destroyed) return;
            var c = Wave3aUtil.FindCompOfType(parent, tCompMechSkin);
            if (c == null) return;
            if (kind == 0) mCompDev0?.Invoke(c, null);
            else if (kind == 1) mCompDev1?.Invoke(c, null);
            else if (kind == 2) mCompDev2?.Invoke(c, null);
        }
    }

    // -------------------------------------------------------------------------
    // 22. sarg.rimbees — MakeMatchingGrowZone, DEV finish gizmos, CompBeeResearch Destroy gizmo
    // -------------------------------------------------------------------------
    [MpCompatFor("sarg.rimbees")]
    internal class FieldV2Wave3bRimBees
    {
        private static Type tBeeResearch;
        private static MethodInfo mMakeGrowZone, mBeehouseDev, mBroodDev, mHybridDev, mResearchDestroy;

        public FieldV2Wave3bRimBees(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bRimBees);
            MP.RegisterSyncMethod(me, nameof(SyncMakeGrowZone));
            MP.RegisterSyncMethod(me, nameof(SyncRimBeesDevFinish)).SetDebugOnly();
            MP.RegisterSyncMethod(me, nameof(SyncBeeResearchDestroy));

            var tBeehouse = AccessTools.TypeByName("RimBees.Building_Beehouse");
            if (tBeehouse != null)
            {
                mMakeGrowZone = AccessTools.DeclaredMethod(tBeehouse, "MakeMatchingGrowZone", Type.EmptyTypes);
                mBeehouseDev = MpMethodUtil.GetLambda(tBeehouse, "GetGizmos", lambdaOrdinal: 4);
                Track2SMF.Patch(mMakeGrowZone, me, prefix: nameof(PreMakeGrowZone), label: "Wave3B RimBees MakeMatchingGrowZone");
                Track2SMF.Patch(mBeehouseDev, me, prefix: nameof(PreBeehouseDev), label: "Wave3B RimBees Beehouse DevFinish");
            }

            var tBrood = AccessTools.TypeByName("RimBees.Building_BroodChamber");
            if (tBrood != null)
            {
                mBroodDev = MpMethodUtil.GetLambda(tBrood, "GetGizmos", lambdaOrdinal: 0);
                Track2SMF.Patch(mBroodDev, me, prefix: nameof(PreBroodDev), label: "Wave3B RimBees BroodChamber DevFinish");
            }

            var tHybrid = AccessTools.TypeByName("RimBees.Building_HybridizationChamber");
            if (tHybrid != null)
            {
                mHybridDev = MpMethodUtil.GetLambda(tHybrid, "GetGizmos", lambdaOrdinal: 0);
                Track2SMF.Patch(mHybridDev, me, prefix: nameof(PreHybridDev), label: "Wave3B RimBees HybridizationChamber DevFinish");
            }

            tBeeResearch = AccessTools.TypeByName("RimBees.CompBeeResearch");
            if (tBeeResearch != null)
            {
                mResearchDestroy = MpMethodUtil.GetLambda(tBeeResearch, "CompGetGizmosExtra", lambdaOrdinal: 0);
                Track2SMF.Patch(mResearchDestroy, me, prefix: nameof(PreBeeResearchDestroy), label: "Wave3B RimBees CompBeeResearch Destroy");
            }
        }

        private static bool PreMakeGrowZone(Building __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SyncMakeGrowZone(__instance);
            return false;
        }
        private static void SyncMakeGrowZone(Building b)
        {
            if (b != null && !b.Destroyed) mMakeGrowZone?.Invoke(b, null);
        }

        private static bool PreBeehouseDev(Building __instance) => HandleDev(__instance, 0);
        private static bool PreBroodDev(Building __instance) => HandleDev(__instance, 1);
        private static bool PreHybridDev(Building __instance) => HandleDev(__instance, 2);
        private static bool HandleDev(Building b, int kind)
        {
            if (!Wave3aUtil.InMpUi() || b == null) return true;
            SyncRimBeesDevFinish(b, kind);
            return false;
        }
        private static void SyncRimBeesDevFinish(Building b, int kind)
        {
            if (b == null || b.Destroyed) return;
            if (kind == 0) mBeehouseDev?.Invoke(b, null);
            else if (kind == 1) mBroodDev?.Invoke(b, null);
            else if (kind == 2) mHybridDev?.Invoke(b, null);
        }

        private static bool PreBeeResearchDestroy(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.parent == null) return true;
            SyncBeeResearchDestroy(__instance.parent);
            return false;
        }
        private static void SyncBeeResearchDestroy(Thing parent)
        {
            if (parent == null || parent.Destroyed) return;
            var comp = Wave3aUtil.FindCompOfType(parent, tBeeResearch);
            if (comp != null) mResearchDestroy?.Invoke(comp, null);
        }
    }

    // -------------------------------------------------------------------------
    // 23. brrainz.achtung — Snapshot/restore Saving prunes on ForcedJobs & ForcedWork
    // -------------------------------------------------------------------------
    [MpCompatFor("brrainz.achtung")]
    internal class FieldV2Wave3bAchtung
    {
        private static FieldInfo fForcedJobsList, fForcedWorkDict;

        public FieldV2Wave3bAchtung(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bAchtung);
            var tJobs = AccessTools.TypeByName("AchtungMod.ForcedJobs");
            if (tJobs != null)
            {
                fForcedJobsList = AccessTools.Field(tJobs, "jobs");
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tJobs, "ExposeData"),
                    me,
                    prefix: nameof(PreForcedJobsExpose),
                    finalizer: nameof(FinForcedJobsExpose),
                    prefixPriority: Priority.First,
                    label: "Wave3B Achtung ForcedJobs.ExposeData snapshot");
            }

            var tWork = AccessTools.TypeByName("AchtungMod.ForcedWork");
            if (tWork != null)
            {
                fForcedWorkDict = AccessTools.Field(tWork, "allForcedJobs");
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tWork, "ExposeData"),
                    me,
                    prefix: nameof(PreForcedWorkExpose),
                    finalizer: nameof(FinForcedWorkExpose),
                    prefixPriority: Priority.First,
                    label: "Wave3B Achtung ForcedWork.ExposeData snapshot");
            }
        }

        private static void PreForcedJobsExpose(object __instance, out List<object> __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving || __instance == null || fForcedJobsList == null) return;
            if (fForcedJobsList.GetValue(__instance) is IList list)
            {
                __state = new List<object>(list.Count);
                for (int i = 0; i < list.Count; i++) __state.Add(list[i]);
            }
        }
        private static void FinForcedJobsExpose(object __instance, List<object> __state)
        {
            if (__state == null || __instance == null || fForcedJobsList == null) return;
            if (fForcedJobsList.GetValue(__instance) is IList list)
            {
                list.Clear();
                for (int i = 0; i < __state.Count; i++) list.Add(__state[i]);
            }
        }

        private static void PreForcedWorkExpose(object __instance, out List<DictionaryEntry> __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving || __instance == null || fForcedWorkDict == null) return;
            if (fForcedWorkDict.GetValue(__instance) is IDictionary dict)
                __state = Wave3aUtil.SnapshotDict(dict);
        }
        private static void FinForcedWorkExpose(object __instance, List<DictionaryEntry> __state)
        {
            if (__state == null || __instance == null || fForcedWorkDict == null) return;
            if (fForcedWorkDict.GetValue(__instance) is IDictionary dict)
                Wave3aUtil.RestoreDict(dict, __state);
        }
    }

    // -------------------------------------------------------------------------
    // 24. dubwise.rimefeller — Snapshot/restore Bill_Refinery.includeFromZone on Saving
    // -------------------------------------------------------------------------
    [MpCompatFor("dubwise.rimefeller")]
    internal class FieldV2Wave3bRimefeller
    {
        private static FieldInfo fIncludeFromZone;

        public FieldV2Wave3bRimefeller(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bRimefeller);
            var tBill = AccessTools.TypeByName("Rimefeller.Bill_Refinery");
            if (tBill != null)
            {
                fIncludeFromZone = AccessTools.Field(tBill, "includeFromZone");
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tBill, "ExposeData"),
                    me,
                    prefix: nameof(PreExpose),
                    finalizer: nameof(FinExpose),
                    prefixPriority: Priority.First,
                    label: "Wave3B Rimefeller Bill_Refinery.ExposeData snapshot");
            }
        }

        private static void PreExpose(object __instance, out object __state)
        {
            __state = (MP.IsInMultiplayer && Scribe.mode == LoadSaveMode.Saving && __instance != null && fIncludeFromZone != null)
                ? fIncludeFromZone.GetValue(__instance)
                : null;
        }
        private static void FinExpose(object __instance, object __state)
        {
            if (__state != null && __instance != null && fIncludeFromZone != null)
                fIncludeFromZone.SetValue(__instance, __state);
        }
    }

    // -------------------------------------------------------------------------
    // 25. pb3n.simplewarrants — Snapshot/restore Warrant.thing on Saving + 4 multifaction Faction.OfPlayer patches
    // -------------------------------------------------------------------------
    [MpCompatFor("pb3n.simplewarrants")]
    internal class FieldV2Wave3bSimpleWarrants
    {
        private static FieldInfo fWarrantThing;

        public FieldV2Wave3bSimpleWarrants(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bSimpleWarrants);

            // 25a. Warrant.ExposeData snapshot/restore thing (Pawn -> Corpse during Saving)
            var tWarrant = AccessTools.TypeByName("SimpleWarrants.Warrant");
            if (tWarrant != null)
            {
                fWarrantThing = AccessTools.Field(tWarrant, "thing");
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tWarrant, "ExposeData"),
                    me,
                    prefix: nameof(PreWarrantExpose),
                    finalizer: nameof(FinWarrantExpose),
                    prefixPriority: Priority.First,
                    label: "Wave3B SimpleWarrants Warrant.ExposeData snapshot");
            }

            // 25b. 4 multifaction Faction.OfPlayer Harmony patches
            var tTookDmg = AccessTools.TypeByName("SimpleWarrants.Faction_Notify_MemberTookDamage_Patch");
            if (tTookDmg != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tTookDmg, "Postfix"),
                    me,
                    prefix: nameof(PrePushTookDmgFaction),
                    finalizer: nameof(FinPopFaction),
                    label: "Wave3B SimpleWarrants MemberTookDamage MF");
            }

            var tKill = AccessTools.TypeByName("SimpleWarrants.Pawn_Kill_Patch");
            if (tKill != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tKill, "Postfix"),
                    me,
                    prefix: nameof(PrePushKillFaction),
                    finalizer: nameof(FinPopFaction),
                    label: "Wave3B SimpleWarrants Pawn_Kill MF");
            }

            var tDefeat = AccessTools.TypeByName("SimpleWarrants.SettlementDefeatUtility_CheckDefeated_Patch");
            if (tDefeat != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tDefeat, "RegisterAssault", new[] { typeof(Map) }),
                    me,
                    prefix: nameof(PrePushMapFaction),
                    finalizer: nameof(FinPopFaction),
                    label: "Wave3B SimpleWarrants RegisterAssault MF");
            }

            var tRaid = AccessTools.TypeByName("SimpleWarrants.IncidentWorker_Raid_TryGenerateRaidInfo_Patch");
            if (tRaid != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tRaid, "Postfix"),
                    me,
                    prefix: nameof(PrePushRaidParmsFaction),
                    finalizer: nameof(FinPopFaction),
                    label: "Wave3B SimpleWarrants TryGenerateRaidInfo MF");
            }
        }

        private static void PreWarrantExpose(object __instance, out object __state)
        {
            __state = (MP.IsInMultiplayer && Scribe.mode == LoadSaveMode.Saving && __instance != null && fWarrantThing != null)
                ? fWarrantThing.GetValue(__instance)
                : null;
        }
        private static void FinWarrantExpose(object __instance, object __state)
        {
            if (__state != null && __instance != null && fWarrantThing != null)
                fWarrantThing.SetValue(__instance, __state);
        }

        private static void PrePushTookDmgFaction(Pawn __1, DamageInfo __2, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!FullCust3.NeedsRealPlayerOverride()) return;
            var inst = __2.Instigator as Pawn;
            var fac = (inst != null && Track2SMF.IsRealPlayerFaction(inst.Faction)) ? inst.Faction : null;
            if (fac == null && __1?.Map != null && Track2SMF.IsRealPlayerFaction(__1.Map.ParentFaction))
                fac = __1.Map.ParentFaction;
            if (fac != null)
            {
                var map = inst?.Map ?? __1?.Map;
                FullCust3.Push(map, fac);
                __state = (true, map);
            }
        }

        private static void PrePushKillFaction(Pawn __0, DamageInfo? __1, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!FullCust3.NeedsRealPlayerOverride() || !__1.HasValue) return;
            var inst = __1.Value.Instigator as Pawn;
            if (inst != null && Track2SMF.IsRealPlayerFaction(inst.Faction))
            {
                var map = inst.Map ?? __0?.Map;
                FullCust3.Push(map, inst.Faction);
                __state = (true, map);
            }
        }

        private static void PrePushMapFaction(Map __0, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!FullCust3.NeedsRealPlayerOverride() || __0 == null) return;
            Faction fac = Track2SMF.IsRealPlayerFaction(__0.ParentFaction) ? __0.ParentFaction : null;
            if (fac == null && __0.mapPawns?.AllPawnsSpawned != null)
            {
                var ps = __0.mapPawns.AllPawnsSpawned;
                for (int i = 0; i < ps.Count; i++)
                {
                    if (ps[i] != null && ps[i].RaceProps.Humanlike && Track2SMF.IsRealPlayerFaction(ps[i].Faction))
                    {
                        fac = ps[i].Faction;
                        break;
                    }
                }
            }
            if (fac != null)
            {
                FullCust3.Push(__0, fac);
                __state = (true, __0);
            }
        }

        private static void PrePushRaidParmsFaction(IncidentParms __0, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!FullCust3.NeedsRealPlayerOverride() || __0?.target is not Map map) return;
            var fac = Track2SMF.IsRealPlayerFaction(map.ParentFaction) ? map.ParentFaction : FullCust3.LowestRealPlayer();
            if (fac != null)
            {
                FullCust3.Push(map, fac);
                __state = (true, map);
            }
        }

        private static void FinPopFaction((bool pushed, Map map) __state)
        {
            if (__state.pushed) FullCust3.Pop(__state.map);
        }
    }

    // -------------------------------------------------------------------------
    // 26. woolstrand.realruins — IsPlayerPropertyForNonHostile MF + GenStep_RealRuinsSite.Pause() guard
    // -------------------------------------------------------------------------
    [MpCompatFor("woolstrand.realruins")]
    internal class FieldV2Wave3bRealRuins
    {
        private static readonly MethodInfo MGetOfPlayer = AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
        private static readonly MethodInfo MResolveOwner = AccessTools.Method(typeof(FieldV2Wave3bRealRuins), nameof(ResolveOwnerFaction));
        private static readonly MethodInfo MPause = AccessTools.Method(typeof(TickManager), nameof(TickManager.Pause));
        private static readonly MethodInfo MPauseSafe = AccessTools.Method(typeof(FieldV2Wave3bRealRuins), nameof(PauseSafe));

        public FieldV2Wave3bRealRuins(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bRealRuins);

            var tStealPatch = AccessTools.TypeByName("RealRuins.RealRuins+StealAIUtility_TryFindBestItemToSteal_Patch");
            if (tStealPatch != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tStealPatch, "IsPlayerPropertyForNonHostile", new[] { typeof(Thing), typeof(Pawn) }),
                    me,
                    transpiler: nameof(TranspileStealOwner),
                    label: "Wave3B RealRuins IsPlayerPropertyForNonHostile MF");
            }

            var tGenSite = AccessTools.TypeByName("RealRuins.GenStep_RealRuinsSite");
            if (tGenSite != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tGenSite, "Generate", new[] { typeof(Map), typeof(GenStepParams) }),
                    me,
                    transpiler: nameof(TranspileSuppressPause),
                    label: "Wave3B RealRuins GenStep_RealRuinsSite.Generate Pause guard");
            }
        }

        private static Faction ResolveOwnerFaction(Thing thing, Pawn thief)
        {
            if (!MP.IsInMultiplayer) return Faction.OfPlayer;
            var map = thing?.Map ?? thief?.Map;
            if (map != null && Track2SMF.IsRealPlayerFaction(map.ParentFaction))
                return map.ParentFaction;
            if (thing != null && Track2SMF.IsRealPlayerFaction(thing.Faction))
                return thing.Faction;
            return FullCust3.LowestRealPlayerIfSpectator(Faction.OfPlayer);
        }

        private static IEnumerable<CodeInstruction> TranspileStealOwner(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MGetOfPlayer != null && ci.Calls(MGetOfPlayer))
                {
                    var ld0 = new CodeInstruction(OpCodes.Ldarg_0);
                    ld0.labels.AddRange(ci.labels);
                    ld0.blocks.AddRange(ci.blocks);
                    yield return ld0;
                    yield return new CodeInstruction(OpCodes.Ldarg_1);
                    yield return new CodeInstruction(OpCodes.Call, MResolveOwner);
                    continue;
                }
                yield return ci;
            }
        }

        private static void PauseSafe(TickManager tm)
        {
            if (!MP.IsInMultiplayer) tm?.Pause();
        }

        private static IEnumerable<CodeInstruction> TranspileSuppressPause(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MPause != null && ci.Calls(MPause))
                {
                    var repl = new CodeInstruction(OpCodes.Call, MPauseSafe);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                    continue;
                }
                yield return ci;
            }
        }
    }

    // -------------------------------------------------------------------------
    // 27. chezhou.chezhoulib.lib — CZ-1 RaceFly, CZ-2 DualWeapon, CZ-3 AppereModdle,
    //     CZ-4 ClHairStylingStation (HAR optional), CZ-5 ClLevelObjectState/Factory/Dialogue
    // -------------------------------------------------------------------------
    [MpCompatFor("chezhou.chezhoulib.lib")]
    internal class FieldV2Wave3bChezhouLib
    {
        private static readonly MethodInfo MGetCurrentMap = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
        private static readonly MethodInfo MDetHomeMap = AccessTools.Method(typeof(FieldV2Wave3bChezhouLib), nameof(DeterministicHomeMap));
        private static readonly MethodInfo MNewGuid = AccessTools.Method(typeof(Guid), nameof(Guid.NewGuid));
        private static readonly MethodInfo MDeterministicGuid = AccessTools.Method(typeof(FieldV2Wave3bChezhouLib), nameof(DeterministicGuid));

        // CZ-1 RaceFly
        private static Type tRaceFly;
        private static MethodInfo mRaceFlyGizmo, mRaceFlyToggleAuto;

        // CZ-2 DualWeapon
        private static Type tDualWep;
        private static MethodInfo mDualSwitch, mDualAutoToggle;

        // CZ-3 AppereModdle
        private static Type tAppere, tModuleRecord;
        private static FieldInfo fAppereSaved, fAppereDispThis, fAppereDispDlg;
        private static MethodInfo mAppereCancel, mAppereUninstallAll, mAppereBeginPlan, mDlgGetSaveRecs;

        // CZ-4 ClHair (HAR optional)
        private static Type tHairSelection, tHairDef, tAppDef, tSkinColorDef, tHairUtil;
        private static FieldInfo fHairDlgPawn, fHairDlgCur, fHairToilDriver;
        private static FieldInfo fSelCatalog, fSelHair, fSelAppDefs, fSelAppOpts, fSelSkinDef, fSelHairCol, fSelSkinCol;
        private static FieldInfo fHairEntryId, fAppOptId;
        private static MethodInfo mHairFindStyle, mAppFindOpt, mHairGetSafeHair, mHairGetSafeSkin, mHairTryDye, mHairApply;

        // CZ-5 Levels
        private static Type tLevelMapComp;
        private static FieldInfo fObjStatePawns, fObjStateSpawnJobs, fLevelDialogue, fDialogueRevision, fDialogueActive;
        private static MethodInfo mLevelChooseDialogue, mDialogueValid;

        public FieldV2Wave3bChezhouLib(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bChezhouLib);

            MP.RegisterSyncMethod(me, nameof(SyncRaceFly));
            MP.RegisterSyncMethod(me, nameof(SyncDualWeapon));
            MP.RegisterSyncMethod(me, nameof(SyncAppereSimple));
            MP.RegisterSyncMethod(me, nameof(SyncApperePlan)).ExposeParameter(1);
            MP.RegisterSyncMethod(me, nameof(SyncClHairAccept));
            MP.RegisterSyncMethod(me, nameof(SyncLevelChooseDialogue));

            // CZ-1: ThingComp_RaceFly
            tRaceFly = AccessTools.TypeByName("ChezhouLib.ClThingComp.ThingComp_RaceFly");
            if (tRaceFly != null)
            {
                mRaceFlyGizmo = MpMethodUtil.GetLambda(tRaceFly, "CompGetGizmosExtra", lambdaOrdinal: 0);
                mRaceFlyToggleAuto = AccessTools.DeclaredMethod(tRaceFly, "ToggleAutoTravelFlight", Type.EmptyTypes);
                Track2SMF.Patch(mRaceFlyGizmo, me, prefix: nameof(PreRaceFlyGizmo), label: "Wave3B ChezhouLib RaceFly Gizmo");
                Track2SMF.Patch(mRaceFlyToggleAuto, me, prefix: nameof(PreRaceFlyToggleAuto), label: "Wave3B ChezhouLib RaceFly ToggleAuto");
                Track2SMF.PatchPushPopRandMp(AccessTools.DeclaredMethod(tRaceFly, "PlayFlightEffects"), "Wave3B ChezhouLib RaceFly PlayFlightEffects");
            }

            // CZ-2: ThingComp_DualWeapon
            tDualWep = AccessTools.TypeByName("ChezhouLib.ClThingComp.ThingComp_DualWeapon");
            if (tDualWep != null)
            {
                mDualSwitch = MpMethodUtil.GetLambda(tDualWep, "CompGetGizmosExtra", lambdaOrdinal: 0);
                mDualAutoToggle = MpMethodUtil.GetLambda(tDualWep, "CompGetGizmosExtra", lambdaOrdinal: 2);
                Track2SMF.Patch(mDualSwitch, me, prefix: nameof(PreDualSwitch), label: "Wave3B ChezhouLib DualWeapon Switch");
                Track2SMF.Patch(mDualAutoToggle, me, prefix: nameof(PreDualAuto), label: "Wave3B ChezhouLib DualWeapon AutoToggle");
            }

            // CZ-3: ThingComp_AppereModdle
            tAppere = AccessTools.TypeByName("ChezhouLib.ClThingComp.ThingComp_AppereModdle");
            tModuleRecord = AccessTools.TypeByName("ChezhouLib.ClIExposable.ModuleRecord");
            if (tAppere != null)
            {
                fAppereSaved = AccessTools.Field(tAppere, "savedRecords");
                mAppereCancel = AccessTools.DeclaredMethod(tAppere, "CancelPlan", Type.EmptyTypes);
                mAppereUninstallAll = AccessTools.DeclaredMethod(tAppere, "QueueUninstallAll", Type.EmptyTypes);
                mAppereBeginPlan = AccessTools.DeclaredMethod(tAppere, "BeginInstallPlan");

                Track2SMF.Patch(mAppereCancel, me, prefix: nameof(PreAppereCancel), label: "Wave3B ChezhouLib AppereModdle CancelPlan");
                Track2SMF.Patch(mAppereUninstallAll, me, prefix: nameof(PreAppereUninstall), label: "Wave3B ChezhouLib AppereModdle QueueUninstallAll");

                var mDlgClose = MpMethodUtil.GetLambda(tAppere, "OpenAssemblyDialog", lambdaOrdinal: 1);
                if (mDlgClose != null)
                {
                    fAppereDispThis = AccessTools.Field(mDlgClose.DeclaringType, "<>4__this");
                    fAppereDispDlg = AccessTools.Field(mDlgClose.DeclaringType, "dialog");
                    if (fAppereDispDlg != null)
                        mDlgGetSaveRecs = AccessTools.Method(fAppereDispDlg.FieldType, "GetSaveRecords", Type.EmptyTypes);
                    Track2SMF.Patch(mDlgClose, me, prefix: nameof(PreAppereDialogConfirm), label: "Wave3B ChezhouLib AppereModdle OpenAssemblyDialog Confirm");
                }

                // Replace Find.CurrentMap in OpenAssemblyDialog & ValidateInstallBudget
                Track2SMF.Patch(AccessTools.DeclaredMethod(tAppere, "OpenAssemblyDialog"), me, transpiler: nameof(TranspileDropCurrentMap), label: "Wave3B ChezhouLib AppereModdle.OpenAssemblyDialog CurrentMap");
                Track2SMF.Patch(AccessTools.DeclaredMethod(tAppere, "ValidateInstallBudget"), me, transpiler: nameof(TranspileDropCurrentMap), label: "Wave3B ChezhouLib AppereModdle.ValidateInstallBudget CurrentMap");
            }

            // CZ-4: Dialog_ClHairStylingStation (optional HAR assembly)
            var tHairDlg = AccessTools.TypeByName("ChezhouLib.ClHair.Dialog_ClHairStylingStation");
            var tHairPatch = AccessTools.TypeByName("ChezhouLib.HAR.Patch.Patch_JobDriver_OpenStylingStationDialog_CLHair");
            if (tHairDlg != null)
            {
                tHairSelection = AccessTools.TypeByName("ChezhouLib.ClHair.ClAppearanceSelection");
                tHairDef = AccessTools.TypeByName("ChezhouLib.LibDef.ClhairDef");
                tAppDef = AccessTools.TypeByName("ChezhouLib.LibDef.ClAppearanceDef");
                tSkinColorDef = AccessTools.TypeByName("ChezhouLib.LibDef.ClSkinColorDef");
                tHairUtil = AccessTools.TypeByName("ChezhouLib.ClHair.ClHairStyleUtility");

                fHairDlgPawn = AccessTools.Field(tHairDlg, "pawn");
                fHairDlgCur = AccessTools.Field(tHairDlg, "currentSelection");
                if (tHairSelection != null)
                {
                    fSelCatalog = AccessTools.Field(tHairSelection, "hairCatalog");
                    fSelHair = AccessTools.Field(tHairSelection, "hair");
                    fSelAppDefs = AccessTools.Field(tHairSelection, "appearanceDefs");
                    fSelAppOpts = AccessTools.Field(tHairSelection, "appearanceOptions");
                    fSelSkinDef = AccessTools.Field(tHairSelection, "skinColorDef");
                    fSelHairCol = AccessTools.Field(tHairSelection, "hairColor");
                    fSelSkinCol = AccessTools.Field(tHairSelection, "skinColor");
                }
                var tHairEntry = AccessTools.TypeByName("ChezhouLib.LibDef.ClhairEntry");
                var tAppOpt = AccessTools.TypeByName("ChezhouLib.LibDef.ClAppearanceOption");
                if (tHairEntry != null) fHairEntryId = AccessTools.Field(tHairEntry, "hairId");
                if (tAppOpt != null) fAppOptId = AccessTools.Field(tAppOpt, "id");
                if (tHairDef != null) mHairFindStyle = AccessTools.DeclaredMethod(tHairDef, "FindStyle", new[] { typeof(string) });
                if (tAppDef != null) mAppFindOpt = AccessTools.DeclaredMethod(tAppDef, "FindOption", new[] { typeof(string) });
                if (tHairUtil != null)
                {
                    mHairGetSafeHair = AccessTools.DeclaredMethod(tHairUtil, "GetSafeHairColor", new[] { typeof(Pawn) });
                    mHairGetSafeSkin = AccessTools.DeclaredMethod(tHairUtil, "GetSafeSkinColor", new[] { typeof(Pawn) });
                    mHairTryDye = AccessTools.DeclaredMethod(tHairUtil, "TryConsumeDye", new[] { typeof(Pawn), typeof(int) });
                    mHairApply = AccessTools.DeclaredMethod(tHairUtil, "ApplySelection", new[] { typeof(Pawn), tHairSelection });
                }

                Track2SMF.Patch(AccessTools.DeclaredMethod(tHairDlg, "Accept"), me, prefix: nameof(PreClHairAccept), label: "Wave3B ChezhouLib Dialog_ClHairStylingStation.Accept");
            }
            if (tHairPatch != null)
            {
                var mToilOpen = MpMethodUtil.GetLambda(tHairPatch, "MakeClHairToils", lambdaOrdinal: 0);
                if (mToilOpen != null)
                {
                    fHairToilDriver = AccessTools.Field(mToilOpen.DeclaringType, "driver");
                    Track2SMF.Patch(mToilOpen, me, prefix: nameof(PreClHairOpenDialogGuard), label: "Wave3B ChezhouLib ClHairStylingStation issuer guard");
                }
            }

            // CZ-5: ClLevelObjectState, ClLevelFactory, ClLevelMapComponent
            var tObjState = AccessTools.TypeByName("ChezhouLib.CustomMission.Levels.ClLevelObjectState");
            if (tObjState != null)
            {
                fObjStatePawns = AccessTools.Field(tObjState, "Pawns");
                fObjStateSpawnJobs = AccessTools.Field(tObjState, "SpawnJobs");
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tObjState, "ExposeData"),
                    me,
                    prefix: nameof(PreLevelStateExpose),
                    finalizer: nameof(FinLevelStateExpose),
                    prefixPriority: Priority.First,
                    label: "Wave3B ChezhouLib ClLevelObjectState.ExposeData snapshot");
            }

            var tFactory = AccessTools.TypeByName("ChezhouLib.CustomMission.Levels.ClLevelFactory");
            if (tFactory != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tFactory, "Enqueue"),
                    me,
                    transpiler: nameof(TranspileDeterministicGuid),
                    label: "Wave3B ChezhouLib ClLevelFactory.Enqueue deterministic Guid");
            }

            tLevelMapComp = AccessTools.TypeByName("ChezhouLib.CustomMission.Levels.ClLevelMapComponent");
            if (tLevelMapComp != null)
            {
                fLevelDialogue = AccessTools.Field(tLevelMapComp, "Dialogue");
                if (fLevelDialogue != null)
                {
                    fDialogueRevision = AccessTools.Field(fLevelDialogue.FieldType, "Revision");
                    fDialogueActive = AccessTools.Field(fLevelDialogue.FieldType, "Active");
                }
                mLevelChooseDialogue = AccessTools.DeclaredMethod(tLevelMapComp, "ChooseDialogue");
                mLevelPauseDialogue = AccessTools.DeclaredMethod(tLevelMapComp, "PauseDialogue", Type.EmptyTypes);
                mLevelEndDialogue = AccessTools.DeclaredMethod(tLevelMapComp, "EndDialogue", new[] { typeof(bool) });
                mDialogueValid = AccessTools.DeclaredMethod(tLevelMapComp, "DialogueValid", Type.EmptyTypes);
                Track2SMF.Patch(mLevelChooseDialogue, me, prefix: nameof(PreLevelChooseDialogue), label: "Wave3B ChezhouLib ClLevelMapComponent.ChooseDialogue");
                if (mLevelPauseDialogue != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncLevelPauseDialogue)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mLevelPauseDialogue, me, prefix: nameof(PreLevelPauseDialogue), label: "Wave3B ChezhouLib ClLevelMapComponent.PauseDialogue");
                }
                if (mLevelEndDialogue != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncLevelEndDialogue)).CancelIfAnyArgNull();
                    Track2SMF.Patch(mLevelEndDialogue, me, prefix: nameof(PreLevelEndDialogue), label: "Wave3B ChezhouLib ClLevelMapComponent.EndDialogue");
                }
            }
        }

        private static Map DeterministicHomeMap()
            => MP.IsInMultiplayer ? Track2SMF.DeterministicPlayerHomeMap() : Find.CurrentMap;

        private static IEnumerable<CodeInstruction> TranspileDropCurrentMap(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MGetCurrentMap != null && ci.Calls(MGetCurrentMap))
                {
                    var repl = new CodeInstruction(OpCodes.Call, MDetHomeMap);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                    continue;
                }
                yield return ci;
            }
        }

        // CZ-1
        private static bool PreRaceFlyGizmo(ThingComp __instance) => HandleRaceFly(__instance, 0);
        private static bool PreRaceFlyToggleAuto(ThingComp __instance) => HandleRaceFly(__instance, 1);
        private static bool HandleRaceFly(ThingComp c, int kind)
        {
            if (!Wave3aUtil.InMpUi() || c?.parent is not Pawn p) return true;
            SyncRaceFly(p, kind);
            return false;
        }
        private static void SyncRaceFly(Pawn pawn, int kind)
        {
            if (pawn == null || pawn.Destroyed) return;
            var c = Wave3aUtil.FindCompOfType(pawn, tRaceFly);
            if (c == null) return;
            if (kind == 0) mRaceFlyGizmo?.Invoke(c, null);
            else if (kind == 1) mRaceFlyToggleAuto?.Invoke(c, null);
        }

        // CZ-2
        private static bool PreDualSwitch(ThingComp __instance) => HandleDual(__instance, 0);
        private static bool PreDualAuto(ThingComp __instance) => HandleDual(__instance, 1);
        private static bool HandleDual(ThingComp c, int kind)
        {
            if (!Wave3aUtil.InMpUi() || c?.parent is not Pawn p) return true;
            SyncDualWeapon(p, kind);
            return false;
        }
        private static void SyncDualWeapon(Pawn pawn, int kind)
        {
            if (pawn == null || pawn.Destroyed) return;
            var c = Wave3aUtil.FindCompOfType(pawn, tDualWep);
            if (c == null) return;
            if (kind == 0) mDualSwitch?.Invoke(c, null);
            else if (kind == 1) mDualAutoToggle?.Invoke(c, null);
        }

        // CZ-3
        private static bool PreAppereCancel(ThingComp __instance) => HandleAppereSimple(__instance, 0);
        private static bool PreAppereUninstall(ThingComp __instance) => HandleAppereSimple(__instance, 1);
        private static bool HandleAppereSimple(ThingComp c, int kind)
        {
            if (!Wave3aUtil.InMpUi() || c?.parent == null) return true;
            SyncAppereSimple(c.parent, kind);
            return false;
        }
        private static void SyncAppereSimple(Thing parent, int kind)
        {
            if (parent == null || parent.Destroyed) return;
            var c = Wave3aUtil.FindCompOfType(parent, tAppere);
            if (c == null) return;
            if (kind == 0) mAppereCancel?.Invoke(c, null);
            else if (kind == 1) mAppereUninstallAll?.Invoke(c, null);
        }

        private static bool PreAppereDialogConfirm(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var comp = fAppereDispThis?.GetValue(__instance) as ThingComp;
            var dlg = fAppereDispDlg?.GetValue(__instance);
            if (comp?.parent == null || dlg == null || mDlgGetSaveRecs == null) return true;
            var recs = mDlgGetSaveRecs.Invoke(dlg, null) as IEnumerable;
            if (recs == null) return true;
            var box = new Wave3aExposableListBox();
            foreach (var r in recs)
                if (r is IExposable ex) box.items.Add(ex);
            SyncApperePlan(comp.parent, box);
            return false;
        }
        private static void SyncApperePlan(Thing parent, Wave3aExposableListBox box)
        {
            if (parent == null || parent.Destroyed || box == null || tModuleRecord == null || fAppereSaved == null || mAppereBeginPlan == null) return;
            var comp = Wave3aUtil.FindCompOfType(parent, tAppere);
            if (comp == null) return;
            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(tModuleRecord));
            for (int i = 0; i < box.items.Count; i++)
                if (box.items[i] != null && tModuleRecord.IsInstanceOfType(box.items[i]))
                    list.Add(box.items[i]);
            fAppereSaved.SetValue(comp, list);
            mAppereBeginPlan.Invoke(comp, new object[] { list });
            if (parent is Apparel ap) ap.Wearer?.jobs?.CheckForJobOverride();
        }

        // CZ-4
        private static bool PreClHairOpenDialogGuard(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || fHairToilDriver == null) return true;
            var driver = fHairToilDriver.GetValue(__instance) as JobDriver;
            var pawn = driver?.pawn;
            if (pawn == null) return false;
            return pawn.Faction == MP.RealPlayerFaction;
        }

        private static bool PreClHairAccept(Window __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || fHairDlgPawn == null || fHairDlgCur == null) return true;
            var pawn = fHairDlgPawn.GetValue(__instance) as Pawn;
            var sel = fHairDlgCur.GetValue(__instance);
            if (pawn == null || sel == null) return true;

            var catalogDef = fSelCatalog?.GetValue(sel) as Def;
            var hairEntry = fSelHair?.GetValue(sel);
            var hairId = hairEntry != null ? fHairEntryId?.GetValue(hairEntry) as string : "";
            var skinDef = fSelSkinDef?.GetValue(sel) as Def;
            var hairCol = fSelHairCol != null ? (Color)fSelHairCol.GetValue(sel) : Color.white;
            var skinCol = fSelSkinCol != null ? (Color)fSelSkinCol.GetValue(sel) : Color.white;

            var appDefNames = new List<string>();
            var appOptKeys = new List<string>();
            var appOptIds = new List<string>();
            if (fSelAppDefs?.GetValue(sel) is IList adList)
            {
                for (int i = 0; i < adList.Count; i++)
                    if (adList[i] is Def d) appDefNames.Add(d.defName);
            }
            if (fSelAppOpts?.GetValue(sel) is IDictionary optDict)
            {
                foreach (DictionaryEntry de in optDict)
                {
                    if (de.Key is string k && de.Value != null)
                    {
                        var oid = fAppOptId?.GetValue(de.Value) as string ?? "";
                        appOptKeys.Add(k);
                        appOptIds.Add(oid);
                    }
                }
            }

            SyncClHairAccept(pawn, catalogDef?.defName ?? "", hairId ?? "", appDefNames, appOptKeys, appOptIds, skinDef?.defName ?? "", hairCol, skinCol);
            __instance.Close();
            return false;
        }

        private static void SyncClHairAccept(
            Pawn pawn, string catalogDefName, string hairId,
            List<string> appDefNames, List<string> appOptKeys, List<string> appOptIds,
            string skinDefName, Color hairColor, Color skinColor)
        {
            if (pawn == null || pawn.Destroyed || tHairSelection == null || mHairApply == null) return;
            var sel = Activator.CreateInstance(tHairSelection);
            Def catalog = !string.IsNullOrEmpty(catalogDefName) && tHairDef != null ? GenDefDatabase.GetDefSilentFail(tHairDef, catalogDefName, false) : null;
            fSelCatalog?.SetValue(sel, catalog);
            if (catalog != null && !string.IsNullOrEmpty(hairId) && mHairFindStyle != null)
                fSelHair?.SetValue(sel, mHairFindStyle.Invoke(catalog, new object[] { hairId }));

            var defsList = tAppDef != null ? (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(tAppDef)) : null;
            var defsByGroup = new Dictionary<string, object>();
            if (defsList != null && appDefNames != null)
            {
                var fGroupKey = AccessTools.Field(tAppDef, "groupKey");
                for (int i = 0; i < appDefNames.Count; i++)
                {
                    var ad = GenDefDatabase.GetDefSilentFail(tAppDef, appDefNames[i], false);
                    if (ad == null) continue;
                    defsList.Add(ad);
                    var gk = fGroupKey?.GetValue(ad) as string;
                    if (!string.IsNullOrEmpty(gk)) defsByGroup[gk] = ad;
                    defsByGroup[ad.defName] = ad;
                }
                fSelAppDefs?.SetValue(sel, defsList);
            }

            if (fSelAppOpts != null && appOptKeys != null && appOptIds != null && mAppFindOpt != null)
            {
                var dict = Activator.CreateInstance(fSelAppOpts.FieldType) as IDictionary;
                int n = Math.Min(appOptKeys.Count, appOptIds.Count);
                for (int i = 0; i < n; i++)
                {
                    if (defsByGroup.TryGetValue(appOptKeys[i], out var ad))
                    {
                        var opt = mAppFindOpt.Invoke(ad, new object[] { appOptIds[i] });
                        if (opt != null && dict != null) dict[appOptKeys[i]] = opt;
                    }
                }
                fSelAppOpts.SetValue(sel, dict);
            }

            if (!string.IsNullOrEmpty(skinDefName) && tSkinColorDef != null)
                fSelSkinDef?.SetValue(sel, GenDefDatabase.GetDefSilentFail(tSkinColorDef, skinDefName, false));
            fSelHairCol?.SetValue(sel, hairColor);
            fSelSkinCol?.SetValue(sel, skinColor);

            if (pawn.story != null && mHairGetSafeHair != null && mHairGetSafeSkin != null && mHairTryDye != null)
            {
                var curH = (Color)mHairGetSafeHair.Invoke(null, new object[] { pawn });
                var curS = (Color)mHairGetSafeSkin.Invoke(null, new object[] { pawn });
                if ((hairColor != curH || skinColor != curS) && !(bool)mHairTryDye.Invoke(null, new object[] { pawn, 1 }))
                    return;
            }
            mHairApply.Invoke(null, new object[] { pawn, sel });
        }

        // CZ-5
        private static void PreLevelStateExpose(object __instance, out (List<object> pawns, List<object> jobs) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving || __instance == null) return;
            List<object> pSnap = null, jSnap = null;
            if (fObjStatePawns?.GetValue(__instance) is IList pl)
            {
                pSnap = new List<object>(pl.Count);
                for (int i = 0; i < pl.Count; i++) pSnap.Add(pl[i]);
            }
            if (fObjStateSpawnJobs?.GetValue(__instance) is IList jl)
            {
                jSnap = new List<object>(jl.Count);
                for (int i = 0; i < jl.Count; i++) jSnap.Add(jl[i]);
            }
            __state = (pSnap, jSnap);
        }
        private static void FinLevelStateExpose(object __instance, (List<object> pawns, List<object> jobs) __state)
        {
            if (__instance == null) return;
            if (__state.pawns != null && fObjStatePawns?.GetValue(__instance) is IList pl)
            {
                pl.Clear();
                for (int i = 0; i < __state.pawns.Count; i++) pl.Add(__state.pawns[i]);
            }
            if (__state.jobs != null && fObjStateSpawnJobs?.GetValue(__instance) is IList jl)
            {
                jl.Clear();
                for (int i = 0; i < __state.jobs.Count; i++) jl.Add(__state.jobs[i]);
            }
        }

        private static Guid DeterministicGuid()
        {
            if (!MP.IsInMultiplayer) return Guid.NewGuid();
            int tick = Find.TickManager?.TicksGame ?? 0;
            int r1 = Rand.Int;
            int r2 = Rand.Int;
            int seed = Find.World?.info?.Seed ?? 0;
            return new Guid(tick, (short)(r1 & 0xFFFF), (short)((r1 >> 16) & 0xFFFF),
                (byte)(r2 & 0xFF), (byte)((r2 >> 8) & 0xFF), (byte)((r2 >> 16) & 0xFF), (byte)((r2 >> 24) & 0xFF),
                (byte)(seed & 0xFF), (byte)((seed >> 8) & 0xFF), (byte)((seed >> 16) & 0xFF), (byte)((seed >> 24) & 0xFF));
        }

        private static IEnumerable<CodeInstruction> TranspileDeterministicGuid(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MNewGuid != null && ci.Calls(MNewGuid))
                {
                    var repl = new CodeInstruction(OpCodes.Call, MDeterministicGuid);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                    continue;
                }
                yield return ci;
            }
        }

        private static bool PreLevelChooseDialogue(MapComponent __instance, object __0, int __1, string __2)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.map == null) return true;
            bool hasReply = __2 != null;
            SyncLevelChooseDialogue(__instance.map, __1, hasReply, hasReply ? __2 : "");
            return false;
        }
        private static void SyncLevelChooseDialogue(Map map, int revision, bool hasReply, string replyId)
        {
            if (map == null || tLevelMapComp == null || mLevelChooseDialogue == null || fLevelDialogue == null) return;
            var mc = map.GetComponent(tLevelMapComp);
            if (mc == null) return;
            var prog = fLevelDialogue.GetValue(mc);
            if (prog == null) return;
            if (fDialogueActive != null && !(bool)fDialogueActive.GetValue(prog)) return;
            if (fDialogueRevision != null && (int)fDialogueRevision.GetValue(prog) != revision) return;
            if (mDialogueValid != null && !(bool)mDialogueValid.Invoke(mc, null)) return;
            mLevelChooseDialogue.Invoke(mc, new object[] { prog, revision, hasReply ? replyId : null });
        }

        private static MethodInfo mLevelPauseDialogue, mLevelEndDialogue;

        private static bool PreLevelPauseDialogue(MapComponent __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.map == null) return true;
            SyncLevelPauseDialogue(__instance.map);
            return false;
        }

        private static void SyncLevelPauseDialogue(Map map)
        {
            if (map == null || tLevelMapComp == null || mLevelPauseDialogue == null || fLevelDialogue == null) return;
            var mc = map.GetComponent(tLevelMapComp);
            if (mc == null) return;
            var prog = fLevelDialogue.GetValue(mc);
            if (prog == null || (fDialogueActive != null && !(bool)fDialogueActive.GetValue(prog))) return;
            mLevelPauseDialogue.Invoke(mc, null);
        }

        private static bool PreLevelEndDialogue(MapComponent __instance, bool __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance?.map == null) return true;
            SyncLevelEndDialogue(__instance.map, __0);
            return false;
        }

        private static void SyncLevelEndDialogue(Map map, bool cancelled)
        {
            if (map == null || tLevelMapComp == null || mLevelEndDialogue == null || fLevelDialogue == null) return;
            var mc = map.GetComponent(tLevelMapComp);
            if (mc == null) return;
            var prog = fLevelDialogue.GetValue(mc);
            if (prog == null || (fDialogueActive != null && !(bool)fDialogueActive.GetValue(prog))) return;
            mLevelEndDialogue.Invoke(mc, new object[] { cancelled });
        }
    }

    // -------------------------------------------------------------------------
    // 28. chezhou.rimunity — Block PerformanceLab pocket-map spawn & Pause in MP
    // -------------------------------------------------------------------------
    [MpCompatFor("chezhou.rimunity")]
    internal class FieldV2Wave3bRimUnity
    {
        public FieldV2Wave3bRimUnity(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bRimUnity);
            var tLab = AccessTools.TypeByName("RimUnity.Diagnostics.PerformanceLab");
            if (tLab != null)
            {
                Track2SMF.Patch(AccessTools.DeclaredMethod(tLab, "Open"), me, prefix: nameof(PreBlockInMp), label: "Wave3B RimUnity PerformanceLab.Open");
                Track2SMF.Patch(AccessTools.DeclaredMethod(tLab, "StartTrailComparison"), me, prefix: nameof(PreBlockInMp), label: "Wave3B RimUnity PerformanceLab.StartTrailComparison");
            }
        }

        private static bool PreBlockInMp()
        {
            if (!MP.IsInMultiplayer) return true;
            Messages.Message("RimUnity Performance Lab is disabled in Multiplayer.", MessageTypeDefOf.RejectInput, historical: false);
            return false;
        }
    }

    // -------------------------------------------------------------------------
    // 29. chezhou.creature.sandworm — Multifaction Faction.OfPlayer fixes + settings sync + HP UI guard
    // -------------------------------------------------------------------------
    [MpCompatFor("chezhou.creature.sandworm")]
    internal class FieldV2Wave3bSandWorm
    {
        private static readonly MethodInfo MGetOfPlayer = AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
        private static readonly MethodInfo MResolveMapFaction = AccessTools.Method(typeof(FieldV2Wave3bSandWorm), nameof(ResolveMapFaction));

        private static PropertyInfo pSettings;
        private static FieldInfo fEnableWorldDestr, fAttackPower, fPlayerDmg, fHitPoint, fMoveSpeed, fHeadKill, fDmgWidth, fPushWidth, fHeadWidth, fHitProxyInterval;
        private static MethodInfo mSyncMaxHp;

        public FieldV2Wave3bSandWorm(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bSandWorm);

            // 29a. SandWormHitProxyThing.HostileTo
            var tProxy = AccessTools.TypeByName("SandWormLib.SandWormHitProxyThing");
            if (tProxy != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tProxy, "HostileTo"),
                    me,
                    prefix: nameof(PrePushThingMapFaction),
                    finalizer: nameof(FinPopFaction),
                    label: "Wave3B SandWorm HitProxy.HostileTo MF");
            }

            // 29b. SandWormLeviathanSite.IsActivePlayerColonist
            var tSite = AccessTools.TypeByName("SandWormLib.SandWormLeviathanSite");
            if (tSite != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tSite, "IsActivePlayerColonist", new[] { typeof(Pawn) }),
                    me,
                    prefix: nameof(PreIsActivePlayerColonist),
                    label: "Wave3B SandWorm LeviathanSite.IsActivePlayerColonist MF");
            }

            // 29c. SandWormThing targeting methods (4 OfPlayer sites)
            var tWorm = AccessTools.TypeByName("SandWormLib.SandWormThing");
            if (tWorm != null)
            {
                foreach (var mName in new[]
                {
                    "FindBiasTargetPosition",
                    "FindPreferredChargeTargetUncached",
                    "GetPredictedBiasTowardPlayerTurn",
                    "FindPreferredChargeTargetProjected"
                })
                {
                    var m = AccessTools.DeclaredMethod(tWorm, mName);
                    if (m != null)
                        Track2SMF.Patch(m, me, transpiler: nameof(TranspileThingMapFaction), label: "Wave3B SandWorm SandWormThing." + mName + " MF");
                }
            }

            // 29d. QuestPart_LeviathanAccept.PreQuestAccept
            var tQp = AccessTools.TypeByName("SandWormLib.QuestPart_LeviathanAccept");
            if (tQp != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tQp, "PreQuestAccept"),
                    me,
                    prefix: nameof(PrePushLowestRealPlayer),
                    finalizer: nameof(FinPopFaction),
                    label: "Wave3B SandWorm QuestPart_LeviathanAccept.PreQuestAccept MF");
            }

            // 29e. SandWormHitPointUtility UI guard + host-sync SandWormSettings
            var tHpUtil = AccessTools.TypeByName("SandWormLib.SandWormHitPointUtility");
            if (tHpUtil != null)
            {
                mSyncMaxHp = AccessTools.DeclaredMethod(tHpUtil, "SyncConfiguredMaxHitPoints");
                Track2SMF.Patch(mSyncMaxHp, me, prefix: nameof(PreBlockUiHpMutate), label: "Wave3B SandWorm SyncConfiguredMaxHitPoints UI guard");
            }

            var tMod = AccessTools.TypeByName("SandWormLib.SandWormMod");
            var tSet = AccessTools.TypeByName("SandWormLib.SandWormSettings");
            if (tMod != null && tSet != null)
            {
                pSettings = AccessTools.Property(tMod, "Settings");
                fEnableWorldDestr = AccessTools.Field(tSet, "enableWorldDestruction");
                fAttackPower = AccessTools.Field(tSet, "attackPowerMultiplier");
                fPlayerDmg = AccessTools.Field(tSet, "playerDamageMultiplier");
                fHitPoint = AccessTools.Field(tSet, "hitPointMultiplier");
                fMoveSpeed = AccessTools.Field(tSet, "moveSpeedMultiplier");
                fHeadKill = AccessTools.Field(tSet, "enableHeadInstantKill");
                fDmgWidth = AccessTools.Field(tSet, "damageWidthScale");
                fPushWidth = AccessTools.Field(tSet, "pushWidthScale");
                fHeadWidth = AccessTools.Field(tSet, "headKillWidthScale");
                fHitProxyInterval = AccessTools.Field(tSet, "hitProxySyncIntervalTicks");

                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(typeof(Game), "ExposeSmallComponents"),
                    me,
                    postfix: nameof(PostGameExposeSmallComponents),
                    label: "Wave3B SandWorm Game.ExposeSmallComponents settings sync");

                Track2SMF.RegisterFinalize(() =>
                {
                    if (!MP.IsInMultiplayer) return;
                    try { mSyncMaxHp?.Invoke(null, null); } catch { }
                });
            }
        }

        private static bool PreIsActivePlayerColonist(Pawn __0, ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = __0 != null && !__0.Dead && !__0.Downed && !__0.IsPrisoner && !__0.IsSlave
                && __0.RaceProps.Humanlike && Track2SMF.IsRealPlayerFaction(__0.Faction);
            return false;
        }

        private static Faction ResolveMapFaction(Thing worm)
        {
            if (!MP.IsInMultiplayer) return Faction.OfPlayer;
            var map = worm?.Map;
            if (map != null && Track2SMF.IsRealPlayerFaction(map.ParentFaction))
                return map.ParentFaction;
            return FullCust3.LowestRealPlayerIfSpectator(Faction.OfPlayer);
        }

        private static IEnumerable<CodeInstruction> TranspileThingMapFaction(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MGetOfPlayer != null && ci.Calls(MGetOfPlayer))
                {
                    var ld = new CodeInstruction(OpCodes.Ldarg_0);
                    ld.labels.AddRange(ci.labels);
                    ld.blocks.AddRange(ci.blocks);
                    yield return ld;
                    yield return new CodeInstruction(OpCodes.Call, MResolveMapFaction);
                    continue;
                }
                yield return ci;
            }
        }

        private static void PrePushThingMapFaction(Thing __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!FullCust3.NeedsRealPlayerOverride()) return;
            var map = __instance?.Map;
            var fac = (map != null && Track2SMF.IsRealPlayerFaction(map.ParentFaction)) ? map.ParentFaction : FullCust3.LowestRealPlayer();
            if (fac != null) { FullCust3.Push(map, fac); __state = (true, map); }
        }

        private static void PrePushLowestRealPlayer(out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!FullCust3.NeedsRealPlayerOverride()) return;
            var fac = FullCust3.LowestRealPlayerIfSpectator(Faction.OfPlayer);
            if (fac != null) { FullCust3.Push(null, fac); __state = (true, null); }
        }

        private static void FinPopFaction((bool pushed, Map map) __state)
        {
            if (__state.pushed) FullCust3.Pop(__state.map);
        }

        private static bool PreBlockUiHpMutate() => !Wave3aUtil.InMpUi();

        private static void PostGameExposeSmallComponents()
        {
            if (!MP.IsInMultiplayer || pSettings == null) return;
            object s;
            try { s = pSettings.GetValue(null, null); }
            catch { return; }
            if (s == null) return;
            if (Scribe.mode != LoadSaveMode.Saving && Scribe.mode != LoadSaveMode.LoadingVars)
                return;
            if (Scribe.mode == LoadSaveMode.LoadingVars && Scribe.loader?.curXmlParent?["mpCompat_sw_hitPointMult"] == null)
                return;

            bool vDestr = (bool)fEnableWorldDestr.GetValue(s);
            float vAtk = (float)fAttackPower.GetValue(s);
            float vPDmg = (float)fPlayerDmg.GetValue(s);
            float vHp = (float)fHitPoint.GetValue(s);
            float vSpd = (float)fMoveSpeed.GetValue(s);
            bool vHead = (bool)fHeadKill.GetValue(s);
            float vDw = (float)fDmgWidth.GetValue(s);
            float vPw = (float)fPushWidth.GetValue(s);
            float vHw = (float)fHeadWidth.GetValue(s);
            int vProxyInt = fHitProxyInterval != null ? (int)fHitProxyInterval.GetValue(s) : 10;

            Scribe_Values.Look(ref vDestr, "mpCompat_sw_enableWorldDestr", true, forceSave: true);
            Scribe_Values.Look(ref vAtk, "mpCompat_sw_attackPowerMult", 1f, forceSave: true);
            Scribe_Values.Look(ref vPDmg, "mpCompat_sw_playerDmgMult", 1f, forceSave: true);
            Scribe_Values.Look(ref vHp, "mpCompat_sw_hitPointMult", 1f, forceSave: true);
            Scribe_Values.Look(ref vSpd, "mpCompat_sw_moveSpeedMult", 1f, forceSave: true);
            Scribe_Values.Look(ref vHead, "mpCompat_sw_headInstantKill", true, forceSave: true);
            Scribe_Values.Look(ref vDw, "mpCompat_sw_damageWidth", 0.4f, forceSave: true);
            Scribe_Values.Look(ref vPw, "mpCompat_sw_pushWidth", 0.4f, forceSave: true);
            Scribe_Values.Look(ref vHw, "mpCompat_sw_headWidth", 0.5f, forceSave: true);
            Scribe_Values.Look(ref vProxyInt, "mpCompat_sw_hitProxyInterval", 10, forceSave: true);

            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                fEnableWorldDestr.SetValue(s, vDestr);
                fAttackPower.SetValue(s, vAtk);
                fPlayerDmg.SetValue(s, vPDmg);
                fHitPoint.SetValue(s, vHp);
                fMoveSpeed.SetValue(s, vSpd);
                fHeadKill.SetValue(s, vHead);
                fDmgWidth.SetValue(s, vDw);
                fPushWidth.SetValue(s, vPw);
                fHeadWidth.SetValue(s, vHw);
                fHitProxyInterval?.SetValue(s, vProxyInt);
                try { mSyncMaxHp?.Invoke(null, null); } catch { }
            }
        }
    }
}
