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
    // Phase 3 Wave 3B — All 20 Confirmed Long-Tail P0 Fixes
    // =========================================================================

    // -------------------------------------------------------------------------
    // 1. chezhou.creature.hivelord — SpawnEmergenceBurst unsaved Rand under ShouldSpawnMotesAt
    // -------------------------------------------------------------------------
    [MpCompatFor("chezhou.creature.hivelord")]
    internal class FieldV2Wave3bHiveLord
    {
        public FieldV2Wave3bHiveLord(ModContentPack mod)
        {
            var m = AccessTools.Method("HiveLordLib.HiveLordCombatEffects:SpawnEmergenceBurst");
            Track2SMF.PatchPushPopRandMp(m, "Wave3B HiveLord SpawnEmergenceBurst");
        }
    }

    // -------------------------------------------------------------------------
    // 2. redacted.segmentum.childrenoftheomnissiah — Projectile_Phosphor.Impact Find.CurrentMap
    //    (exists in BOTH PhosphorFire.dll and SegCoto.dll!)
    // -------------------------------------------------------------------------
    [MpCompatFor("redacted.segmentum.childrenoftheomnissiah")]
    internal class FieldV2Wave3bCotoPhosphor
    {
        private const string Tag = "[MPCompat - Wave3B COTO] ";
        private static readonly Stack<Map> ImpactMapStack = new Stack<Map>();
        private static readonly MethodInfo MGetCurrentMap = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
        private static readonly MethodInfo MResolveImpactMap = AccessTools.Method(typeof(FieldV2Wave3bCotoPhosphor), nameof(ResolveImpactMap));

        public FieldV2Wave3bCotoPhosphor(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bCotoPhosphor);
            var seen = new HashSet<Type>();
            int patched = 0;

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = null;
                try { t = asm.GetType("Seg.COTO.Projectile_Phosphor", false); }
                catch { continue; }
                if (t == null || !seen.Add(t)) continue;

                var impact = AccessTools.DeclaredMethod(t, "Impact", new[] { typeof(Thing), typeof(bool) });
                if (impact == null) continue;

                if (Track2SMF.Patch(
                    impact,
                    me,
                    prefix: nameof(PreImpact),
                    transpiler: nameof(TranspileImpact),
                    finalizer: nameof(FinImpact),
                    prefixPriority: Priority.First,
                    label: "Wave3B COTO Projectile_Phosphor.Impact (" + asm.GetName().Name + ")"))
                {
                    patched++;
                }
            }

            Track2SMF.RegisterReset(() => ImpactMapStack.Clear());
            if (patched == 0)
                Log.Warning(Tag + "No Seg.COTO.Projectile_Phosphor.Impact found to patch");
        }

        private static void PreImpact(Thing __instance, out bool __state)
        {
            if (!MP.IsInMultiplayer)
            {
                __state = false;
                return;
            }
            ImpactMapStack.Push(__instance?.Map);
            __state = true;
        }

        private static void FinImpact(bool __state)
        {
            if (__state && ImpactMapStack.Count > 0)
                ImpactMapStack.Pop();
        }

        private static Map ResolveImpactMap()
        {
            if (!MP.IsInMultiplayer)
                return Find.CurrentMap;
            if (ImpactMapStack.Count > 0)
            {
                var captured = ImpactMapStack.Peek();
                if (captured != null) return captured;
            }
            return Track2SMF.DeterministicPlayerHomeMap();
        }

        private static IEnumerable<CodeInstruction> TranspileImpact(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MGetCurrentMap != null && ci.Calls(MGetCurrentMap))
                {
                    var repl = new CodeInstruction(OpCodes.Call, MResolveImpactMap);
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
    // 3. biomesteam.geneticsmushkin — AbilityComp_HediffGiverArea.ThrowEffecter
    // -------------------------------------------------------------------------
    [MpCompatFor("biomesteam.geneticsmushkin")]
    internal class FieldV2Wave3bMushkin
    {
        public FieldV2Wave3bMushkin(ModContentPack mod)
        {
            var m = AccessTools.Method("BiomesGeneticsMushkin.AbilityComp_HediffGiverArea:ThrowEffecter");
            Track2SMF.PatchPushPopRandMp(m, "Wave3B Mushkin ThrowEffecter");
        }
    }

    // -------------------------------------------------------------------------
    // 4. kaitorisenkou.ballgames — BallGameFleckUtil.ThrowObjectAt
    // -------------------------------------------------------------------------
    [MpCompatFor("kaitorisenkou.ballgames")]
    internal class FieldV2Wave3bBallGames
    {
        public FieldV2Wave3bBallGames(ModContentPack mod)
        {
            var m = AccessTools.Method("BallGames.BallGameFleckUtil:ThrowObjectAt");
            Track2SMF.PatchPushPopRandMp(m, "Wave3B BallGames ThrowObjectAt");
        }
    }

    // -------------------------------------------------------------------------
    // 5. ushanka.biologicalwarfare — ProjectileExplosiveSmoke.SpawnSmokeParticles UnityEngine.Random
    // -------------------------------------------------------------------------
    [MpCompatFor("ushanka.biologicalwarfare")]
    internal class FieldV2Wave3bBioWarfareSmoke
    {
        public FieldV2Wave3bBioWarfareSmoke(ModContentPack mod)
        {
            var m = AccessTools.Method("USH_BW.ProjectileExplosiveSmoke:SpawnSmokeParticles");
            if (m != null)
                PatchingUtilities.PatchUnityRand(m, patchPushPop: false);
            else
                Log.Warning("[MPCompat - Wave3B BioWarfare] USH_BW.ProjectileExplosiveSmoke:SpawnSmokeParticles not found");
        }
    }

    // -------------------------------------------------------------------------
    // 6. matsay.forsakenfaction — DownedForsakenQuestUtility.GetForsakenFaction System.Random
    // -------------------------------------------------------------------------
    [MpCompatFor("matsay.forsakenfaction")]
    internal class FieldV2Wave3bForsakenFaction
    {
        public FieldV2Wave3bForsakenFaction(ModContentPack mod)
        {
            var m = AccessTools.Method("ForsakenFaction.DownedForsakenQuestUtility:GetForsakenFaction");
            if (m != null)
                PatchingUtilities.PatchSystemRand(m, patchPushPop: false);
            else
                Log.Warning("[MPCompat - Wave3B ForsakenFaction] DownedForsakenQuestUtility:GetForsakenFaction not found");
        }
    }

    // -------------------------------------------------------------------------
    // 7. zal.imoff — QuestNode_GiveColonistsToFaction.RunInt UnityEngine.Random
    // -------------------------------------------------------------------------
    [MpCompatFor("zal.imoff")]
    internal class FieldV2Wave3bImOff
    {
        public FieldV2Wave3bImOff(ModContentPack mod)
        {
            var m = AccessTools.Method("CrunchyDuck.QuestNode_GiveColonistsToFaction:RunInt");
            if (m != null)
                PatchingUtilities.PatchUnityRand(m, patchPushPop: false);
            else
                Log.Warning("[MPCompat - Wave3B ImOff] QuestNode_GiveColonistsToFaction:RunInt not found");
        }
    }

    // -------------------------------------------------------------------------
    // 8. ogliss.rescueejoinsplus — Guard AskToJoin godMode branch (MP PersistentDialog syncs map Dialog_NodeTree)
    // -------------------------------------------------------------------------
    [MpCompatFor("ogliss.rescueejoinsplus")]
    internal class FieldV2Wave3bRescueeJoinsPlus
    {
        public FieldV2Wave3bRescueeJoinsPlus(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bRescueeJoinsPlus);
            var tUndowned = AccessTools.TypeByName("RescueeJoinPlus.RJP_Pawn_GuestTracker_Notify_PawnUndowned_RescueeJoin_Patch");
            if (tUndowned != null)
            {
                Track2SMF.Patch(
                    AccessTools.Method(tUndowned, "AskToJoin", new[] { typeof(float), typeof(float) }),
                    me,
                    prefix: nameof(PreAskToJoin),
                    label: "Wave3B RJP AskToJoin");
            }
        }

        private static bool PreAskToJoin(float __0, float __1, ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = __0 < __1;
            return false;
        }
    }

    // -------------------------------------------------------------------------
    // 9. mlie.temperaturegauge — GetInspectString UI write guard + gizmo & paste syncs
    // -------------------------------------------------------------------------
    [MpCompatFor("mlie.temperaturegauge")]
    internal class FieldV2Wave3bTempGauge
    {
        private const string Tag = "[MPCompat - Wave3B TempGauge] ";
        private static FieldInfo fOnHighTemp, fCompTempControl;
        private static FieldInfo fGaugeAlertState, fWallAlertState;
        private static FieldInfo fClipHighTemp, fClipTargetTemp, fClipAlertState;
        private static Type tGauge, tWall, tSwitch;

        public FieldV2Wave3bTempGauge(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bTempGauge);
            var tThermo = AccessTools.TypeByName("TempGauge.Building_Thermometer");
            tGauge = AccessTools.TypeByName("TempGauge.Building_TemperatureGauge");
            tWall = AccessTools.TypeByName("TempGauge.Building_TemperatureGaugeWall");
            tSwitch = AccessTools.TypeByName("TempGauge.Building_TemperatureSwitch");
            var tClip = AccessTools.TypeByName("TempGauge.GaugeSettings_Clipboard");

            if (tThermo == null || tClip == null)
            {
                Log.Warning(Tag + "Core TempGauge types not found");
                return;
            }

            fOnHighTemp = AccessTools.Field(tThermo, "OnHighTemp");
            fCompTempControl = AccessTools.Field(tThermo, "CompTempControl");
            fGaugeAlertState = tGauge != null ? AccessTools.Field(tGauge, "AlertState") : null;
            fWallAlertState = tWall != null ? AccessTools.Field(tWall, "AlertState") : null;
            fClipHighTemp = AccessTools.Field(tClip, "onHighTemp");
            fClipTargetTemp = AccessTools.Field(tClip, "targetTemperature");
            fClipAlertState = AccessTools.Field(tClip, "alertState");

            MP.RegisterSyncMethod(me, nameof(SyncToggleHighTemp));
            MP.RegisterSyncMethod(me, nameof(SyncCycleAlertState));
            MP.RegisterSyncMethod(me, nameof(SyncTempGaugePaste));

            // 1. Thermometer OnHighTemp toggle gizmo
            var mThermoToggle = MpMethodUtil.GetLambda(tThermo, "GetGizmos", lambdaOrdinal: 0);
            Track2SMF.Patch(mThermoToggle, me, prefix: nameof(PreThermoToggle), label: "Wave3B TempGauge Thermometer Toggle");

            // 2. Building_TemperatureGauge: GetInspectString UI write guard + Alert toggle + Paste
            if (tGauge != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tGauge, "GetInspectString"),
                    me,
                    prefix: nameof(PreInspectGauge),
                    finalizer: nameof(FinInspectGauge),
                    label: "Wave3B TempGauge Gauge GetInspectString");

                Track2SMF.Patch(
                    MpMethodUtil.GetLambda(tGauge, "GetGizmos", lambdaOrdinal: 0),
                    me,
                    prefix: nameof(PreCycleAlert),
                    label: "Wave3B TempGauge Gauge AlertToggle");

                Track2SMF.Patch(
                    MpMethodUtil.GetLambda(tGauge, "GetGizmos", lambdaOrdinal: 2),
                    me,
                    prefix: nameof(PrePasteGauge),
                    label: "Wave3B TempGauge Gauge Paste");
            }

            // 3. Building_TemperatureGaugeWall: GetInspectString UI write guard + Alert toggle + Paste
            if (tWall != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tWall, "GetInspectString"),
                    me,
                    prefix: nameof(PreInspectWall),
                    finalizer: nameof(FinInspectWall),
                    label: "Wave3B TempGauge Wall GetInspectString");

                Track2SMF.Patch(
                    MpMethodUtil.GetLambda(tWall, "GetGizmos", lambdaOrdinal: 0),
                    me,
                    prefix: nameof(PreCycleAlert),
                    label: "Wave3B TempGauge Wall AlertToggle");

                Track2SMF.Patch(
                    MpMethodUtil.GetLambda(tWall, "GetGizmos", lambdaOrdinal: 2),
                    me,
                    prefix: nameof(PrePasteGauge),
                    label: "Wave3B TempGauge Wall Paste");
            }

            // 4. Building_TemperatureSwitch: Paste
            if (tSwitch != null)
            {
                Track2SMF.Patch(
                    MpMethodUtil.GetLambda(tSwitch, "GetGizmos", lambdaOrdinal: 1),
                    me,
                    prefix: nameof(PrePasteSwitch),
                    label: "Wave3B TempGauge Switch Paste");
            }
        }

        private static void PreInspectGauge(object __instance, out object __state)
            => __state = (MP.IsInMultiplayer && fGaugeAlertState != null && __instance != null) ? fGaugeAlertState.GetValue(__instance) : null;

        private static void FinInspectGauge(object __instance, object __state)
        {
            if (__state != null && fGaugeAlertState != null && __instance != null)
                fGaugeAlertState.SetValue(__instance, __state);
        }

        private static void PreInspectWall(object __instance, out object __state)
            => __state = (MP.IsInMultiplayer && fWallAlertState != null && __instance != null) ? fWallAlertState.GetValue(__instance) : null;

        private static void FinInspectWall(object __instance, object __state)
        {
            if (__state != null && fWallAlertState != null && __instance != null)
                fWallAlertState.SetValue(__instance, __state);
        }

        private static bool PreThermoToggle(Building __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SoundDefOf.Tick_High.PlayOneShotOnCamera();
            SyncToggleHighTemp(__instance);
            return false;
        }

        private static void SyncToggleHighTemp(Building b)
        {
            if (b == null || b.Destroyed || fOnHighTemp == null) return;
            bool cur = (bool)fOnHighTemp.GetValue(b);
            fOnHighTemp.SetValue(b, !cur);
        }

        private static bool PreCycleAlert(Building __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SoundDefOf.Tick_High.PlayOneShotOnCamera();
            SyncCycleAlertState(__instance);
            return false;
        }

        private static void SyncCycleAlertState(Building b)
        {
            if (b == null || b.Destroyed) return;
            var f = tGauge != null && tGauge.IsInstanceOfType(b) ? fGaugeAlertState
                  : (tWall != null && tWall.IsInstanceOfType(b) ? fWallAlertState : null);
            if (f == null) return;
            int val = Convert.ToInt32(f.GetValue(b));
            int next = val >= 2 ? 0 : val + 1;
            f.SetValue(b, Enum.ToObject(f.FieldType, next));
        }

        private static bool PrePasteGauge(Building __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SoundDefOf.Tick_High.PlayOneShotOnCamera();
            bool high = fClipHighTemp != null && (bool)fClipHighTemp.GetValue(null);
            float temp = fClipTargetTemp != null ? (float)fClipTargetTemp.GetValue(null) : 21f;
            int alert = fClipAlertState != null ? Convert.ToInt32(fClipAlertState.GetValue(null)) : 1;
            SyncTempGaugePaste(__instance, high, temp, alert, true);
            return false;
        }

        private static bool PrePasteSwitch(Building __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            SoundDefOf.Tick_High.PlayOneShotOnCamera();
            bool high = fClipHighTemp != null && (bool)fClipHighTemp.GetValue(null);
            float temp = fClipTargetTemp != null ? (float)fClipTargetTemp.GetValue(null) : 21f;
            SyncTempGaugePaste(__instance, high, temp, 0, false);
            return false;
        }

        private static void SyncTempGaugePaste(Building b, bool highTemp, float targetTemp, int alertStateInt, bool applyAlert)
        {
            if (b == null || b.Destroyed) return;
            fOnHighTemp?.SetValue(b, highTemp);
            if (fCompTempControl?.GetValue(b) is CompTempControl ctc)
                ctc.targetTemperature = targetTemp;
            if (applyAlert && DefDatabase<ResearchProjectDef>.GetNamedSilentFail("Electricity")?.IsFinished == true)
            {
                var f = tGauge != null && tGauge.IsInstanceOfType(b) ? fGaugeAlertState
                      : (tWall != null && tWall.IsInstanceOfType(b) ? fWallAlertState : null);
                if (f != null)
                    f.SetValue(b, Enum.ToObject(f.FieldType, alertStateInt));
            }
        }
    }

    // -------------------------------------------------------------------------
    // 10. zal.eventscheduler — Sync Window_NewEventRecord.AddEvent + EventSchedule.Remove
    // -------------------------------------------------------------------------
    [MpCompatFor("zal.eventscheduler")]
    internal class FieldV2Wave3bEventScheduler
    {
        private const string Tag = "[MPCompat - Wave3B EventScheduler] ";
        private static Type tMapComp, tSchedule, tRecord, tTime;
        private static FieldInfo fWinSchedule, fWinRecord;
        private static FieldInfo fRecDef, fRecTime;
        private static FieldInfo fTimeYear, fTimeSeason, fTimeDay, fTimeHour;
        private static MethodInfo mTimeToTick, mSchedAdd, mSchedRemove;
        private static PropertyInfo pMapCompSchedule, pSchedMap, pSchedRecords;

        public FieldV2Wave3bEventScheduler(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bEventScheduler);
            tMapComp = AccessTools.TypeByName("EventSchedule.MapComponent_EventSchedule");
            tSchedule = AccessTools.TypeByName("EventSchedule.EventSchedule");
            tRecord = AccessTools.TypeByName("EventSchedule.EventScheduleRecord");
            tTime = AccessTools.TypeByName("EventSchedule.TimeRecord");
            var tNewWin = AccessTools.TypeByName("EventSchedule.Window_NewEventRecord");

            if (tMapComp == null || tSchedule == null || tRecord == null || tTime == null || tNewWin == null)
            {
                Log.Warning(Tag + "EventSchedule types not found");
                return;
            }

            fWinSchedule = AccessTools.Field(tNewWin, "eventSchedule");
            fWinRecord = AccessTools.Field(tNewWin, "eventScheduleRecord");
            fRecDef = AccessTools.Field(tRecord, "incidentDef");
            fRecTime = AccessTools.Field(tRecord, "incidentTime");
            fTimeYear = AccessTools.Field(tTime, "year");
            fTimeSeason = AccessTools.Field(tTime, "season");
            fTimeDay = AccessTools.Field(tTime, "day");
            fTimeHour = AccessTools.Field(tTime, "hour");
            mTimeToTick = AccessTools.Method(tTime, "ToTick", Type.EmptyTypes);
            mSchedAdd = AccessTools.Method(tSchedule, "Add", new[] { tRecord });
            mSchedRemove = AccessTools.Method(tSchedule, "Remove", new[] { tRecord });
            pMapCompSchedule = AccessTools.Property(tMapComp, "EventSchedule");
            pSchedMap = AccessTools.Property(tSchedule, "Map");
            pSchedRecords = AccessTools.Property(tSchedule, "EventScheduleRecords");

            MP.RegisterSyncMethod(me, nameof(SyncAddEvent));
            MP.RegisterSyncMethod(me, nameof(SyncRemoveEvent));

            Track2SMF.Patch(
                AccessTools.DeclaredMethod(tNewWin, "AddEvent"),
                me,
                prefix: nameof(PreAddEvent),
                label: "Wave3B EventSchedule Window_NewEventRecord.AddEvent");

            Track2SMF.Patch(
                mSchedRemove,
                me,
                prefix: nameof(PreRemoveEvent),
                label: "Wave3B EventSchedule EventSchedule.Remove");
        }

        private static object GetScheduleForMap(Map map)
        {
            if (map == null || tMapComp == null || pMapCompSchedule == null) return null;
            var mc = map.GetComponent(tMapComp);
            return mc != null ? pMapCompSchedule.GetValue(mc, null) : null;
        }

        private static bool PreAddEvent(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var sched = fWinSchedule?.GetValue(__instance);
            var rec = fWinRecord?.GetValue(__instance);
            if (sched == null || rec == null) return true;

            var map = pSchedMap?.GetValue(sched, null) as Map;
            var def = fRecDef?.GetValue(rec) as IncidentDef;
            var time = fRecTime?.GetValue(rec);
            if (map == null || def == null || time == null) return true;

            int year = (int)fTimeYear.GetValue(time);
            int season = Convert.ToInt32(fTimeSeason.GetValue(time));
            int day = (int)fTimeDay.GetValue(time);
            int hour = (int)fTimeHour.GetValue(time);

            SyncAddEvent(map, def, year, season, day, hour);
            return false;
        }

        private static void SyncAddEvent(Map map, IncidentDef def, int year, int seasonInt, int day, int hour)
        {
            if (map == null || def == null || mSchedAdd == null) return;
            var sched = GetScheduleForMap(map);
            if (sched == null) return;

            var time = Activator.CreateInstance(tTime);
            fTimeYear.SetValue(time, year);
            fTimeSeason.SetValue(time, (Quadrum)seasonInt);
            fTimeDay.SetValue(time, day);
            fTimeHour.SetValue(time, hour);

            var rec = Activator.CreateInstance(tRecord, new object[] { def, time, map });
            mSchedAdd.Invoke(sched, new object[] { rec });
        }

        private static bool PreRemoveEvent(object __instance, object __0)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || __0 == null) return true;
            var map = pSchedMap?.GetValue(__instance, null) as Map;
            var list = pSchedRecords?.GetValue(__instance, null) as IList;
            if (map == null || list == null) return true;

            int idx = list.IndexOf(__0);
            if (idx < 0) return false;
            var def = fRecDef?.GetValue(__0) as IncidentDef;
            var time = fRecTime?.GetValue(__0);
            int targetTick = time != null && mTimeToTick != null ? (int)mTimeToTick.Invoke(time, null) : -1;

            SyncRemoveEvent(map, idx, def, targetTick);
            return false;
        }

        private static void SyncRemoveEvent(Map map, int idx, IncidentDef def, int targetTick)
        {
            if (map == null || mSchedRemove == null) return;
            var sched = GetScheduleForMap(map);
            var list = sched != null ? pSchedRecords?.GetValue(sched, null) as IList : null;
            if (list == null || list.Count == 0) return;

            object target = null;
            if (idx >= 0 && idx < list.Count)
            {
                var cand = list[idx];
                if (MatchesRecord(cand, def, targetTick))
                    target = cand;
            }
            if (target == null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (MatchesRecord(list[i], def, targetTick))
                    {
                        target = list[i];
                        break;
                    }
                }
            }
            if (target != null)
                mSchedRemove.Invoke(sched, new object[] { target });
        }

        private static bool MatchesRecord(object rec, IncidentDef def, int targetTick)
        {
            if (rec == null) return false;
            if (fRecDef?.GetValue(rec) as IncidentDef != def) return false;
            var time = fRecTime?.GetValue(rec);
            int t = time != null && mTimeToTick != null ? (int)mTimeToTick.Invoke(time, null) : -1;
            return t == targetTick;
        }
    }

    // -------------------------------------------------------------------------
    // 11. sk.raidersinherit — Guard OpenColonyNamingDialog in MP + host-sync ModSettings
    // -------------------------------------------------------------------------
    [MpCompatFor("sk.raidersinherit")]
    internal class FieldV2Wave3bRaidersInherit
    {
        private static FieldInfo fRaidersToInherit, fInheritEntireRaid, fInheritanceChance, fEnslaveDowned, fFinishDowned;

        public FieldV2Wave3bRaidersInherit(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bRaidersInherit);
            var tMc = AccessTools.TypeByName("Raiders_Inherit.RaidInheritanceMapComponent");
            if (tMc != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tMc, "OpenColonyNamingDialog"),
                    me,
                    prefix: nameof(PreOpenColonyNamingDialog),
                    label: "Wave3B RaidersInherit OpenColonyNamingDialog");
            }

            var tSet = AccessTools.TypeByName("Raiders_Inherit.ModSettings");
            if (tSet != null)
            {
                fRaidersToInherit = AccessTools.Field(tSet, "raidersToInherit");
                fInheritEntireRaid = AccessTools.Field(tSet, "inheritEntireRaid");
                fInheritanceChance = AccessTools.Field(tSet, "inheritanceChance");
                fEnslaveDowned = AccessTools.Field(tSet, "enslaveDownedColonistsOnTakeover");
                fFinishDowned = AccessTools.Field(tSet, "finishDownedColonistsBeforeTakeover");

                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(typeof(Game), "ExposeSmallComponents"),
                    me,
                    postfix: nameof(PostGameExposeData),
                    label: "Wave3B RaidersInherit Game.ExposeSmallComponents settings sync");
            }
        }

        private static bool PreOpenColonyNamingDialog(MapComponent __instance)
        {
            if (!MP.IsInMultiplayer) return true;
            var settlement = __instance?.map?.Parent as Settlement;
            if (settlement == null) return false;
            // Only open on the owning faction's client (and only host in single-faction co-op to avoid racing popups)
            if (settlement.Faction != MP.RealPlayerFaction) return false;
            if (!Track2SMF.IsMultifactionMp() && !MP.IsHosting) return false;
            Find.WindowStack?.Add(new Dialog_NamePlayerSettlement(settlement));
            return false;
        }

        private static void PostGameExposeData()
        {
            if (!MP.IsInMultiplayer || fRaidersToInherit == null) return;
            if (Scribe.mode != LoadSaveMode.Saving && Scribe.mode != LoadSaveMode.LoadingVars) return;
            if (Scribe.mode == LoadSaveMode.LoadingVars && Scribe.loader?.curXmlParent?["mpCompat_ri_raidersToInherit"] == null)
                return;

            int vCount = (int)fRaidersToInherit.GetValue(null);
            bool vEntire = (bool)fInheritEntireRaid.GetValue(null);
            float vChance = (float)fInheritanceChance.GetValue(null);
            bool vEnslave = (bool)fEnslaveDowned.GetValue(null);
            bool vFinish = (bool)fFinishDowned.GetValue(null);

            Scribe_Values.Look(ref vCount, "mpCompat_ri_raidersToInherit", 5, forceSave: true);
            Scribe_Values.Look(ref vEntire, "mpCompat_ri_inheritEntireRaid", false, forceSave: true);
            Scribe_Values.Look(ref vChance, "mpCompat_ri_inheritanceChance", 1f, forceSave: true);
            Scribe_Values.Look(ref vEnslave, "mpCompat_ri_enslaveDowned", false, forceSave: true);
            Scribe_Values.Look(ref vFinish, "mpCompat_ri_finishDowned", false, forceSave: true);

            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                fRaidersToInherit.SetValue(null, vCount);
                fInheritEntireRaid.SetValue(null, vEntire);
                fInheritanceChance.SetValue(null, Mathf.Clamp01(vChance));
                fEnslaveDowned.SetValue(null, vEnslave);
                fFinishDowned.SetValue(null, vFinish);
            }
        }
    }

    // -------------------------------------------------------------------------
    // 12. zal.farseerfan — Sync forecast choice dialogs + FarseerFanTileCheck CurrentMap + settings sync
    // -------------------------------------------------------------------------
    [MpCompatFor("zal.farseerfan")]
    internal class FieldV2Wave3bFarseerFan
    {
        private const string Tag = "[MPCompat - Wave3B FarseerFan] ";

        private sealed class FarseerEntry
        {
            public Game game;
            public int seq;
            public Dialog_MessageBox dialog;
            public Action origA;
            public Action origB;
            public bool resolved;
        }

        private static readonly List<FarseerEntry> Entries = new List<FarseerEntry>();
        private static int nextSeq;
        private static readonly MethodInfo MGetCurrentMap = AccessTools.PropertyGetter(typeof(Find), nameof(Find.CurrentMap));
        private static readonly MethodInfo MResolveTileMap = AccessTools.Method(typeof(FieldV2Wave3bFarseerFan), nameof(ResolveTileMap));

        private static FieldInfo fModSettings;
        private static FieldInfo fGrace, fPredAlt, fPredDefer, fWeight, fDeferWeight, fAltWeight;

        public FieldV2Wave3bFarseerFan(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bFarseerFan);
            var tUtil = AccessTools.TypeByName("YaomaFan.YaomaFanUtility");
            var tMod = AccessTools.TypeByName("YaomaFan.YaomaFanMod");
            var tSet = AccessTools.TypeByName("YaomaFan.YaomaFanSettings");

            MP.RegisterSyncMethod(me, nameof(SyncFarseerChoice));

            if (tUtil != null)
            {
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tUtil, "FarseerFanOfferAlt"),
                    me,
                    prefix: nameof(PreOfferDialog),
                    postfix: nameof(PostOfferDialog),
                    label: "Wave3B FarseerFan FarseerFanOfferAlt");

                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tUtil, "FarseerFanOfferDefer"),
                    me,
                    prefix: nameof(PreOfferDialog),
                    postfix: nameof(PostOfferDialog),
                    label: "Wave3B FarseerFan FarseerFanOfferDefer");

                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tUtil, "FarseerFanTileCheck"),
                    me,
                    transpiler: nameof(TranspileTileCheck),
                    label: "Wave3B FarseerFan FarseerFanTileCheck");
            }

            if (tMod != null && tSet != null)
            {
                fModSettings = AccessTools.Field(tMod, "settings");
                fGrace = AccessTools.Field(tSet, "FarseerFanGracePeriodFactor");
                fPredAlt = AccessTools.Field(tSet, "FarseerFanPredictAlt");
                fPredDefer = AccessTools.Field(tSet, "FarseerFanPredictDefer");
                fWeight = AccessTools.Field(tSet, "FarseerFanPredictWeight");
                fDeferWeight = AccessTools.Field(tSet, "FarseerFanPredictDeferWeight");
                fAltWeight = AccessTools.Field(tSet, "FarseerFanPredictAltWeight");

                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(typeof(Game), "ExposeSmallComponents"),
                    me,
                    postfix: nameof(PostGameExposeData),
                    label: "Wave3B FarseerFan Game.ExposeSmallComponents settings sync");
            }

            Track2SMF.RegisterReset(() =>
            {
                Entries.Clear();
                nextSeq = 0;
            });
        }

        private static Dialog_MessageBox TopMessageBox()
        {
            var ws = Find.WindowStack;
            if (ws == null || ws.Count == 0) return null;
            for (int i = ws.Count - 1; i >= 0; i--)
                if (ws.Windows[i] is Dialog_MessageBox d) return d;
            return null;
        }

        private static void PreOfferDialog(out Dialog_MessageBox __state)
            => __state = MP.IsInMultiplayer ? TopMessageBox() : null;

        private static void PostOfferDialog(Dialog_MessageBox __state)
        {
            if (!MP.IsInMultiplayer) return;
            var dlg = TopMessageBox();
            if (dlg == null || ReferenceEquals(dlg, __state)) return;

            int seq = ++nextSeq;
            var entry = new FarseerEntry
            {
                game = Current.Game,
                seq = seq,
                dialog = dlg,
                origA = dlg.buttonAAction,
                origB = dlg.buttonBAction,
                resolved = false
            };

            for (int i = Entries.Count - 1; i >= 0; i--)
            {
                if (Entries[i].game != Current.Game || Entries[i].resolved)
                    Entries.RemoveAt(i);
            }
            Entries.Add(entry);

            dlg.buttonAAction = () => SyncFarseerChoice(seq, true);
            dlg.buttonBAction = () => SyncFarseerChoice(seq, false);
        }

        private static void SyncFarseerChoice(int seq, bool isButtonA)
        {
            FarseerEntry entry = null;
            for (int i = 0; i < Entries.Count; i++)
            {
                if (Entries[i].seq == seq && Entries[i].game == Current.Game)
                {
                    entry = Entries[i];
                    break;
                }
            }
            if (entry == null || entry.resolved) return;
            entry.resolved = true;

            if (entry.dialog != null)
            {
                Find.WindowStack?.TryRemove(entry.dialog, doCloseSound: false);
                entry.dialog = null;
            }

            if (isButtonA)
                entry.origA?.Invoke();
            else
                entry.origB?.Invoke();
        }

        private static Map ResolveTileMap()
            => MP.IsInMultiplayer ? Track2SMF.DeterministicPlayerHomeMap() : Find.CurrentMap;

        private static IEnumerable<CodeInstruction> TranspileTileCheck(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var ci in instructions)
            {
                if (MGetCurrentMap != null && ci.Calls(MGetCurrentMap))
                {
                    var repl = new CodeInstruction(OpCodes.Call, MResolveTileMap);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                    continue;
                }
                yield return ci;
            }
        }

        private static void PostGameExposeData()
        {
            if (!MP.IsInMultiplayer || fModSettings == null) return;
            var s = fModSettings.GetValue(null);
            if (s == null) return;
            if (Scribe.mode != LoadSaveMode.Saving && Scribe.mode != LoadSaveMode.LoadingVars) return;
            if (Scribe.mode == LoadSaveMode.LoadingVars && Scribe.loader?.curXmlParent?["mpCompat_ff_grace"] == null)
                return;

            float vGrace = (float)fGrace.GetValue(s);
            bool vAlt = (bool)fPredAlt.GetValue(s);
            bool vDefer = (bool)fPredDefer.GetValue(s);
            float vWeight = (float)fWeight.GetValue(s);
            float vDeferW = (float)fDeferWeight.GetValue(s);
            float vAltW = (float)fAltWeight.GetValue(s);

            Scribe_Values.Look(ref vGrace, "mpCompat_ff_grace", 1f, forceSave: true);
            Scribe_Values.Look(ref vAlt, "mpCompat_ff_predAlt", false, forceSave: true);
            Scribe_Values.Look(ref vDefer, "mpCompat_ff_predDefer", false, forceSave: true);
            Scribe_Values.Look(ref vWeight, "mpCompat_ff_weight", 1f, forceSave: true);
            Scribe_Values.Look(ref vDeferW, "mpCompat_ff_deferWeight", 0.1f, forceSave: true);
            Scribe_Values.Look(ref vAltW, "mpCompat_ff_altWeight", 0.1f, forceSave: true);

            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                fGrace.SetValue(s, vGrace);
                fPredAlt.SetValue(s, vAlt);
                fPredDefer.SetValue(s, vDefer);
                fWeight.SetValue(s, vWeight);
                fDeferWeight.SetValue(s, vDeferW);
                fAltWeight.SetValue(s, vAltW);
            }
        }
    }

    // -------------------------------------------------------------------------
    // 13. mlie.bioreactor — Sync Histolysis gizmo + pasteInto StorageSettings
    // -------------------------------------------------------------------------
    [MpCompatFor("mlie.bioreactor")]
    internal class FieldV2Wave3bBioReactor
    {
        private const string Tag = "[MPCompat - Wave3B BioReactor] ";
        private static Type tBioReactor;
        private static FieldInfo fState, fCompRefuelable, fInputSettings, fClipboard, fDisp26This;
        private static FieldInfo fDrowningSound;

        public FieldV2Wave3bBioReactor(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bBioReactor);
            tBioReactor = AccessTools.TypeByName("BioReactor.Building_BioReactor");
            if (tBioReactor == null)
            {
                Log.Warning(Tag + "BioReactor.Building_BioReactor not found");
                return;
            }

            fState = AccessTools.Field(tBioReactor, "state");
            fCompRefuelable = AccessTools.Field(tBioReactor, "compRefuelable");
            fClipboard = AccessTools.Field(tBioReactor, "clipboard");
            if (fCompRefuelable != null)
                fInputSettings = AccessTools.Field(fCompRefuelable.FieldType, "inputSettings");

            var tSoundDefOf = AccessTools.TypeByName("BioReactor.BioReactorSoundDef");
            if (tSoundDefOf != null)
                fDrowningSound = AccessTools.Field(tSoundDefOf, "Drowning");

            MP.RegisterSyncMethod(me, nameof(SyncHistolysis));
            MP.RegisterSyncMethod(me, nameof(SyncBioReactorPaste)).ExposeParameter(1);

            var mHist = MpMethodUtil.GetLambda(tBioReactor, "GetGizmos", lambdaOrdinal: 0);
            if (mHist != null)
            {
                fDisp26This = AccessTools.Field(mHist.DeclaringType, "<>4__this");
                Track2SMF.Patch(mHist, me, prefix: nameof(PreHistolysis), label: "Wave3B BioReactor Histolysis");
            }
            else
            {
                Log.Warning(Tag + "GetGizmos lambda 0 (Histolysis) not found");
            }

            var mPaste = AccessTools.DeclaredMethod(tBioReactor, "pasteInto", new[] { typeof(StorageSettings) });
            Track2SMF.Patch(mPaste, me, prefix: nameof(PrePasteInto), label: "Wave3B BioReactor pasteInto");
        }

        private static bool PreHistolysis(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || fDisp26This == null) return true;
            var b = fDisp26This.GetValue(__instance) as Building;
            if (b == null) return true;
            SyncHistolysis(b);
            return false;
        }

        private static void SyncHistolysis(Building b)
        {
            if (b == null || b.Destroyed || fState == null) return;
            if (fState.GetValue(b)?.ToString() != "Full") return;
            if (b is not Building_Casket casket || !casket.HasAnyContents || casket.ContainedThing is not Pawn) return;
            if (fDrowningSound?.GetValue(null) is SoundDef snd && b.Spawned)
                snd.PlayOneShot(new TargetInfo(b.Position, b.Map));
            // ReactorState.HistolysisStating
            var enumVal = Enum.Parse(fState.FieldType, "HistolysisStating");
            fState.SetValue(b, enumVal);
        }

        private static bool PrePasteInto(StorageSettings __0)
        {
            if (!Wave3aUtil.InMpUi() || __0 == null || fCompRefuelable == null || fInputSettings == null) return true;
            var clip = fClipboard?.GetValue(null) as StorageSettings;
            if (clip == null) return false;

            Building targetBuilding = null;
            var sel = Find.Selector?.SelectedObjects;
            if (sel != null)
            {
                for (int i = 0; i < sel.Count; i++)
                {
                    if (sel[i] is Building b && tBioReactor.IsInstanceOfType(b))
                    {
                        var comp = fCompRefuelable.GetValue(b);
                        if (comp != null && ReferenceEquals(fInputSettings.GetValue(comp), __0))
                        {
                            targetBuilding = b;
                            break;
                        }
                    }
                }
            }
            if (targetBuilding == null) return true;

            var copy = new StorageSettings();
            copy.CopyFrom(clip);
            SyncBioReactorPaste(targetBuilding, new Wave3aExposableBox(copy));
            return false;
        }

        private static void SyncBioReactorPaste(Building b, Wave3aExposableBox box)
        {
            if (b == null || b.Destroyed || box?.item is not StorageSettings copied) return;
            var comp = fCompRefuelable?.GetValue(b);
            var settings = comp != null ? fInputSettings?.GetValue(comp) as StorageSettings : null;
            settings?.CopyFrom(copied);
        }
    }

    // -------------------------------------------------------------------------
    // 14. gogatio.mechanoidupgrades — ForceReload gizmo + Dialog_ConfigureUpgrades Confirm
    // -------------------------------------------------------------------------
    [MpCompatFor("gogatio.mechanoidupgrades")]
    internal class FieldV2Wave3bMechanoidUpgrades
    {
        private const string Tag = "[MPCompat - Wave3B MechanoidUpgrades] ";
        private static Type tCompUpgradable, tMechUpgradeWithComps, tUpgradeCompReloadable;
        private static Type tDialogConfig, tUpgradeUtil, tCompUpgradesStorage, tCompMechUpgrade;
        private static FieldInfo fCompUpgrades, fCompForReload, fDisp330This, fDisp330Job;
        private static FieldInfo fDisp332Locals1, fDisp331Comp, fDisp331This;
        private static MethodInfo mCanReload, mGetListOfCompReloadable;

        private static FieldInfo fDlgTarget, fDlgUpgrader, fDlgTmpA, fDlgTmpB;
        private static FieldInfo fUpgraderOps, fUpgraderFabTicks;
        private static PropertyInfo pUpgraderOccupant;
        private static FieldInfo fOpType, fOpUpgrade, fUpgradeId, fUpgradeDef, fDefUpgradePoints;
        private static FieldInfo fStorageInner, fCompUpgUpgrade;
        private static PropertyInfo pStorageUpgradesAsThings;
        private static MethodInfo mGetOpsFromLists;
        private static MethodInfo mGetOpsMarker;

        public FieldV2Wave3bMechanoidUpgrades(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bMechanoidUpgrades);
            tCompUpgradable = AccessTools.TypeByName("MU.CompUpgradableMechanoid");
            tMechUpgradeWithComps = AccessTools.TypeByName("MU.MechUpgradeWithComps");
            tUpgradeCompReloadable = AccessTools.TypeByName("MU.UpgradeCompReloadable");
            tDialogConfig = AccessTools.TypeByName("MU.Dialog_ConfigureUpgrades");
            tUpgradeUtil = AccessTools.TypeByName("MU.MechUpgradeUtility");
            tCompUpgradesStorage = AccessTools.TypeByName("MU.CompUpgradesStorage");
            tCompMechUpgrade = AccessTools.TypeByName("MU.CompMechUpgrade");

            MP.RegisterSyncMethod(me, nameof(SyncForceReloadAbility));
            MP.RegisterSyncMethod(me, nameof(SyncForceReloadUpgradeComp));
            MP.RegisterSyncMethod(me, nameof(SyncConfigureUpgrades));

            // 14a. ForceReload lambdas
            if (tCompUpgradable != null)
            {
                fCompUpgrades = AccessTools.Field(tCompUpgradable, "upgrades");
                fCompForReload = AccessTools.Field(tCompUpgradable, "compForReload");
                mCanReload = AccessTools.Method(tCompUpgradable, "CanReload");
                if (tMechUpgradeWithComps != null && tUpgradeCompReloadable != null)
                {
                    var mGen = AccessTools.Method(tMechUpgradeWithComps, "GetListOfComp");
                    if (mGen != null && mGen.IsGenericMethodDefinition)
                        mGetListOfCompReloadable = mGen.MakeGenericMethod(tUpgradeCompReloadable);
                }

                var mReloadAbility = MpMethodUtil.GetLambda(tCompUpgradable, "CompGetGizmosExtra", lambdaOrdinal: 2);
                if (mReloadAbility != null)
                {
                    fDisp330This = AccessTools.Field(mReloadAbility.DeclaringType, "<>4__this");
                    fDisp330Job = AccessTools.Field(mReloadAbility.DeclaringType, "job");
                    Track2SMF.Patch(mReloadAbility, me, prefix: nameof(PreReloadAbility), label: "Wave3B MU ForceReload Ability");
                }

                var mReloadComp = MpMethodUtil.GetLambda(tCompUpgradable, "CompGetGizmosExtra", lambdaOrdinal: 3);
                if (mReloadComp != null)
                {
                    fDisp332Locals1 = AccessTools.Field(mReloadComp.DeclaringType, "CS$<>8__locals1");
                    if (fDisp332Locals1 != null)
                    {
                        fDisp331Comp = AccessTools.Field(fDisp332Locals1.FieldType, "c");
                        fDisp331This = AccessTools.Field(fDisp332Locals1.FieldType, "<>4__this");
                    }
                    Track2SMF.Patch(mReloadComp, me, prefix: nameof(PreReloadComp), label: "Wave3B MU ForceReload UpgradeComp");
                }
            }

            // 14b. Dialog_ConfigureUpgrades Confirm
            if (tDialogConfig != null && tUpgradeUtil != null)
            {
                fDlgTarget = AccessTools.Field(tDialogConfig, "target");
                fDlgUpgrader = AccessTools.Field(tDialogConfig, "upgrader");
                fDlgTmpA = AccessTools.Field(tDialogConfig, "tmpListA");
                fDlgTmpB = AccessTools.Field(tDialogConfig, "tmpListB");

                if (fDlgUpgrader != null)
                {
                    fUpgraderOps = AccessTools.Field(fDlgUpgrader.FieldType, "operations");
                    fUpgraderFabTicks = AccessTools.Field(fDlgUpgrader.FieldType, "fabricationTicksLeft");
                    pUpgraderOccupant = AccessTools.Property(fDlgUpgrader.FieldType, "Occupant");
                }
                var tOp = AccessTools.TypeByName("MU.MechUpgradeOperation");
                if (tOp != null)
                {
                    fOpType = AccessTools.Field(tOp, "type");
                    fOpUpgrade = AccessTools.Field(tOp, "upgrade");
                }
                var tUpg = AccessTools.TypeByName("MU.MechUpgrade");
                if (tUpg != null)
                {
                    fUpgradeId = AccessTools.Field(tUpg, "ID");
                    fUpgradeDef = AccessTools.Field(tUpg, "def");
                    if (fUpgradeDef != null)
                        fDefUpgradePoints = AccessTools.Field(fUpgradeDef.FieldType, "upgradePoints");
                }
                if (tCompUpgradesStorage != null)
                {
                    pStorageUpgradesAsThings = AccessTools.Property(tCompUpgradesStorage, "UpgradesAsThings");
                    fStorageInner = AccessTools.Field(tCompUpgradesStorage, "innerContainer");
                }
                if (tCompMechUpgrade != null)
                    fCompUpgUpgrade = AccessTools.Field(tCompMechUpgrade, "upgrade");

                mGetOpsFromLists = AccessTools.Method(tUpgradeUtil, "GetOperationsFromLists");
                mGetOpsMarker = AccessTools.Method(me, nameof(HandleConfirmButton));

                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(tDialogConfig, "DoWindowContents", new[] { typeof(Rect) }),
                    me,
                    transpiler: nameof(TranspileDialogDoWindowContents),
                    label: "Wave3B MU Dialog_ConfigureUpgrades Confirm");
            }
        }

        private static bool PreReloadAbility(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var comp = fDisp330This?.GetValue(__instance) as ThingComp;
            var job = fDisp330Job?.GetValue(__instance) as Job;
            var mech = comp?.parent as Pawn;
            var abDef = job?.ability?.def;
            if (mech == null || abDef == null) return true;
            SyncForceReloadAbility(mech, abDef);
            return false;
        }

        private static void SyncForceReloadAbility(Pawn mech, AbilityDef abDef)
        {
            if (mech == null || mech.Destroyed || abDef == null || mCanReload == null) return;
            var comp = Wave3aUtil.FindCompOfType(mech, tCompUpgradable);
            if (comp == null) return;
            var ability = mech.abilities?.GetAbility(abDef);
            if (ability == null) return;
            var args = new object[] { ability, null, null };
            var rep = (AcceptanceReport)mCanReload.Invoke(comp, args);
            if (rep.Accepted && args[2] is Job job)
                mech.jobs?.StartJob(job, JobCondition.InterruptForced);
        }

        private static bool PreReloadComp(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null || fDisp332Locals1 == null) return true;
            var loc1 = fDisp332Locals1.GetValue(__instance);
            if (loc1 == null) return true;
            var comp = fDisp331This?.GetValue(loc1) as ThingComp;
            var reloadComp = fDisp331Comp?.GetValue(loc1);
            var mech = comp?.parent as Pawn;
            if (mech == null || reloadComp == null || fCompUpgrades == null || mGetListOfCompReloadable == null) return true;

            var upgrades = fCompUpgrades.GetValue(comp) as IList;
            if (upgrades == null) return true;
            for (int uIdx = 0; uIdx < upgrades.Count; uIdx++)
            {
                var u = upgrades[uIdx];
                if (u != null && tMechUpgradeWithComps.IsInstanceOfType(u))
                {
                    var comps = mGetListOfCompReloadable.Invoke(u, null) as IList;
                    if (comps == null) continue;
                    for (int cIdx = 0; cIdx < comps.Count; cIdx++)
                    {
                        if (ReferenceEquals(comps[cIdx], reloadComp))
                        {
                            SyncForceReloadUpgradeComp(mech, uIdx, cIdx);
                            return false;
                        }
                    }
                }
            }
            return true;
        }

        private static void SyncForceReloadUpgradeComp(Pawn mech, int uIdx, int cIdx)
        {
            if (mech == null || mech.Destroyed || mCanReload == null || mGetListOfCompReloadable == null) return;
            var comp = Wave3aUtil.FindCompOfType(mech, tCompUpgradable);
            var upgrades = comp != null ? fCompUpgrades?.GetValue(comp) as IList : null;
            if (upgrades == null || uIdx < 0 || uIdx >= upgrades.Count) return;
            var u = upgrades[uIdx];
            if (u == null || !tMechUpgradeWithComps.IsInstanceOfType(u)) return;
            var comps = mGetListOfCompReloadable.Invoke(u, null) as IList;
            if (comps == null || cIdx < 0 || cIdx >= comps.Count) return;
            var reloadComp = comps[cIdx];
            var args = new object[] { null, reloadComp, null };
            var rep = (AcceptanceReport)mCanReload.Invoke(comp, args);
            if (rep.Accepted && args[2] is Job job)
            {
                fCompForReload?.SetValue(comp, reloadComp);
                mech.jobs?.StartJob(job, JobCondition.InterruptForced);
            }
        }

        private static IEnumerable<CodeInstruction> TranspileDialogDoWindowContents(IEnumerable<CodeInstruction> instructions)
        {
            var list = new List<CodeInstruction>(instructions);
            int patched = 0;
            for (int i = 0; i < list.Count; i++)
            {
                // Locate the ldstr "Confirm" followed shortly by Widgets.ButtonText
                if (list[i].opcode == OpCodes.Ldstr && (string)list[i].operand == "Confirm")
                {
                    for (int j = i + 1; j < Math.Min(i + 15, list.Count); j++)
                    {
                        if (list[j].operand is MethodInfo mi && mi.DeclaringType == typeof(Widgets) && mi.Name == nameof(Widgets.ButtonText))
                        {
                            // Insert `ldarg.0; call HandleConfirmButton` right after ButtonText returns bool
                            // Stack: [bool] -> [bool, this] -> HandleConfirmButton(bool, Window) -> [bool]
                            list.Insert(j + 1, new CodeInstruction(OpCodes.Ldarg_0));
                            list.Insert(j + 2, new CodeInstruction(OpCodes.Call, mGetOpsMarker));
                            patched++;
                            break;
                        }
                    }
                    break;
                }
            }
            if (patched == 0)
                Log.Warning(Tag + "Failed to locate Confirm button in Dialog_ConfigureUpgrades.DoWindowContents");
            return list;
        }

        private static bool HandleConfirmButton(bool clicked, Window dlg)
        {
            if (!clicked || !Wave3aUtil.InMpUi() || dlg == null)
                return clicked;

            var target = fDlgTarget?.GetValue(dlg) as Pawn;
            var upgrader = fDlgUpgrader?.GetValue(dlg) as Building;
            var tmpA = fDlgTmpA?.GetValue(dlg) as IList;
            var tmpB = fDlgTmpB?.GetValue(dlg) as IList;
            if (target == null || upgrader == null || tmpA == null)
                return clicked;

            var compUpg = Wave3aUtil.FindCompOfType(target, tCompUpgradable);
            var existing = compUpg != null ? fCompUpgrades?.GetValue(compUpg) as IList : null;
            var facComp = upgrader.TryGetComp<CompAffectedByFacilities>();

            var srcIds = new List<int>(tmpA.Count);
            var itemIds = new List<int>(tmpA.Count);

            for (int i = 0; i < tmpA.Count; i++)
            {
                var item = tmpA[i];
                if (item == null) continue;
                int foundSrc = int.MinValue;
                int foundId = -1;

                if (existing != null && existing.IndexOf(item) >= 0 && fUpgradeId != null)
                {
                    foundSrc = -1;
                    foundId = (int)fUpgradeId.GetValue(item);
                }
                if (foundSrc == int.MinValue && facComp != null && !facComp.LinkedFacilitiesListForReading.NullOrEmpty())
                {
                    foreach (var fac in facComp.LinkedFacilitiesListForReading)
                    {
                        if (!facComp.IsFacilityActive(fac)) continue;
                        var stor = Wave3aUtil.FindCompOfType(fac, tCompUpgradesStorage);
                        var storThings = stor != null ? pStorageUpgradesAsThings?.GetValue(stor, null) as List<Thing> : null;
                        if (storThings == null) continue;
                        for (int k = 0; k < storThings.Count; k++)
                        {
                            var th = storThings[k];
                            var tc = th != null ? Wave3aUtil.FindCompOfType(th, tCompMechUpgrade) : null;
                            if (tc != null && ReferenceEquals(fCompUpgUpgrade?.GetValue(tc), item))
                            {
                                foundSrc = fac.thingIDNumber;
                                foundId = th.thingIDNumber;
                                break;
                            }
                        }
                        if (foundSrc != int.MinValue) break;
                    }
                }
                if (foundSrc != int.MinValue)
                {
                    srcIds.Add(foundSrc);
                    itemIds.Add(foundId);
                }
            }

            SyncConfigureUpgrades(upgrader, target.thingIDNumber, srcIds, itemIds);
            tmpA.Clear();
            tmpB?.Clear();
            Find.WindowStack?.TryRemove(dlg);
            return false;
        }

        private static void SyncConfigureUpgrades(Building upgrader, int targetPawnId, List<int> srcIds, List<int> itemIds)
        {
            var target = Wave3aUtil.FindPawnByThingId(targetPawnId);
            if (upgrader == null || upgrader.Destroyed || target == null || target.Destroyed || srcIds == null || itemIds == null)
                return;
            if (mGetOpsFromLists == null || fUpgraderOps == null || fCompUpgrades == null)
                return;

            // Validate upgrader still holds this target and has no active operations
            if (pUpgraderOccupant != null && !ReferenceEquals(pUpgraderOccupant.GetValue(upgrader, null), target))
                return;
            if (fUpgraderOps.GetValue(upgrader) is IList curOps && curOps.Count > 0)
                return;

            var compUpg = Wave3aUtil.FindCompOfType(target, tCompUpgradable);
            var existing = compUpg != null ? fCompUpgrades.GetValue(compUpg) as IList : null;
            if (existing == null) return;

            var facComp = upgrader.TryGetComp<CompAffectedByFacilities>();
            var tUpg = existing.GetType().GetGenericArguments()[0];
            var desired = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(tUpg));
            var storageRemovals = new List<(ThingOwner owner, Thing thing, object upgrade)>();

            int count = Math.Min(srcIds.Count, itemIds.Count);
            for (int i = 0; i < count; i++)
            {
                int sid = srcIds[i];
                int iid = itemIds[i];
                object resolved = null;
                if (sid == -1)
                {
                    if (fUpgradeId != null)
                    {
                        for (int k = 0; k < existing.Count; k++)
                        {
                            var u = existing[k];
                            if (u != null && (int)fUpgradeId.GetValue(u) == iid)
                            {
                                resolved = u;
                                break;
                            }
                        }
                    }
                }
                else if (facComp != null && !facComp.LinkedFacilitiesListForReading.NullOrEmpty())
                {
                    foreach (var fac in facComp.LinkedFacilitiesListForReading)
                    {
                        if (fac.thingIDNumber != sid || !facComp.IsFacilityActive(fac)) continue;
                        var stor = Wave3aUtil.FindCompOfType(fac, tCompUpgradesStorage);
                        var inner = stor != null ? fStorageInner?.GetValue(stor) as ThingOwner : null;
                        if (inner == null) break;
                        for (int k = 0; k < inner.Count; k++)
                        {
                            var th = inner[k];
                            if (th == null || th.Destroyed || th.thingIDNumber != iid) continue;
                            var tc = Wave3aUtil.FindCompOfType(th, tCompMechUpgrade);
                            var upg = tc != null ? fCompUpgUpgrade?.GetValue(tc) : null;
                            if (upg != null)
                            {
                                resolved = upg;
                                storageRemovals.Add((inner, th, upg));
                            }
                            break;
                        }
                        break;
                    }
                }
                if (resolved == null) return; // Stale request (upgrade removed/consumed by another player)
                desired.Add(resolved);
            }

            var opsEnum = mGetOpsFromLists.Invoke(null, new object[] { existing, desired, upgrader }) as IEnumerable;
            if (opsEnum == null) return;

            var tOp = fUpgraderOps.FieldType.GetGenericArguments()[0];
            var opsList = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(tOp));
            foreach (var op in opsEnum)
                opsList.Add(op);

            // Verify every Add operation still has a resolved storage item before mutating
            if (opsList.Count > 0)
            {
                var toRemove = new List<(ThingOwner owner, Thing thing)>();
                for (int i = 0; i < opsList.Count; i++)
                {
                    var op = opsList[i];
                    if (op == null) continue;
                    var opTypeVal = fOpType?.GetValue(op);
                    if (opTypeVal == null || opTypeVal.ToString() != "Add") continue;
                    var opUpgrade = fOpUpgrade?.GetValue(op);
                    if (opUpgrade == null) return;

                    int foundIdx = -1;
                    for (int r = 0; r < storageRemovals.Count; r++)
                    {
                        if (ReferenceEquals(storageRemovals[r].upgrade, opUpgrade) && storageRemovals[r].owner.Contains(storageRemovals[r].thing))
                        {
                            foundIdx = r;
                            break;
                        }
                    }
                    if (foundIdx < 0) return;
                    toRemove.Add((storageRemovals[foundIdx].owner, storageRemovals[foundIdx].thing));
                    storageRemovals.RemoveAt(foundIdx);
                }

                fUpgraderOps.SetValue(upgrader, opsList);
                for (int i = 0; i < toRemove.Count; i++)
                    toRemove[i].owner.Remove(toRemove[i].thing);

                var lastOp = opsList[opsList.Count - 1];
                var lastUpg = lastOp != null ? fOpUpgrade?.GetValue(lastOp) : null;
                var lastDef = lastUpg != null ? fUpgradeDef?.GetValue(lastUpg) : null;
                if (lastDef != null && fDefUpgradePoints != null && fUpgraderFabTicks != null)
                {
                    int pts = (int)fDefUpgradePoints.GetValue(lastDef);
                    fUpgraderFabTicks.SetValue(upgrader, 2500 * pts);
                }
            }
            else
            {
                fUpgraderOps.SetValue(upgrader, opsList);
            }

            // Close any open Dialog_ConfigureUpgrades for this upgrader across all peers
            var ws = Find.WindowStack;
            if (ws != null && tDialogConfig != null && fDlgUpgrader != null)
            {
                for (int i = ws.Count - 1; i >= 0; i--)
                {
                    var w = ws.Windows[i];
                    if (tDialogConfig.IsInstanceOfType(w) && ReferenceEquals(fDlgUpgrader.GetValue(w), upgrader))
                        ws.TryRemove(w, doCloseSound: false);
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // 15. vanillaexpanded.vfefactory — Command_SetPlantToGrowAutofarmer
    // -------------------------------------------------------------------------
    [MpCompatFor("vanillaexpanded.vfefactory")]
    internal class FieldV2Wave3bVfeFactory
    {
        private static FieldInfo fDisp50Plant, fDisp50This, fSettables;
        private static MethodInfo mWarnAsAppropriate;

        public FieldV2Wave3bVfeFactory(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bVfeFactory);
            var tCmd = AccessTools.TypeByName("VanillaFurnitureExpandedFactory.Command_SetPlantToGrowAutofarmer");
            if (tCmd == null) return;

            fSettables = AccessTools.Field(tCmd, "settables");
            mWarnAsAppropriate = AccessTools.DeclaredMethod(tCmd, "WarnAsAppropriate", new[] { typeof(ThingDef) });

            MP.RegisterSyncMethod(me, nameof(SyncSetAutofarmerPlant));

            var mChoose = MpMethodUtil.GetLambda(tCmd, "ProcessInput", lambdaOrdinal: 2);
            if (mChoose != null)
            {
                fDisp50Plant = AccessTools.Field(mChoose.DeclaringType, "plantDef");
                fDisp50This = AccessTools.Field(mChoose.DeclaringType, "<>4__this");
                Track2SMF.Patch(mChoose, me, prefix: nameof(PreChoosePlant), label: "Wave3B VFE Factory Autofarmer Plant");
            }
        }

        private static bool PreChoosePlant(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var plantDef = fDisp50Plant?.GetValue(__instance) as ThingDef;
            var cmd = fDisp50This?.GetValue(__instance) as Command;
            var settables = cmd != null ? fSettables?.GetValue(cmd) as List<IPlantToGrowSettable> : null;
            if (plantDef == null || cmd == null || settables == null) return true;

            string tutorTag = cmd.tutorTag + "-" + plantDef.defName;
            if (!TutorSystem.AllowAction(tutorTag)) return false;

            var things = new List<Thing>(settables.Count);
            bool warnedRoof = false;
            for (int i = 0; i < settables.Count; i++)
            {
                var s = settables[i];
                if (s is Thing th)
                    things.Add(th);
                if (!warnedRoof && plantDef.plant != null && plantDef.plant.interferesWithRoof && s != null)
                {
                    foreach (var cell in s.Cells)
                    {
                        if (cell.Roofed(s.Map))
                        {
                            Messages.Message("MessagePlantIncompatibleWithRoof".Translate(Find.ActiveLanguageWorker.Pluralize(plantDef.LabelCap)), MessageTypeDefOf.CautionInput, historical: false);
                            warnedRoof = true;
                            break;
                        }
                    }
                }
            }
            PlayerKnowledgeDatabase.KnowledgeDemonstrated(ConceptDefOf.SetGrowingZonePlant, KnowledgeAmount.Total);
            mWarnAsAppropriate?.Invoke(cmd, new object[] { plantDef });
            TutorSystem.Notify_Event(tutorTag);

            if (things.Count > 0)
                SyncSetAutofarmerPlant(things, plantDef);
            return false;
        }

        private static void SyncSetAutofarmerPlant(List<Thing> buildings, ThingDef plantDef)
        {
            if (buildings == null || plantDef == null) return;
            for (int i = 0; i < buildings.Count; i++)
            {
                if (buildings[i] is IPlantToGrowSettable s && !buildings[i].Destroyed)
                    s.SetPlantDefToGrow(plantDef);
            }
        }
    }

    // -------------------------------------------------------------------------
    // 16. kt.chillout — FloatMenuOptionProvider_Swim + FloatMenuOptionProvider_ChillOut
    // -------------------------------------------------------------------------
    [MpCompatFor("kt.chillout")]
    internal class FieldV2Wave3bChillOut
    {
        private static FieldInfo fSwimPawn, fSwimJob;
        private static FieldInfo fChillPawn, fChillThing;

        public FieldV2Wave3bChillOut(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bChillOut);
            MP.RegisterSyncMethod(me, nameof(SyncSwimOrder));
            MP.RegisterSyncMethod(me, nameof(SyncChillOutOrder));

            var tSwim = AccessTools.TypeByName("FloatMenuOptionProvider_Swim");
            if (tSwim != null)
            {
                var mSwim = MpMethodUtil.GetLambda(tSwim, "GetSingleOption", lambdaOrdinal: 0);
                if (mSwim != null)
                {
                    fSwimPawn = AccessTools.Field(mSwim.DeclaringType, "pawn");
                    fSwimJob = AccessTools.Field(mSwim.DeclaringType, "job");
                    Track2SMF.Patch(mSwim, me, prefix: nameof(PreSwimAction), label: "Wave3B ChillOut Swim");
                }
            }

            var tChill = AccessTools.TypeByName("FloatMenuOptionProvider_ChillOut");
            if (tChill != null)
            {
                var mChill = MpMethodUtil.GetLambda(tChill, "GetSingleOptionFor", lambdaOrdinal: 3);
                if (mChill != null)
                {
                    fChillPawn = AccessTools.Field(mChill.DeclaringType, "pawn");
                    fChillThing = AccessTools.Field(mChill.DeclaringType, "thing");
                    Track2SMF.Patch(mChill, me, prefix: nameof(PreChillAction), label: "Wave3B ChillOut Engage");
                }
            }
        }

        private static bool PreSwimAction(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var pawn = fSwimPawn?.GetValue(__instance) as Pawn;
            var job = fSwimJob?.GetValue(__instance) as Job;
            if (pawn == null || job == null || !job.targetA.IsValid) return true;

            var cells = new List<IntVec3> { job.targetA.Cell };
            if (job.targetQueueA != null)
            {
                for (int i = 0; i < job.targetQueueA.Count; i++)
                    cells.Add(job.targetQueueA[i].Cell);
            }
            SyncSwimOrder(pawn, cells);
            return false;
        }

        private static void SyncSwimOrder(Pawn pawn, List<IntVec3> cells)
        {
            if (pawn == null || pawn.Destroyed || pawn.Dead || cells == null || cells.Count == 0) return;
            var job = JobMaker.MakeJob(JobDefOf.GoSwimming, cells[0]);
            job.targetQueueA = new List<LocalTargetInfo>();
            for (int i = 1; i < cells.Count; i++)
                job.targetQueueA.Add(cells[i]);
            job.locomotionUrgency = LocomotionUrgency.Walk;
            job.playerForced = true;
            pawn.jobs?.StartJob(job, JobCondition.InterruptForced, job.jobGiver);
        }

        private static bool PreChillAction(object __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var pawn = fChillPawn?.GetValue(__instance) as Pawn;
            var thing = fChillThing?.GetValue(__instance) as Thing;
            if (pawn == null || thing == null) return true;
            SyncChillOutOrder(pawn, thing);
            return false;
        }

        private static void SyncChillOutOrder(Pawn pawn, Thing thing)
        {
            if (pawn == null || pawn.Destroyed || pawn.Dead || thing == null || thing.Destroyed) return;
            JoyGiverDef joyDef = null;
            var defs = DefDatabase<JoyGiverDef>.AllDefsListForReading;
            for (int i = 0; i < defs.Count; i++)
            {
                var gd = defs[i];
                if (gd.Worker is JoyGiver_InteractBuilding && gd.thingDefs != null && gd.thingDefs.Contains(thing.def))
                {
                    joyDef = gd;
                    break;
                }
            }
            if (joyDef?.Worker is not JoyGiver_InteractBuilding worker) return;
            var tryGive = AccessTools.Method(worker.GetType(), "TryGivePlayJob", new[] { typeof(Pawn), typeof(Thing) });
            if (tryGive == null) return;
            if (tryGive.Invoke(worker, new object[] { pawn, thing }) is not Job joyJob) return;
            joyJob.playerForced = true;
            joyJob.count = 756559690;
            pawn.jobs?.ClearQueuedJobs();
            pawn.jobs?.TryTakeOrderedJob(joyJob, JobTag.SatisfyingNeeds);
        }
    }

    // -------------------------------------------------------------------------
    // 17. sk.injectorimplant — HediffComp_InjectorStorage downed TryInject sync
    // -------------------------------------------------------------------------
    [MpCompatFor("sk.injectorimplant")]
    internal class FieldV2Wave3bInjectorImplant
    {
        private static Type tComp;
        private static PropertyInfo pFirstStored;
        private static MethodInfo mTryInject, mGetBlockReason;
        private static FieldInfo fInjectSound;

        public FieldV2Wave3bInjectorImplant(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bInjectorImplant);
            tComp = AccessTools.TypeByName("Injector_Implant.HediffComp_InjectorStorage");
            if (tComp == null) return;

            pFirstStored = AccessTools.Property(tComp, "FirstStored");
            mTryInject = AccessTools.DeclaredMethod(tComp, "TryInject", Type.EmptyTypes);
            var tUtil = AccessTools.TypeByName("Injector_Implant.InjectorUtility");
            if (tUtil != null)
                mGetBlockReason = AccessTools.Method(tUtil, "GetInjectBlockReason", new[] { typeof(Pawn), typeof(ThingDef) });
            var tDefOf = AccessTools.TypeByName("Injector_Implant.InjectorImplantDefOf");
            if (tDefOf != null)
                fInjectSound = AccessTools.Field(tDefOf, "InjectorImplant_InjectSound");

            MP.RegisterSyncMethod(me, nameof(SyncDownedInject));

            Track2SMF.Patch(
                AccessTools.DeclaredMethod(tComp, "InjectFromGizmo"),
                me,
                prefix: nameof(PreInjectFromGizmo),
                label: "Wave3B InjectorImplant InjectFromGizmo");
        }

        private static bool PreInjectFromGizmo(HediffComp __instance)
        {
            if (!Wave3aUtil.InMpUi() || __instance == null) return true;
            var pawn = __instance.Pawn;
            if (pawn == null || !pawn.Spawned || !pawn.Downed) return true;

            var firstStored = pFirstStored?.GetValue(__instance, null) as Thing;
            if (firstStored == null) return false;

            if (mGetBlockReason != null)
            {
                var block = mGetBlockReason.Invoke(null, new object[] { pawn, firstStored.def }) as string;
                if (block != null)
                {
                    Messages.Message(block, pawn, MessageTypeDefOf.RejectInput, historical: false);
                    return false;
                }
            }

            SyncDownedInject(pawn, __instance.parent.loadID);
            return false;
        }

        private static void SyncDownedInject(Pawn pawn, int hediffLoadId)
        {
            if (pawn == null || pawn.Destroyed || !pawn.Spawned || !pawn.Downed || mTryInject == null) return;
            var hediffs = pawn.health?.hediffSet?.hediffs;
            if (hediffs == null) return;

            for (int i = 0; i < hediffs.Count; i++)
            {
                if (hediffs[i] is HediffWithComps hwc && hwc.loadID == hediffLoadId)
                {
                    var comps = hwc.comps;
                    if (comps == null) return;
                    for (int c = 0; c < comps.Count; c++)
                    {
                        if (tComp.IsInstanceOfType(comps[c]))
                        {
                            var firstStored = pFirstStored?.GetValue(comps[c], null) as Thing;
                            if (firstStored == null) return;
                            if (mGetBlockReason != null && mGetBlockReason.Invoke(null, new object[] { pawn, firstStored.def }) != null)
                                return;
                            var maker = new TargetInfo(pawn.Position, pawn.Map);
                            if ((bool)mTryInject.Invoke(comps[c], null))
                            {
                                if (fInjectSound?.GetValue(null) is SoundDef snd)
                                    snd.PlayOneShot(SoundInfo.InMap(maker));
                            }
                            return;
                        }
                    }
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // 18. redacted.segmentum.warrantofthevoid — Multifaction Faction.OfPlayer push in WarrantTimer
    // -------------------------------------------------------------------------
    [MpCompatFor("redacted.segmentum.warrantofthevoid")]
    internal class FieldV2Wave3bWarrantOfTheVoid
    {
        private static FieldInfo fQuestFired, fStartTick;

        public FieldV2Wave3bWarrantOfTheVoid(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bWarrantOfTheVoid);
            var t = AccessTools.TypeByName("seg.Seg_WOTV_WarrantTimer");
            if (t == null) return;

            fQuestFired = AccessTools.Field(t, "questFired");
            fStartTick = AccessTools.Field(t, "startTick");

            Track2SMF.Patch(
                AccessTools.DeclaredMethod(t, "GameComponentTick"),
                me,
                prefix: nameof(PreTick),
                finalizer: nameof(FinTick),
                label: "Wave3B WOTV WarrantTimer.GameComponentTick");
        }

        private static bool PreTick(object __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance == null || fQuestFired == null || fStartTick == null) return true;
            if ((bool)fQuestFired.GetValue(__instance)) return false;
            int start = (int)fStartTick.GetValue(__instance);
            if (start < 0 || Find.TickManager.TicksGame - start < 1800000) return false;

            var realFacs = Track2SMF.RealPlayerFactions();
            for (int i = 0; i < realFacs.Count; i++)
            {
                var f = realFacs[i];
                if (f.def?.defName == "Seg_WOTV_PlayerRT")
                {
                    FullCust3.Push(null, f);
                    __state = true;
                    return true;
                }
            }
            return false;
        }

        private static void FinTick(bool __state)
        {
            if (__state) FullCust3.Pop(null);
        }
    }

    // -------------------------------------------------------------------------
    // 19. arylice.rimworld.automaticstumpchopping — Host-sync sim-affecting settings
    // -------------------------------------------------------------------------
    [MpCompatFor("arylice.rimworld.automaticstumpchopping")]
    internal class FieldV2Wave3bAutoStumpChopping
    {
        private static PropertyInfo pSettings;
        private static FieldInfo fCutStump, fCutBlight, fAllStumps, fFullTrees, fFullCrops;

        public FieldV2Wave3bAutoStumpChopping(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bAutoStumpChopping);
            var tMod = AccessTools.TypeByName("ARY_AutomaticStumpChopping.ARYASC_ModMain_DrawMenu");
            var tSet = AccessTools.TypeByName("ARY_AutomaticStumpChopping.ARYASC_Settings");
            if (tMod == null || tSet == null) return;

            pSettings = AccessTools.Property(tMod, "settings");
            fCutStump = AccessTools.Field(tSet, "ARYASC_enable_cut_stump");
            fCutBlight = AccessTools.Field(tSet, "ARYASC_enable_cut_blight");
            fAllStumps = AccessTools.Field(tSet, "ARYASC_enable_AllStumpsChop");
            fFullTrees = AccessTools.Field(tSet, "ARYASC_enable_FullyGrownTreesChop");
            fFullCrops = AccessTools.Field(tSet, "ARYASC_enable_FullyGrownCropsChop");

            Track2SMF.Patch(
                AccessTools.DeclaredMethod(typeof(Game), "ExposeSmallComponents"),
                me,
                postfix: nameof(PostGameExposeData),
                label: "Wave3B AutoStumpChopping Game.ExposeSmallComponents settings sync");
        }

        private static void PostGameExposeData()
        {
            if (!MP.IsInMultiplayer || pSettings == null) return;
            var s = pSettings.GetValue(null, null);
            if (s == null) return;
            if (Scribe.mode != LoadSaveMode.Saving && Scribe.mode != LoadSaveMode.LoadingVars) return;
            if (Scribe.mode == LoadSaveMode.LoadingVars && Scribe.loader?.curXmlParent?["mpCompat_aryasc_cutBlight"] == null)
                return;

            bool vStump = (bool)fCutStump.GetValue(s);
            bool vBlight = (bool)fCutBlight.GetValue(s);
            bool vAll = (bool)fAllStumps.GetValue(s);
            bool vTrees = (bool)fFullTrees.GetValue(s);
            bool vCrops = (bool)fFullCrops.GetValue(s);

            Scribe_Values.Look(ref vStump, "mpCompat_aryasc_cutStump", true, forceSave: true);
            Scribe_Values.Look(ref vBlight, "mpCompat_aryasc_cutBlight", false, forceSave: true);
            Scribe_Values.Look(ref vAll, "mpCompat_aryasc_allStumps", true, forceSave: true);
            Scribe_Values.Look(ref vTrees, "mpCompat_aryasc_fullTrees", false, forceSave: true);
            Scribe_Values.Look(ref vCrops, "mpCompat_aryasc_fullCrops", false, forceSave: true);

            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                fCutStump.SetValue(s, vStump);
                fCutBlight.SetValue(s, vBlight);
                fAllStumps.SetValue(s, vAll);
                fFullTrees.SetValue(s, vTrees);
                fFullCrops.SetValue(s, vCrops);
            }
        }
    }

    // -------------------------------------------------------------------------
    // 20. mlie.dressfortheweather — Host-sync RaidersComePrepared + Apparel/Replaceable filters
    // -------------------------------------------------------------------------
    [MpCompatFor("mlie.dressfortheweather")]
    internal class FieldV2Wave3bDressForTheWeather
    {
        private static PropertyInfo pSettings, pApparelFilter, pReplaceableFilter;
        private static FieldInfo fRaidersPrepared;
        private static MethodInfo mInitPairs;
        private static ThingFilter scribeApparelTmp, scribeReplaceableTmp;

        public FieldV2Wave3bDressForTheWeather(ModContentPack mod)
        {
            var me = typeof(FieldV2Wave3bDressForTheWeather);
            var tUtil = AccessTools.TypeByName("DressForTheWeather.PawnsArriveUtilities");
            var tSet = AccessTools.TypeByName("DressForTheWeather.DressForTheWeatherSettings");
            if (tUtil == null || tSet == null) return;

            pSettings = AccessTools.Property(tUtil, "Settings");
            mInitPairs = AccessTools.DeclaredMethod(tUtil, "InitializeApparelPairs", Type.EmptyTypes);
            fRaidersPrepared = AccessTools.Field(tSet, "RaidersComePrepared");
            pApparelFilter = AccessTools.Property(tSet, "ApparelFilter");
            pReplaceableFilter = AccessTools.Property(tSet, "ReplaceableFilter");

            Track2SMF.Patch(
                AccessTools.DeclaredMethod(typeof(Game), "ExposeSmallComponents"),
                me,
                postfix: nameof(PostGameExposeData),
                label: "Wave3B DressForTheWeather Game.ExposeSmallComponents settings sync");

            Track2SMF.RegisterFinalize(() =>
            {
                if (!MP.IsInMultiplayer) return;
                try { mInitPairs?.Invoke(null, null); }
                catch { }
            });

            Track2SMF.RegisterReset(() =>
            {
                scribeApparelTmp = null;
                scribeReplaceableTmp = null;
            });
        }

        private static void PostGameExposeData()
        {
            if (!MP.IsInMultiplayer || pSettings == null) return;
            object s;
            try { s = pSettings.GetValue(null, null); }
            catch { return; }
            if (s == null) return;

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                bool vRaiders = (bool)fRaidersPrepared.GetValue(s);
                Scribe_Values.Look(ref vRaiders, "mpCompat_dftw_raiders", false, forceSave: true);
                scribeApparelTmp = pApparelFilter?.GetValue(s, null) as ThingFilter;
                scribeReplaceableTmp = pReplaceableFilter?.GetValue(s, null) as ThingFilter;
                Scribe_Deep.Look(ref scribeApparelTmp, "mpCompat_dftw_apparelFilter");
                Scribe_Deep.Look(ref scribeReplaceableTmp, "mpCompat_dftw_replaceableFilter");
                scribeApparelTmp = null;
                scribeReplaceableTmp = null;
            }
            else if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                if (Scribe.loader?.curXmlParent?["mpCompat_dftw_raiders"] != null)
                {
                    bool vRaiders = false;
                    Scribe_Values.Look(ref vRaiders, "mpCompat_dftw_raiders", false, forceSave: true);
                    fRaidersPrepared.SetValue(s, vRaiders);
                }
                scribeApparelTmp = null;
                scribeReplaceableTmp = null;
                if (Scribe.loader?.curXmlParent?["mpCompat_dftw_apparelFilter"] != null)
                {
                    Scribe_Deep.Look(ref scribeApparelTmp, "mpCompat_dftw_apparelFilter");
                    if (scribeApparelTmp != null)
                        pApparelFilter?.SetValue(s, scribeApparelTmp, null);
                }
                if (Scribe.loader?.curXmlParent?["mpCompat_dftw_replaceableFilter"] != null)
                {
                    Scribe_Deep.Look(ref scribeReplaceableTmp, "mpCompat_dftw_replaceableFilter");
                    if (scribeReplaceableTmp != null)
                        pReplaceableFilter?.SetValue(s, scribeReplaceableTmp, null);
                }
            }
            else if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                scribeApparelTmp = null;
                scribeReplaceableTmp = null;
                try { mInitPairs?.Invoke(null, null); }
                catch { }
            }
        }
    }
}
