using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Gameplay / caravan / research / policy / vehicle / combat MP desync fixes from the 1.7 modpack audit.
    /// Covers:
    ///   - ferny.easycaravanformation (Instant Caravan: non-debug synced instant caravan formation)
    ///   - cruesoe.semirandompfork.continued (Semi Random Research: P-Fork Continued)
    ///   - shengchipangxieyaotuke.vehiclesatwork (Vehicles at Work: parking lot, Wheels.Set, Dialog_Drivers)
    ///   - klopkot.targetpriority (KlopKots Target Priority: Comp_TrgPrior gizmo writes)
    ///   - skyl3lazer.apparelpolicybuilder (Apparel Policy Builder: Ruleset.ApplyTo filter writes)
    ///   - vc.savestorytellersettings (Save Storyteller Settings: host-only synced Difficulty preset load)
    ///   - seohyeon.bestdrugpolicy (Safe Drug Policy Generator: synced Add to current save + shared def guard)
    /// </summary>
    internal static class AuditGameplayUtil
    {
        public const string Tag = "[MPCompat - AuditGameplay] ";

        public static void Ok(string mod, string detail) => Log.Message(Tag + mod + ": " + detail);
        public static void Warn(string mod, string detail) => Log.Warning(Tag + mod + ": " + detail);
        public static void Fail(string mod, string detail, Exception e) => Log.Error(Tag + mod + ": " + detail + " failed: " + e);
    }

    // -------------------------------------------------------------------------
    // 1. Instant Caravan (ferny.EasyCaravanFormation)
    // Dialog_FormCaravan_TrySend_Patch.Prefix calls Dialog_FormCaravan.DebugTryFormCaravanInstantly(),
    // which MP routes to CaravanFormingSession.DebugTryFormCaravanInstantly() marked [SyncMethod(debugOnly = true)].
    // Non-dev players are blocked from debug sync methods in co-op.
    // Fix: intercept the mod's Prefix in MP and route non-reform instant caravan formation through a non-debug
    // SyncMethod SyncInstantForm(Map, int) that looks up the active CaravanFormingSession and executes
    // PrepareDummyDialog().DebugTryFormCaravanInstantly() + Remove() deterministically on every PC.
    // -------------------------------------------------------------------------
    [MpCompatFor("ferny.EasyCaravanFormation")]
    public class AuditEasyCaravanFormation
    {
        private static Type proxyType, sessionType;
        private static FieldInfo proxySessionIdField, sessionFactionField, sessionReformField, sessionManagerField;
        private static MethodInfo mpCompMethod, getFirstWithIdMethod, prepareDummyDialogMethod, removeSessionMethod, tryFormAndSendMethod;
        private static bool canSyncInstant;

        public AuditEasyCaravanFormation(ModContentPack mod)
        {
            try
            {
                var patchType = AccessTools.TypeByName("EasyCaravanFormation.Dialog_FormCaravan_TrySend_Patch");
                var modPrefix = patchType == null ? null : AccessTools.Method(patchType, "Prefix", new[] { typeof(Dialog_FormCaravan) });
                if (modPrefix == null)
                {
                    AuditGameplayUtil.Warn("Instant Caravan", "Dialog_FormCaravan_TrySend_Patch.Prefix not found, skipping");
                    return;
                }

                proxyType = AccessTools.TypeByName("Multiplayer.Client.CaravanFormingProxy");
                sessionType = AccessTools.TypeByName("Multiplayer.Client.CaravanFormingSession");
                var extType = AccessTools.TypeByName("Multiplayer.Client.Extensions");
                var mapCompType = AccessTools.TypeByName("Multiplayer.Client.MultiplayerMapComp");
                var sessionMgrType = AccessTools.TypeByName("Multiplayer.Client.Persistent.SessionManager");

                proxySessionIdField = proxyType == null ? null : AccessTools.Field(proxyType, "originalSessionId");
                sessionFactionField = sessionType == null ? null : AccessTools.Field(sessionType, "faction");
                sessionReformField = sessionType == null ? null : AccessTools.Field(sessionType, "reform");
                sessionManagerField = mapCompType == null ? null : AccessTools.Field(mapCompType, "sessionManager");

                mpCompMethod = extType == null ? null : AccessTools.Method(extType, "MpComp", new[] { typeof(Map) });
                getFirstWithIdMethod = null;
                if (sessionMgrType != null)
                {
                    foreach (var m in sessionMgrType.GetMethods(AccessTools.all))
                    {
                        if (!m.IsGenericMethod && m.Name == "GetFirstWithId")
                        {
                            var ps = m.GetParameters();
                            if (ps.Length == 1 && ps[0].ParameterType == typeof(int))
                            {
                                getFirstWithIdMethod = m;
                                break;
                            }
                        }
                    }
                }
                prepareDummyDialogMethod = sessionType == null ? null : AccessTools.DeclaredMethod(sessionType, "PrepareDummyDialog");
                removeSessionMethod = sessionType == null ? null : AccessTools.DeclaredMethod(sessionType, "Remove");
                tryFormAndSendMethod = sessionType == null ? null : AccessTools.DeclaredMethod(sessionType, "TryFormAndSendCaravan");

                canSyncInstant = proxyType != null && sessionType != null
                    && proxySessionIdField != null && sessionFactionField != null && sessionReformField != null && sessionManagerField != null
                    && mpCompMethod != null && getFirstWithIdMethod != null && prepareDummyDialogMethod != null && removeSessionMethod != null;

                if (canSyncInstant)
                    MP.RegisterSyncMethod(typeof(AuditEasyCaravanFormation), nameof(SyncInstantForm)).CancelIfAnyArgNull();

                MpCompat.harmony.Patch(modPrefix, prefix: new HarmonyMethod(typeof(AuditEasyCaravanFormation), nameof(PreModTrySend)));
                AuditGameplayUtil.Ok("Instant Caravan", canSyncInstant
                    ? "non-debug synced instant caravan formation registered"
                    : "fallback active (skipping debug-only instant caravan in MP)");
            }
            catch (Exception e)
            {
                AuditGameplayUtil.Fail("Instant Caravan", "setup", e);
            }
        }

        private static object FindSession(Map map, int sessionId)
        {
            if (map == null || !canSyncInstant) return null;
            var mpComp = mpCompMethod.Invoke(null, new object[] { map });
            if (mpComp == null) return null;
            var mgr = sessionManagerField.GetValue(mpComp);
            if (mgr == null) return null;
            var sess = getFirstWithIdMethod.Invoke(mgr, new object[] { sessionId });
            return sess != null && sessionType.IsInstanceOfType(sess) ? sess : null;
        }

        private static bool PreModTrySend(Dialog_FormCaravan __0, ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            if (!MP.InInterface)
                return true;

            // If we couldn't resolve MP's session internals, cleanly skip the mod's Prefix so vanilla synced TryFormAndSendCaravan runs.
            if (!canSyncInstant || __0 == null || !proxyType.IsInstanceOfType(__0))
            {
                __result = true;
                return false;
            }

            // Reforming a caravan is already instant and handles map removal via TryReformCaravan.
            int sessionId = (int)proxySessionIdField.GetValue(__0);
            var localSession = FindSession(__0.map, sessionId);
            if (localSession == null || (bool)sessionReformField.GetValue(localSession))
            {
                __result = true;
                return false;
            }

            // Hostile threats active: fall back to vanilla synced TryFormAndSendCaravan.
            if (GenHostility.AnyHostileActiveThreatToPlayer(__0.map, false, false))
            {
                __result = true;
                return false;
            }

            // Send non-debug synced command; do NOT close the window locally until session.Remove() closes the proxy on all PCs.
            SyncInstantForm(__0.map, sessionId);
            __result = false;
            return false;
        }

        private static void SyncInstantForm(Map map, int sessionId)
        {
            var session = FindSession(map, sessionId);
            if (session == null)
                return;

            var sessionFaction = sessionFactionField.GetValue(session) as Faction;
            if (sessionFaction != null && sessionFaction != Faction.OfPlayer)
                return;

            // Authoritative re-check on sim tick: if threats appeared in transit, fall back to normal caravan formation.
            if (GenHostility.AnyHostileActiveThreatToPlayer(map, false, false))
            {
                tryFormAndSendMethod?.Invoke(session, null);
                return;
            }

            var dummy = prepareDummyDialogMethod.Invoke(session, null) as Dialog_FormCaravan;
            if (dummy != null && dummy.DebugTryFormCaravanInstantly())
                removeSessionMethod.Invoke(session, null);
        }
    }

    // -------------------------------------------------------------------------
    // 2. Semi Random Research: P-Fork Continued (cruesoe.semirandompfork.continued)
    // ResearchTracker and ResearchSnoozeTracker are WorldComponents mutated directly from
    // MainTabWindow_NextResearch and ResearchTabWindowSwitcher on the clicking PC only.
    // Fix: intercept UI-context calls (MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand)
    // and route through static SyncMethods that look up the WorldComponents on every PC.
    // -------------------------------------------------------------------------
    [MpCompatFor("cruesoe.semirandompfork.continued")]
    public class AuditSemiRandomResearch
    {
        private static Type trackerType, snoozeType;
        private static MethodInfo setCurrentByKeyM, setCurrentM, rerollByKeyM, rerollM, pauseM, resumeM;
        private static MethodInfo autoPickNowM, forceAutoCheckM, notifyTabOpenedM, getAvailableM, peekAvailableM;
        private static FieldInfo tabOpenedField;
        private static MethodInfo snoozeGetM, snoozeRefusalM, trySnoozeM, unsnoozeM;

        public AuditSemiRandomResearch(ModContentPack mod)
        {
            try
            {
                trackerType = AccessTools.TypeByName("CM_Semi_Random_Research.ResearchTracker");
                snoozeType = AccessTools.TypeByName("CM_Semi_Random_Research.ResearchSnoozeTracker");
                if (trackerType == null)
                {
                    AuditGameplayUtil.Warn("Semi Random Research", "ResearchTracker type not found, skipping");
                    return;
                }

                setCurrentByKeyM = AccessTools.Method(trackerType, "SetCurrentProjectByKey", new[] { typeof(ResearchProjectDef), typeof(string) });
                setCurrentM = AccessTools.Method(trackerType, "SetCurrentProject", new[] { typeof(ResearchProjectDef), typeof(KnowledgeCategoryDef) });
                rerollByKeyM = AccessTools.Method(trackerType, "RerollByKey", new[] { typeof(string) });
                rerollM = AccessTools.Method(trackerType, "Reroll", Type.EmptyTypes);
                pauseM = AccessTools.Method(trackerType, "PauseResearch", new[] { typeof(ResearchProjectDef) });
                resumeM = AccessTools.Method(trackerType, "ResumeResearch", new[] { typeof(ResearchProjectDef) });
                autoPickNowM = AccessTools.Method(trackerType, "AutoPickNow", Type.EmptyTypes);
                forceAutoCheckM = AccessTools.Method(trackerType, "ForceAutoReseachCheckNextTick", Type.EmptyTypes);
                notifyTabOpenedM = AccessTools.Method(trackerType, "NotifyResearchTabOpened", Type.EmptyTypes);
                tabOpenedField = AccessTools.Field(trackerType, "researchTabOpened");
                getAvailableM = AccessTools.Method(trackerType, "GetCurrentlyAvailableProjects", Type.EmptyTypes);
                peekAvailableM = AccessTools.Method(trackerType, "PeekAvailableProjects", Type.EmptyTypes);

                if (snoozeType != null)
                {
                    snoozeGetM = AccessTools.Method(snoozeType, "Get", Type.EmptyTypes);
                    snoozeRefusalM = AccessTools.Method(snoozeType, "SnoozeRefusal", new[] { typeof(ResearchProjectDef) });
                    trySnoozeM = AccessTools.Method(snoozeType, "TrySnooze", new[] { typeof(ResearchProjectDef) });
                    unsnoozeM = AccessTools.Method(snoozeType, "Unsnooze", new[] { typeof(ResearchProjectDef) });
                }

                var harmony = MpCompat.harmony;
                int patched = 0;

                if (setCurrentByKeyM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditSemiRandomResearch), nameof(SyncSetCurrentProjectByKey));
                    harmony.Patch(setCurrentByKeyM, prefix: new HarmonyMethod(typeof(AuditSemiRandomResearch), nameof(PreSetCurrentProjectByKey)));
                    patched++;
                }
                if (setCurrentM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditSemiRandomResearch), nameof(SyncSetCurrentProject));
                    harmony.Patch(setCurrentM, prefix: new HarmonyMethod(typeof(AuditSemiRandomResearch), nameof(PreSetCurrentProject)));
                    patched++;
                }
                if (rerollByKeyM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditSemiRandomResearch), nameof(SyncRerollByKey));
                    harmony.Patch(rerollByKeyM, prefix: new HarmonyMethod(typeof(AuditSemiRandomResearch), nameof(PreRerollByKey)));
                    patched++;
                }
                if (rerollM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditSemiRandomResearch), nameof(SyncReroll));
                    harmony.Patch(rerollM, prefix: new HarmonyMethod(typeof(AuditSemiRandomResearch), nameof(PreReroll)));
                    patched++;
                }
                if (pauseM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditSemiRandomResearch), nameof(SyncPauseResearch)).CancelIfAnyArgNull();
                    harmony.Patch(pauseM, prefix: new HarmonyMethod(typeof(AuditSemiRandomResearch), nameof(PrePauseResearch)));
                    patched++;
                }
                if (resumeM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditSemiRandomResearch), nameof(SyncResumeResearch)).CancelIfAnyArgNull();
                    harmony.Patch(resumeM, prefix: new HarmonyMethod(typeof(AuditSemiRandomResearch), nameof(PreResumeResearch)));
                    patched++;
                }
                if (autoPickNowM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditSemiRandomResearch), nameof(SyncAutoPickNow));
                    harmony.Patch(autoPickNowM, prefix: new HarmonyMethod(typeof(AuditSemiRandomResearch), nameof(PreAutoPickNow)));
                    patched++;
                }
                if (forceAutoCheckM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditSemiRandomResearch), nameof(SyncForceAutoCheck));
                    harmony.Patch(forceAutoCheckM, prefix: new HarmonyMethod(typeof(AuditSemiRandomResearch), nameof(PreForceAutoCheck)));
                    patched++;
                }
                if (notifyTabOpenedM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditSemiRandomResearch), nameof(SyncNotifyTabOpened));
                    harmony.Patch(notifyTabOpenedM, prefix: new HarmonyMethod(typeof(AuditSemiRandomResearch), nameof(PreNotifyTabOpened)));
                    patched++;
                }
                if (getAvailableM != null && peekAvailableM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditSemiRandomResearch), nameof(SyncRefreshAvailableProjects));
                    harmony.Patch(getAvailableM, prefix: new HarmonyMethod(typeof(AuditSemiRandomResearch), nameof(PreGetCurrentlyAvailableProjects)));
                    patched++;
                }
                if (trySnoozeM != null && snoozeGetM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditSemiRandomResearch), nameof(SyncTrySnooze)).CancelIfAnyArgNull();
                    harmony.Patch(trySnoozeM, prefix: new HarmonyMethod(typeof(AuditSemiRandomResearch), nameof(PreTrySnooze)));
                    patched++;
                }
                if (unsnoozeM != null && snoozeGetM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditSemiRandomResearch), nameof(SyncUnsnooze)).CancelIfAnyArgNull();
                    harmony.Patch(unsnoozeM, prefix: new HarmonyMethod(typeof(AuditSemiRandomResearch), nameof(PreUnsnooze)));
                    patched++;
                }

                AuditGameplayUtil.Ok("Semi Random Research", $"synced {patched} UI state methods on ResearchTracker/ResearchSnoozeTracker");
            }
            catch (Exception e)
            {
                AuditGameplayUtil.Fail("Semi Random Research", "setup", e);
            }
        }

        private static bool ShouldInterceptUi() => MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand;
        private static bool IsSrrFeatureEnabled() => !SemiRandomResearchCompat.Active || SemiRandomResearchCompat.IsFeatureEnabled();
        private static object GetTracker() => Find.World?.GetComponent(trackerType);
        private static object GetSnoozeTracker() => snoozeGetM?.Invoke(null, null);

        private static bool PrepareSyncedFactionContext()
        {
            if (!IsSrrFeatureEnabled()) return false;
            var f = Faction.OfPlayerSilentFail;
            if (f == null || !f.IsPlayer || TribalsEraStore.IsSpectator(f)) return false;
            TribalsEraStore.Ensure();
            GameComponent_SrrMp.Instance?.SwapToFaction(f);
            return true;
        }

        private static bool PreSetCurrentProjectByKey(ResearchProjectDef newCurrentProject, string typeKey)
        {
            if (!ShouldInterceptUi()) return true;
            if (!IsSrrFeatureEnabled()) return false;
            SyncSetCurrentProjectByKey(newCurrentProject, typeKey);
            return false;
        }
        private static void SyncSetCurrentProjectByKey(ResearchProjectDef proj, string typeKey)
        {
            if (!PrepareSyncedFactionContext()) return;
            var t = GetTracker();
            if (t != null) setCurrentByKeyM.Invoke(t, new object[] { proj, typeKey });
        }

        private static bool PreSetCurrentProject(ResearchProjectDef newCurrentProject, KnowledgeCategoryDef type)
        {
            if (!ShouldInterceptUi()) return true;
            if (!IsSrrFeatureEnabled()) return false;
            SyncSetCurrentProject(newCurrentProject, type);
            return false;
        }
        private static void SyncSetCurrentProject(ResearchProjectDef proj, KnowledgeCategoryDef type)
        {
            if (!PrepareSyncedFactionContext()) return;
            var t = GetTracker();
            if (t != null) setCurrentM.Invoke(t, new object[] { proj, type });
        }

        private static bool PreRerollByKey(string typeKey)
        {
            if (!ShouldInterceptUi()) return true;
            if (!IsSrrFeatureEnabled()) return false;
            SyncRerollByKey(typeKey);
            return false;
        }
        private static void SyncRerollByKey(string typeKey)
        {
            if (!PrepareSyncedFactionContext()) return;
            var t = GetTracker();
            if (t != null && typeKey != null) rerollByKeyM.Invoke(t, new object[] { typeKey });
        }

        private static bool PreReroll()
        {
            if (!ShouldInterceptUi()) return true;
            if (!IsSrrFeatureEnabled()) return false;
            SyncReroll();
            return false;
        }
        private static void SyncReroll()
        {
            if (!PrepareSyncedFactionContext()) return;
            var t = GetTracker();
            if (t != null) rerollM.Invoke(t, null);
        }

        private static bool PrePauseResearch(ResearchProjectDef project)
        {
            if (!ShouldInterceptUi()) return true;
            if (!IsSrrFeatureEnabled()) return false;
            if (project != null) SyncPauseResearch(project);
            return false;
        }
        private static void SyncPauseResearch(ResearchProjectDef project)
        {
            if (!PrepareSyncedFactionContext()) return;
            var t = GetTracker();
            if (t != null && project != null) pauseM.Invoke(t, new object[] { project });
        }

        private static bool PreResumeResearch(ResearchProjectDef project)
        {
            if (!ShouldInterceptUi()) return true;
            if (!IsSrrFeatureEnabled()) return false;
            if (project != null) SyncResumeResearch(project);
            return false;
        }
        private static void SyncResumeResearch(ResearchProjectDef project)
        {
            if (!PrepareSyncedFactionContext()) return;
            var t = GetTracker();
            if (t != null && project != null) resumeM.Invoke(t, new object[] { project });
        }

        private static bool PreAutoPickNow()
        {
            if (!ShouldInterceptUi()) return true;
            if (!IsSrrFeatureEnabled()) return false;
            SyncAutoPickNow();
            return false;
        }
        private static void SyncAutoPickNow()
        {
            if (!PrepareSyncedFactionContext()) return;
            var t = GetTracker();
            if (t != null) autoPickNowM.Invoke(t, null);
        }

        private static bool PreForceAutoCheck()
        {
            if (!ShouldInterceptUi()) return true;
            if (!IsSrrFeatureEnabled()) return false;
            SyncForceAutoCheck();
            return false;
        }
        private static void SyncForceAutoCheck()
        {
            if (!PrepareSyncedFactionContext()) return;
            var t = GetTracker();
            if (t != null) forceAutoCheckM.Invoke(t, null);
        }

        private static bool PreNotifyTabOpened(object __instance)
        {
            if (!ShouldInterceptUi()) return true;
            if (!IsSrrFeatureEnabled()) return false;
            if (tabOpenedField != null && (bool)tabOpenedField.GetValue(__instance))
                return false;
            SyncNotifyTabOpened();
            return false;
        }
        private static void SyncNotifyTabOpened()
        {
            if (!PrepareSyncedFactionContext()) return;
            var t = GetTracker();
            if (t != null) notifyTabOpenedM.Invoke(t, null);
        }

        private static bool PreGetCurrentlyAvailableProjects(object __instance, ref List<ResearchProjectDef> __result)
        {
            if (!ShouldInterceptUi()) return true;
            __result = peekAvailableM.Invoke(__instance, null) as List<ResearchProjectDef> ?? new List<ResearchProjectDef>();
            if (IsSrrFeatureEnabled())
                SyncRefreshAvailableProjects();
            return false;
        }
        private static void SyncRefreshAvailableProjects()
        {
            if (!PrepareSyncedFactionContext()) return;
            var t = GetTracker();
            if (t != null) getAvailableM.Invoke(t, null);
        }

        private static bool PreTrySnooze(ResearchProjectDef def, ref string __result)
        {
            if (!ShouldInterceptUi()) return true;
            if (!IsSrrFeatureEnabled())
            {
                __result = null;
                return false;
            }
            var refusal = snoozeRefusalM?.Invoke(null, new object[] { def }) as string;
            if (refusal != null)
            {
                __result = refusal;
                return false;
            }
            if (def != null) SyncTrySnooze(def);
            __result = null;
            return false;
        }
        private static void SyncTrySnooze(ResearchProjectDef def)
        {
            if (!PrepareSyncedFactionContext()) return;
            var st = GetSnoozeTracker();
            if (st != null && def != null) trySnoozeM.Invoke(st, new object[] { def });
        }

        private static bool PreUnsnooze(ResearchProjectDef def)
        {
            if (!ShouldInterceptUi()) return true;
            if (!IsSrrFeatureEnabled()) return false;
            if (def != null) SyncUnsnooze(def);
            return false;
        }
        private static void SyncUnsnooze(ResearchProjectDef def)
        {
            if (!PrepareSyncedFactionContext()) return;
            var st = GetSnoozeTracker();
            if (st != null && def != null) unsnoozeM.Invoke(st, new object[] { def });
        }
    }

    // -------------------------------------------------------------------------
    // 3. Vehicles at Work (shengchipangxieyaotuke.vehiclesatwork)
    // Unsynced UI writes:
    //   a) WOR.Zone_ParkingLot.GetGizmos() float menu writes Zone_ParkingLot.vehicle directly.
    //   b) WOR.UI gizmo toggles call WOR.Wheels.Set(Pawn, bool?, bool?) directly.
    //   c) WOR.Dialog_Drivers.DoWindowContents() calls wheels.Use(v, make: true) and mutates
    //      VehicleUse.anyone / VehicleUse.drivers directly.
    // -------------------------------------------------------------------------
    [MpCompatFor("shengchipangxieyaotuke.vehiclesatwork")]
    public class AuditVehiclesAtWork
    {
        private static Type lotType, wheelsType, useType, dialogDriversType;
        private static FieldInfo lotVehicleField, wheelsUsesField, useAnyoneField, useDriversField, dialogVehicleField;
        private static MethodInfo wheelsOfM, wheelsUseM, wheelsSetM;

        private sealed class DriversSnapshot
        {
            public Pawn vehicle;
            public object wheels;
            public bool existed;
            public bool anyone;
            public List<Pawn> drivers;
        }

        public AuditVehiclesAtWork(ModContentPack mod)
        {
            try
            {
                lotType = AccessTools.TypeByName("WOR.Zone_ParkingLot");
                wheelsType = AccessTools.TypeByName("WOR.Wheels");
                useType = AccessTools.TypeByName("WOR.VehicleUse");
                dialogDriversType = AccessTools.TypeByName("WOR.Dialog_Drivers");

                var harmony = MpCompat.harmony;
                int patched = 0;

                // a) Parking lot vehicle assignment gizmo
                var lotGetGizmos = lotType == null ? null : AccessTools.Method(lotType, "GetGizmos");
                lotVehicleField = lotType == null ? null : AccessTools.Field(lotType, "vehicle");
                if (lotGetGizmos != null && lotVehicleField != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditVehiclesAtWork), nameof(SyncSetLotVehicle));
                    harmony.Patch(lotGetGizmos, postfix: new HarmonyMethod(typeof(AuditVehiclesAtWork), nameof(PostLotGetGizmos)) { priority = Priority.Last });
                    patched++;
                }

                // b) Wheels.Set(Pawn, bool?, bool?)
                wheelsOfM = wheelsType == null ? null : AccessTools.Method(wheelsType, "Of", new[] { typeof(Map) });
                wheelsUseM = wheelsType == null ? null : AccessTools.Method(wheelsType, "Use", new[] { typeof(Pawn), typeof(bool) });
                wheelsSetM = wheelsType == null ? null : AccessTools.Method(wheelsType, "Set", new[] { typeof(Pawn), typeof(bool?), typeof(bool?) });
                wheelsUsesField = wheelsType == null ? null : AccessTools.Field(wheelsType, "uses");

                if (wheelsOfM != null && wheelsSetM != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditVehiclesAtWork), nameof(SyncWheelsSet)).CancelIfAnyArgNull();
                    harmony.Patch(wheelsSetM, prefix: new HarmonyMethod(typeof(AuditVehiclesAtWork), nameof(PreWheelsSet)));
                    patched++;
                }

                // c) Dialog_Drivers.DoWindowContents(Rect)
                useAnyoneField = useType == null ? null : AccessTools.Field(useType, "anyone");
                useDriversField = useType == null ? null : AccessTools.Field(useType, "drivers");
                dialogVehicleField = dialogDriversType == null ? null : AccessTools.Field(dialogDriversType, "v");
                var doWindowM = dialogDriversType == null ? null : AccessTools.Method(dialogDriversType, "DoWindowContents", new[] { typeof(Rect) });
                if (doWindowM != null && wheelsOfM != null && wheelsUseM != null && wheelsUsesField != null
                    && useAnyoneField != null && useDriversField != null && dialogVehicleField != null)
                {
                    MP.RegisterSyncMethod(typeof(AuditVehiclesAtWork), nameof(SyncSetVehicleDrivers));
                    harmony.Patch(doWindowM,
                        prefix: new HarmonyMethod(typeof(AuditVehiclesAtWork), nameof(PreDriversWindow)),
                        finalizer: new HarmonyMethod(typeof(AuditVehiclesAtWork), nameof(FinalDriversWindow)));
                    patched++;
                }

                AuditGameplayUtil.Ok("Vehicles at Work", $"registered {patched}/3 sync patches (parking lot, Wheels.Set, Dialog_Drivers)");
            }
            catch (Exception e)
            {
                AuditGameplayUtil.Fail("Vehicles at Work", "setup", e);
            }
        }

        private static IEnumerable<Gizmo> PostLotGetGizmos(IEnumerable<Gizmo> __result, Zone __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null && FullCustN2.FromName(cmd.action, "Zone_ParkingLot"))
                {
                    var lot = __instance;
                    var origAction = cmd.action;
                    cmd.action = () =>
                    {
                        if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                        {
                            origAction();
                            return;
                        }

                        var windowsBefore = Find.WindowStack?.Windows?.Count ?? 0;
                        origAction();
                        var windows = Find.WindowStack?.Windows;
                        if (windows == null || windows.Count <= windowsBefore)
                            return;

                        if (windows[windows.Count - 1] is FloatMenu menu && menu.options != null)
                        {
                            foreach (var opt in menu.options)
                            {
                                if (opt?.action == null) continue;
                                var origOpt = opt.action;
                                opt.action = () =>
                                {
                                    if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                                    {
                                        origOpt();
                                        return;
                                    }
                                    var before = lotVehicleField.GetValue(lot) as Pawn;
                                    origOpt();
                                    var after = lotVehicleField.GetValue(lot) as Pawn;
                                    lotVehicleField.SetValue(lot, before);
                                    if (after != before)
                                        SyncSetLotVehicle(lot, after);
                                };
                            }
                        }
                    };
                }
                yield return g;
            }
        }

        private static void SyncSetLotVehicle(Zone lot, Pawn vehicle)
        {
            if (lot == null || !lotType.IsInstanceOfType(lot)) return;
            lotVehicleField.SetValue(lot, vehicle);
        }

        private static bool PreWheelsSet(Pawn v, bool? trips, bool? hauling)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;
            if (v != null)
                SyncWheelsSet(v, trips.HasValue, trips ?? false, hauling.HasValue, hauling ?? false);
            return false;
        }

        private static void SyncWheelsSet(Pawn vehicle, bool hasTrips, bool trips, bool hasHauling, bool hauling)
        {
            if (vehicle == null || vehicle.Destroyed || vehicle.Map == null) return;
            var wheels = wheelsOfM.Invoke(null, new object[] { vehicle.Map });
            if (wheels == null) return;
            wheelsSetM.Invoke(wheels, new object[] { vehicle, hasTrips ? (bool?)trips : null, hasHauling ? (bool?)hauling : null });
        }

        private static void PreDriversWindow(object __instance, out DriversSnapshot __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return;

            var v = dialogVehicleField.GetValue(__instance) as Pawn;
            if (v == null || v.Destroyed || v.Map == null)
                return;
            var wheels = wheelsOfM.Invoke(null, new object[] { v.Map });
            if (wheels == null)
                return;

            var use = wheelsUseM.Invoke(wheels, new object[] { v, false });
            if (use == null)
            {
                __state = new DriversSnapshot
                {
                    vehicle = v,
                    wheels = wheels,
                    existed = false,
                    anyone = true,
                    drivers = new List<Pawn>()
                };
            }
            else
            {
                var list = useDriversField.GetValue(use) as List<Pawn>;
                __state = new DriversSnapshot
                {
                    vehicle = v,
                    wheels = wheels,
                    existed = true,
                    anyone = (bool)useAnyoneField.GetValue(use),
                    drivers = list != null ? new List<Pawn>(list) : new List<Pawn>()
                };
            }
        }

        private static void FinalDriversWindow(DriversSnapshot __state)
        {
            if (__state == null)
                return;

            var afterUse = wheelsUseM.Invoke(__state.wheels, new object[] { __state.vehicle, false });
            if (afterUse == null)
                return;

            bool newAnyone = (bool)useAnyoneField.GetValue(afterUse);
            var afterList = useDriversField.GetValue(afterUse) as List<Pawn>;
            var newDrivers = afterList != null ? new List<Pawn>(afterList) : new List<Pawn>();

            bool changed = newAnyone != __state.anyone || !SamePawnList(__state.drivers, newDrivers);

            // Revert any local mutation (including auto-created VehicleUse) so state only changes inside the synced command.
            if (!__state.existed)
            {
                var usesList = wheelsUsesField.GetValue(__state.wheels) as IList;
                usesList?.Remove(afterUse);
            }
            else if (changed)
            {
                useAnyoneField.SetValue(afterUse, __state.anyone);
                if (afterList != null)
                {
                    afterList.Clear();
                    afterList.AddRange(__state.drivers);
                }
            }

            if (changed)
                SyncSetVehicleDrivers(__state.vehicle, newAnyone, newDrivers);
        }

        private static bool SamePawnList(List<Pawn> a, List<Pawn> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        private static void SyncSetVehicleDrivers(Pawn vehicle, bool anyone, List<Pawn> drivers)
        {
            if (vehicle == null || vehicle.Destroyed || vehicle.Map == null) return;
            var wheels = wheelsOfM.Invoke(null, new object[] { vehicle.Map });
            if (wheels == null) return;
            var use = wheelsUseM.Invoke(wheels, new object[] { vehicle, true });
            if (use == null) return;

            useAnyoneField.SetValue(use, anyone);
            if (useDriversField.GetValue(use) is List<Pawn> list)
            {
                list.Clear();
                if (!anyone && drivers != null)
                {
                    for (int i = 0; i < drivers.Count; i++)
                        if (drivers[i] != null && !list.Contains(drivers[i]))
                            list.Add(drivers[i]);
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // 4. KlopKots Target Priority (KlopKot.TargetPriority)
    // Comp_TrgPrior.CompGetGizmosExtra yields Command_Actions that compute the target
    // priority using Find.Selector / Main.Temp_State and write _team / _trg locally.
    // Fix: run the gizmo action locally to compute the exact desired (_team, _trg),
    // revert the local fields, and send SyncSetTrgPriority(Thing, int, int).
    // -------------------------------------------------------------------------
    [MpCompatFor("KlopKot.TargetPriority")]
    public class AuditTargetPriority
    {
        private static Type compType;
        private static FieldInfo teamField, trgField, defIgnoreField;

        private struct GetterSnap
        {
            public bool Active;
            public int Team;
            public int Trg;
            public bool DefIgnore;
        }

        public AuditTargetPriority(ModContentPack mod)
        {
            try
            {
                compType = AccessTools.TypeByName("Klops_TargetPriority.Comp_TrgPrior");
                teamField = compType == null ? null : AccessTools.Field(compType, "_team");
                trgField = compType == null ? null : AccessTools.Field(compType, "_trg");
                defIgnoreField = compType == null ? null : AccessTools.Field(compType, "DefIgnore");
                var getGizmos = compType == null ? null : AccessTools.Method(compType, "CompGetGizmosExtra");
                if (compType == null || teamField == null || trgField == null || getGizmos == null)
                {
                    AuditGameplayUtil.Warn("Target Priority", "Comp_TrgPrior members not found, skipping");
                    return;
                }

                MP.RegisterSyncMethod(typeof(AuditTargetPriority), nameof(SyncSetTrgPriority)).CancelIfAnyArgNull();
                MpCompat.harmony.Patch(getGizmos, postfix: new HarmonyMethod(typeof(AuditTargetPriority), nameof(PostGetGizmos)) { priority = Priority.Last });

                // #35: Prevent draw/UI paths (PawnRenderer_RenderPawnAt, Building_TurretGun_DrawAt, M_WhatIsThingGroup)
                // from mutating _trg / _team / DefIgnore per viewer's Faction.OfPlayer during MP.InInterface!
                var mClear = AccessTools.DeclaredMethod(compType, "ClearTargetPriority", Type.EmptyTypes);
                if (mClear != null)
                    MpCompat.harmony.Patch(mClear, prefix: new HarmonyMethod(typeof(AuditTargetPriority), nameof(PreClearTargetPriority)));
                var mGetTrg = AccessTools.PropertyGetter(compType, "TrgPriority");
                if (mGetTrg != null)
                    MpCompat.harmony.Patch(mGetTrg,
                        prefix: new HarmonyMethod(typeof(AuditTargetPriority), nameof(PreGetTrgPriority)),
                        finalizer: new HarmonyMethod(typeof(AuditTargetPriority), nameof(FinGetTrgPriority)));

                AuditGameplayUtil.Ok("Target Priority", "Comp_TrgPrior gizmos + UI mutation guard synced");
            }
            catch (Exception e)
            {
                AuditGameplayUtil.Fail("Target Priority", "setup", e);
            }
        }

        private static bool PreClearTargetPriority()
        {
            return !(MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand);
        }

        private static void PreGetTrgPriority(ThingComp __instance, out GetterSnap __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null) return;
            __state = new GetterSnap
            {
                Active = true,
                Team = (int)teamField.GetValue(__instance),
                Trg = (int)trgField.GetValue(__instance),
                DefIgnore = defIgnoreField != null && (bool)defIgnoreField.GetValue(__instance)
            };
        }

        private static void FinGetTrgPriority(ThingComp __instance, GetterSnap __state)
        {
            if (!__state.Active || __instance == null) return;
            teamField.SetValue(__instance, __state.Team);
            trgField.SetValue(__instance, __state.Trg);
            defIgnoreField?.SetValue(__instance, __state.DefIgnore);
        }

        private static IEnumerable<Gizmo> PostGetGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            foreach (var g in __result)
            {
                if (g is Command_Action cmd && cmd.action != null)
                {
                    var comp = __instance;
                    var parent = __instance.parent;
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                        {
                            orig();
                            return;
                        }

                        int beforeTeam = (int)teamField.GetValue(comp);
                        int beforeTrg = (int)trgField.GetValue(comp);
                        orig();
                        int afterTeam = (int)teamField.GetValue(comp);
                        int afterTrg = (int)trgField.GetValue(comp);
                        teamField.SetValue(comp, beforeTeam);
                        trgField.SetValue(comp, beforeTrg);

                        if (parent != null && (afterTeam != beforeTeam || afterTrg != beforeTrg))
                            SyncSetTrgPriority(parent, afterTeam, afterTrg);
                    };
                }
                yield return g;
            }
        }

        private static void SyncSetTrgPriority(Thing thing, int team, int trg)
        {
            if (thing is not ThingWithComps twc || twc.Destroyed) return;
            var comps = twc.AllComps;
            if (comps == null) return;
            for (int i = 0; i < comps.Count; i++)
            {
                if (compType.IsInstanceOfType(comps[i]))
                {
                    teamField.SetValue(comps[i], team);
                    trgField.SetValue(comps[i], trg);
                    return;
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // 5. Apparel Policy Builder (Skyl3lazer.ApparelPolicyBuilder)
    // Ruleset.ApplyTo(ApparelPolicy) mutates policy.filter locally from Dialog_ApparelPolicyBuilder.
    // Fix: in MP UI context, evaluate ApplyTo on a temporary copy of policy.filter, then send one
    // synced command SyncApplyPolicyFilter with the exact resulting allowances/specials/HP/quality.
    // -------------------------------------------------------------------------
    [MpCompatFor("Skyl3lazer.ApparelPolicyBuilder")]
    public class AuditApparelPolicyBuilder
    {
        private static MethodInfo applyToMethod;
        [ThreadStatic] private static bool inLocalEval;

        public AuditApparelPolicyBuilder(ModContentPack mod)
        {
            try
            {
                var rulesetType = AccessTools.TypeByName("ApparelPolicyBuilder.Ruleset");
                applyToMethod = rulesetType == null ? null : AccessTools.Method(rulesetType, "ApplyTo", new[] { typeof(ApparelPolicy) });
                if (applyToMethod == null)
                {
                    AuditGameplayUtil.Warn("Apparel Policy Builder", "Ruleset.ApplyTo(ApparelPolicy) not found, skipping");
                    return;
                }

                MP.RegisterSyncMethod(typeof(AuditApparelPolicyBuilder), nameof(SyncApplyPolicyFilter));
                MpCompat.harmony.Patch(applyToMethod, prefix: new HarmonyMethod(typeof(AuditApparelPolicyBuilder), nameof(PreApplyTo)));
                AuditGameplayUtil.Ok("Apparel Policy Builder", "Ruleset.ApplyTo synced via SyncApplyPolicyFilter");
            }
            catch (Exception e)
            {
                AuditGameplayUtil.Fail("Apparel Policy Builder", "setup", e);
            }
        }

        private static bool PreApplyTo(object __instance, ApparelPolicy policy)
        {
            if (inLocalEval || !MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || policy == null)
                return true;

            var outfits = Current.Game?.outfitDatabase?.AllOutfits;
            if (outfits == null || !outfits.Contains(policy))
                return true;

            // Evaluate the ruleset against a temporary policy copy so the live policy.filter stays untouched locally.
            var temp = new ApparelPolicy(policy.id, policy.label);
            temp.filter.CopyAllowancesFrom(policy.filter);

            inLocalEval = true;
            try
            {
                applyToMethod.Invoke(__instance, new object[] { temp });
            }
            finally
            {
                inLocalEval = false;
            }

            var allowedDefs = new List<ThingDef>(temp.filter.AllowedThingDefs);
            var disallowedSpecials = temp.filter.disallowedSpecialFilters != null
                ? new List<SpecialThingFilterDef>(temp.filter.disallowedSpecialFilters)
                : new List<SpecialThingFilterDef>();
            var hp = temp.filter.AllowedHitPointsPercents;
            var qr = temp.filter.AllowedQualityLevels;

            SyncApplyPolicyFilter(policy.id, allowedDefs, disallowedSpecials, hp.min, hp.max, (int)qr.min, (int)qr.max);
            return false;
        }

        private static void SyncApplyPolicyFilter(
            int policyId,
            List<ThingDef> allowedDefs,
            List<SpecialThingFilterDef> disallowedSpecials,
            float hpMin,
            float hpMax,
            int qMin,
            int qMax)
        {
            var outfits = Current.Game?.outfitDatabase?.AllOutfits;
            var policy = outfits?.Find(o => o.id == policyId);
            if (policy?.filter == null)
                return;

            var filter = policy.filter;
            filter.SetDisallowAll();

            if (allowedDefs != null)
            {
                for (int i = 0; i < allowedDefs.Count; i++)
                    if (allowedDefs[i] != null)
                        filter.SetAllow(allowedDefs[i], true);
            }

            if (disallowedSpecials != null)
            {
                for (int i = 0; i < disallowedSpecials.Count; i++)
                    if (disallowedSpecials[i] != null)
                        filter.SetAllow(disallowedSpecials[i], false);
            }

            filter.AllowedHitPointsPercents = new FloatRange(hpMin, hpMax);
            filter.AllowedQualityLevels = new QualityRange((QualityCategory)qMin, (QualityCategory)qMax);
        }
    }

    // -------------------------------------------------------------------------
    // 6. Save Storyteller Settings (vc.savestorytellersettings)
    // Dialog_PresetList_Load.DoPresetInteraction copies a local preset into Find.Storyteller.difficulty
    // on the clicking PC only.
    // Fix: enforce host-only in MP (matching MP's Difficulty rule) and broadcast Difficulty via
    // ExposeParameter(0) so DifficultyTools.CopyInto runs identically on every PC.
    // -------------------------------------------------------------------------
    [MpCompatFor("vc.savestorytellersettings")]
    public class AuditSaveStorytellerSettings
    {
        private static FieldInfo targetField, presetNameField, presetDifficultyField;
        private static MethodInfo copyIntoMethod;

        public AuditSaveStorytellerSettings(ModContentPack mod)
        {
            try
            {
                var loadDlgType = AccessTools.TypeByName("SaveStorytellerSettings.Dialog_PresetList_Load");
                var presetType = AccessTools.TypeByName("SaveStorytellerSettings.DifficultyPreset");
                var toolsType = AccessTools.TypeByName("SaveStorytellerSettings.DifficultyTools");

                var doInteraction = loadDlgType == null ? null : AccessTools.Method(loadDlgType, "DoPresetInteraction");
                targetField = loadDlgType == null ? null : AccessTools.Field(loadDlgType, "target");
                presetNameField = presetType == null ? null : AccessTools.Field(presetType, "name");
                presetDifficultyField = presetType == null ? null : AccessTools.Field(presetType, "difficulty");
                copyIntoMethod = toolsType == null ? null : AccessTools.Method(toolsType, "CopyInto", new[] { typeof(Difficulty), typeof(Difficulty) });

                if (doInteraction == null || targetField == null || presetNameField == null || presetDifficultyField == null || copyIntoMethod == null)
                {
                    AuditGameplayUtil.Warn("Save Storyteller Settings", "expected types/members not found, skipping");
                    return;
                }

                MP.RegisterSyncMethod(typeof(AuditSaveStorytellerSettings), nameof(SyncLoadDifficulty))
                    .SetHostOnly()
                    .ExposeParameter(0);
                MpCompat.harmony.Patch(doInteraction, prefix: new HarmonyMethod(typeof(AuditSaveStorytellerSettings), nameof(PreDoPresetInteraction)));
                AuditGameplayUtil.Ok("Save Storyteller Settings", "Dialog_PresetList_Load host-only synced load registered");
            }
            catch (Exception e)
            {
                AuditGameplayUtil.Fail("Save Storyteller Settings", "setup", e);
            }
        }

        private static bool PreDoPresetInteraction(Window __instance, object preset)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            var target = targetField.GetValue(__instance) as Difficulty;
            // Only intercept live in-game Storyteller difficulty; leave pre-game world-creation dialogs untouched.
            if (target == null || Find.Storyteller == null || !ReferenceEquals(target, Find.Storyteller.difficulty))
                return true;

            if (!MP.IsHosting)
            {
                Messages.Message("Only the host can load storyteller presets in multiplayer.", MessageTypeDefOf.RejectInput, false);
                return false;
            }

            if (preset != null)
            {
                var diff = presetDifficultyField.GetValue(preset) as Difficulty;
                var name = presetNameField.GetValue(preset) as string ?? string.Empty;
                if (diff != null)
                    SyncLoadDifficulty(diff, name);
            }

            __instance.Close(true);
            return false;
        }

        private static void SyncLoadDifficulty(Difficulty diff, string presetName)
        {
            if (diff == null || Find.Storyteller?.difficulty == null)
                return;

            copyIntoMethod.Invoke(null, new object[] { diff, Find.Storyteller.difficulty });
            Messages.Message("Loaded preset \"" + presetName + "\".", MessageTypeDefOf.TaskCompletion, false);
        }
    }

    // -------------------------------------------------------------------------
    // 7. Safe Drug Policy Generator (seohyeon.bestdrugpolicy)
    // Settings.DoWindowContents mutates the global implied DrugPolicyDef (GeneratedDrugPolicyDef)
    // via UpdateSafeDrugPolicy() and adds it to Current.Game.drugPolicyDatabase locally on click.
    // Fix:
    //   - Guard UpdateSafeDrugPolicy() during MP sessions so local slider tweaks never mutate the
    //     shared DrugPolicyDef unsynced.
    //   - Intercept DrugPolicyDatabase.NewDrugPolicyFromDef when called from BestDrugPolicyGen's
    //     Settings.DoWindowContents: compute the entries against a temporary snapshot (restoring
    //     GeneratedDrugPolicyDef afterward) and broadcast SyncAddSafeDrugPolicy(...) to all PCs.
    // -------------------------------------------------------------------------
    [MpCompatFor("seohyeon.bestdrugpolicy")]
    public class AuditBestDrugPolicy
    {
        private static FieldInfo generatedDefField, tolMultField, modActivatedTolField, setTolMethodField;
        private static MethodInfo updatePolicyMethod;

        [ThreadStatic] private static bool inSettingsDraw;
        [ThreadStatic] private static bool allowUpdateInMp;

        public AuditBestDrugPolicy(ModContentPack mod)
        {
            try
            {
                var settingsType = AccessTools.TypeByName("BestDrugPolicyGen.Settings");
                var genType = AccessTools.TypeByName("BestDrugPolicyGen.SafeDrugPolicyGenerator");
                var modType = AccessTools.TypeByName("BestDrugPolicyGen.Mod");

                var doWindowM = settingsType == null ? null : AccessTools.Method(settingsType, "DoWindowContents", new[] { typeof(Rect) });
                updatePolicyMethod = genType == null ? null : AccessTools.Method(genType, "UpdateSafeDrugPolicy", Type.EmptyTypes);
                generatedDefField = genType == null ? null : AccessTools.Field(genType, "GeneratedDrugPolicyDef");
                setTolMethodField = genType == null ? null : AccessTools.Field(genType, "Set_OnlyIfToleranceBelow");
                tolMultField = settingsType == null ? null : AccessTools.Field(settingsType, "onlyIfToleranceBelowMultiplier");
                modActivatedTolField = modType == null ? null : AccessTools.Field(modType, "ModActivated_OnlyIfToleranceBelow");
                var newFromDefM = AccessTools.Method(typeof(DrugPolicyDatabase), nameof(DrugPolicyDatabase.NewDrugPolicyFromDef), new[] { typeof(DrugPolicyDef) });

                if (doWindowM == null || updatePolicyMethod == null || generatedDefField == null || newFromDefM == null)
                {
                    AuditGameplayUtil.Warn("Safe Drug Policy Generator", "expected types/members not found, skipping");
                    return;
                }

                MP.RegisterSyncMethod(typeof(AuditBestDrugPolicy), nameof(SyncAddSafeDrugPolicy));

                var harmony = MpCompat.harmony;
                harmony.Patch(doWindowM,
                    prefix: new HarmonyMethod(typeof(AuditBestDrugPolicy), nameof(PreSettingsDraw)),
                    finalizer: new HarmonyMethod(typeof(AuditBestDrugPolicy), nameof(FinalSettingsDraw)));
                harmony.Patch(updatePolicyMethod,
                    prefix: new HarmonyMethod(typeof(AuditBestDrugPolicy), nameof(PreUpdateSafeDrugPolicy)));
                harmony.Patch(newFromDefM,
                    prefix: new HarmonyMethod(typeof(AuditBestDrugPolicy), nameof(PreNewDrugPolicyFromDef)));

                AuditGameplayUtil.Ok("Safe Drug Policy Generator", "Add to current save synced + shared DrugPolicyDef guarded in MP");
            }
            catch (Exception e)
            {
                AuditGameplayUtil.Fail("Safe Drug Policy Generator", "setup", e);
            }
        }

        private static void PreSettingsDraw(out bool __state)
        {
            __state = MP.IsInMultiplayer;
            if (__state) inSettingsDraw = true;
        }

        private static void FinalSettingsDraw(bool __state)
        {
            if (__state) inSettingsDraw = false;
        }

        private static bool PreUpdateSafeDrugPolicy()
        {
            return !MP.IsInMultiplayer || allowUpdateInMp;
        }

        private static bool PreNewDrugPolicyFromDef(DrugPolicyDef def, ref DrugPolicy __result)
        {
            if (!inSettingsDraw || !MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            var generatedDef = generatedDefField.GetValue(null) as DrugPolicyDef;
            if (def == null || generatedDef == null || def != generatedDef)
                return true;

            var entries = generatedDef.entries;
            if (entries == null)
            {
                __result = null;
                return false;
            }

            // Snapshot shared def entries, run UpdateSafeDrugPolicy with current local slider values to compute
            // the desired policy payload, then restore the shared def so it never diverges on this PC.
            var savedDays = new float[entries.Count];
            var savedJoy = new float[entries.Count];
            var savedMood = new float[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                savedDays[i] = entries[i].daysFrequency;
                savedJoy[i] = entries[i].onlyIfJoyBelow;
                savedMood[i] = entries[i].onlyIfMoodBelow;
            }

            var drugs = new List<ThingDef>(entries.Count);
            var allowJoy = new List<bool>(entries.Count);
            var allowSched = new List<bool>(entries.Count);
            var daysFreq = new List<float>(entries.Count);
            var joyBelow = new List<float>(entries.Count);
            var moodBelow = new List<float>(entries.Count);
            string label = generatedDef.LabelCap;
            float tolMult = tolMultField != null ? (float)tolMultField.GetValue(null) : 2f;

            allowUpdateInMp = true;
            try
            {
                updatePolicyMethod.Invoke(null, null);
                for (int i = 0; i < entries.Count; i++)
                {
                    var e = entries[i];
                    if (e?.drug == null) continue;
                    drugs.Add(e.drug);
                    allowJoy.Add(e.allowedForJoy);
                    allowSched.Add(e.allowScheduled);
                    daysFreq.Add(e.daysFrequency);
                    joyBelow.Add(e.onlyIfJoyBelow);
                    moodBelow.Add(e.onlyIfMoodBelow);
                }
            }
            finally
            {
                allowUpdateInMp = false;
                for (int i = 0; i < entries.Count && i < savedDays.Length; i++)
                {
                    entries[i].daysFrequency = savedDays[i];
                    entries[i].onlyIfJoyBelow = savedJoy[i];
                    entries[i].onlyIfMoodBelow = savedMood[i];
                }
            }

            SyncAddSafeDrugPolicy(label, drugs, allowJoy, allowSched, daysFreq, joyBelow, moodBelow, tolMult);
            __result = null;
            return false;
        }

        private static void SyncAddSafeDrugPolicy(
            string label,
            List<ThingDef> drugs,
            List<bool> allowJoy,
            List<bool> allowSched,
            List<float> daysFreq,
            List<float> joyBelow,
            List<float> moodBelow,
            float tolMult)
        {
            var db = Current.Game?.drugPolicyDatabase;
            if (db == null || drugs == null)
                return;

            var policy = db.MakeNewDrugPolicy();
            if (!string.IsNullOrEmpty(label))
                policy.label = label;
            policy.sourceDef = generatedDefField?.GetValue(null) as DrugPolicyDef;

            bool useTol = modActivatedTolField != null && (bool)modActivatedTolField.GetValue(null) && tolMult <= 1f;
            var setTolM = useTol ? setTolMethodField?.GetValue(null) as MethodInfo : null;

            int n = drugs.Count;
            for (int i = 0; i < n; i++)
            {
                var drug = drugs[i];
                if (drug == null) continue;
                var entry = policy[drug];
                if (entry == null) continue;

                if (allowJoy != null && i < allowJoy.Count) entry.allowedForJoy = allowJoy[i];
                if (allowSched != null && i < allowSched.Count) entry.allowScheduled = allowSched[i];
                if (daysFreq != null && i < daysFreq.Count) entry.daysFrequency = daysFreq[i];
                if (joyBelow != null && i < joyBelow.Count) entry.onlyIfJoyBelow = joyBelow[i];
                if (moodBelow != null && i < moodBelow.Count) entry.onlyIfMoodBelow = moodBelow[i];

                if (setTolM != null)
                {
                    var comp = DrugStatsUtility.GetDrugComp(drug);
                    if (comp != null)
                        setTolM.Invoke(null, new object[] { entry, comp.minToleranceToAddict * tolMult });
                }
            }
        }
    }

    // -------------------------------------------------------------------------
    // 8. BackCompatibility.FactionManagerPostLoadInit MP join-point / resync guard
    // On Game.LoadGame() (joiner load, resync, replay), vanilla Odyssey's
    // BackCompatibility.FactionManagerPostLoadInit() spontaneously spawns
    // TradersGuild + SpaceSettlement + Ideo + ~37 Things whenever the host
    // world didn't have TradersGuild (e.g. WorldTechLevel capped-era world or
    // quicktest), shifting UniqueIDsManager.nextThingID (+12..+37) and causing
    // join/resync desyncs. In MP, the host's snapshot is canonical.
    // -------------------------------------------------------------------------
    [StaticConstructorOnStartup]
    public static class AuditBackCompatFactionGuard
    {
        static AuditBackCompatFactionGuard()
        {
            try
            {
                var m = AccessTools.DeclaredMethod(typeof(BackCompatibility), nameof(BackCompatibility.FactionManagerPostLoadInit));
                if (m != null)
                {
                    MpCompat.harmony.Patch(m, prefix: new HarmonyMethod(typeof(AuditBackCompatFactionGuard), nameof(PreFactionPostLoad)));
                    AuditGameplayUtil.Ok("BackCompatibility", "FactionManagerPostLoadInit guarded in MP (prevents join/resync phantom faction + ThingID shift)");
                }
            }
            catch (Exception e)
            {
                AuditGameplayUtil.Fail("BackCompatibility", "FactionManagerPostLoadInit guard", e);
            }
        }

        private static bool PreFactionPostLoad()
        {
            if (MP.IsInMultiplayer)
                return false;
            return true;
        }
    }

    // -------------------------------------------------------------------------
    // 9. [Og] Immersive Filter (Og.Immersive.Filter, 3735827910)
    // 1.6-only post-processing CommandBuffer shader throws NRE in Start() on
    // 1.7 Waylith and then spams LateUpdate() with NRE every frame.
    // Catch Start() failure and cleanly disable the Behaviour so it stops
    // throwing per-frame error storms on windowed clients.
    // -------------------------------------------------------------------------
    [MpCompatFor("Og.Immersive.Filter")]
    public class AuditImmersiveFilterGuard
    {
        private static FieldInfo fMatFull;
        private static FieldInfo fFilterBuf;

        public AuditImmersiveFilterGuard(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("Og_ImmersiveFilter.OgImmersiveFilter");
                if (t == null) return;
                fMatFull = AccessTools.Field(t, "material_full");
                fFilterBuf = AccessTools.Field(t, "filterBuffer");
                var mStart = AccessTools.DeclaredMethod(t, "Start");
                var mLate = AccessTools.DeclaredMethod(t, "LateUpdate");
                int patched = 0;
                if (mStart != null)
                {
                    MpCompat.harmony.Patch(mStart, finalizer: new HarmonyMethod(typeof(AuditImmersiveFilterGuard), nameof(FinalStart)));
                    patched++;
                }
                if (mLate != null)
                {
                    MpCompat.harmony.Patch(mLate,
                        prefix: new HarmonyMethod(typeof(AuditImmersiveFilterGuard), nameof(PreLateUpdate)),
                        finalizer: new HarmonyMethod(typeof(AuditImmersiveFilterGuard), nameof(FinalLateUpdate)));
                    patched++;
                }
                if (patched > 0)
                    AuditGameplayUtil.Ok("ImmersiveFilter", $"Waylith 1.7 LateUpdate/CommandBuffer NRE guard active ({patched} hooks)");
            }
            catch (Exception e)
            {
                AuditGameplayUtil.Fail("ImmersiveFilter", "guard setup", e);
            }
        }

        private static Exception FinalStart(object __instance, Exception __exception)
        {
            if (__exception != null)
            {
                if (__instance is Behaviour b)
                    b.enabled = false;
                AuditGameplayUtil.Warn("ImmersiveFilter", "disabled incompatible 1.6 shader filter on 1.7 Waylith (" + __exception.GetType().Name + ")");
            }
            return null;
        }

        private static bool PreLateUpdate(object __instance)
        {
            if (__instance == null) return false;
            if (Current.ProgramState != ProgramState.Playing || Find.World == null || Find.World.renderer == null)
                return false;
            if ((fMatFull != null && fMatFull.GetValue(__instance) == null)
                || (fFilterBuf != null && fFilterBuf.GetValue(__instance) == null))
            {
                if (__instance is Behaviour b)
                    b.enabled = false;
                return false;
            }
            return true;
        }

        private static Exception FinalLateUpdate(object __instance, Exception __exception)
        {
            if (__exception != null && __instance is Behaviour b)
                b.enabled = false;
            return null;
        }
    }

    // -------------------------------------------------------------------------
    // Ability & Targeter safety guard ([Ref 37610758]):
    // Repairs detached Ability.pawn / Verb_CastAbility.ability references after load
    // (e.g. saves with colliding Ability IDs or PawnEditor imports) and stops
    // Targeter.ConfirmStillValid() cleanly if an ability verb still has a null
    // ability/pawn so OnGUI never throws 100+ NREs/s, locks targeting, or trips
    // RimWorld's 1,000-message log cap.
    // -------------------------------------------------------------------------
    [MpCompatFor("Ludeon.RimWorld")]
    public class AuditAbilityTargeterSafety
    {
        private static readonly FieldInfo FTargetingSource = AccessTools.DeclaredField(typeof(Targeter), "targetingSource");

        public AuditAbilityTargeterSafety(ModContentPack mod)
        {
            try
            {
                int n = 0;
                var mExpose = AccessTools.DeclaredMethod(typeof(Pawn_AbilityTracker), nameof(Pawn_AbilityTracker.ExposeData));
                if (mExpose != null)
                {
                    MpCompat.harmony.Patch(mExpose, postfix: new HarmonyMethod(typeof(AuditAbilityTargeterSafety), nameof(PostAbilityTrackerExpose)));
                    n++;
                }

                var mConfirm = AccessTools.DeclaredMethod(typeof(Targeter), "ConfirmStillValid");
                if (mConfirm != null && FTargetingSource != null)
                {
                    MpCompat.harmony.Patch(mConfirm, prefix: new HarmonyMethod(typeof(AuditAbilityTargeterSafety), nameof(PreConfirmStillValid)) { priority = Priority.First });
                    n++;
                }

                if (n > 0)
                    AuditGameplayUtil.Ok("AbilityTargeter", $"Ability.pawn/verb repair + Targeter.ConfirmStillValid guard active ({n}/2 hooks)");
            }
            catch (Exception e)
            {
                AuditGameplayUtil.Fail("AbilityTargeter", "init", e);
            }
        }

        private static void PostAbilityTrackerExpose(Pawn_AbilityTracker __instance)
        {
            if (Scribe.mode != LoadSaveMode.PostLoadInit || __instance == null || __instance.pawn == null)
                return;
            var list = __instance.abilities;
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                var ab = list[i];
                if (ab == null) continue;
                try
                {
                    if (ab.pawn == null)
                        ab.pawn = __instance.pawn;
                    if (ab.verbTracker != null && ab.verb is Verb_CastAbility vca)
                    {
                        if (!ReferenceEquals(vca.ability, ab))
                            vca.ability = ab;
                        if (vca.caster == null)
                            vca.caster = __instance.pawn;
                    }
                }
                catch { }
            }
        }

        private static bool PreConfirmStillValid(Targeter __instance)
        {
            if (__instance == null) return true;
            var src = FTargetingSource.GetValue(__instance);
            if (src is not Verb_CastAbility vca) return true;

            // Strictly read-only in UI OnGUI (never mutate sim objects here — PostAbilityTrackerExpose
            // repairs detached references symmetrically across all PCs on load).
            if (vca.ability == null || vca.ability.pawn == null || vca.ability.def == null || vca.Caster == null)
            {
                __instance.StopTargeting();
                return false;
            }
            return true;
        }
    }

    // =========================================================================
    // 25. [DR] Dream's Damage Indicators (mjcg.drdamageindicators)
    //     DamageIndicator_TakeDamagePatch / ShieldBelt / MeleeMiss / MeleeDodge run inside
    //     simulation and gate on Faction.OfPlayer + local UI settings, then call Verse.Rand.Range
    //     and Verse.Rand.UnitVector2 for purely visual mote offsets/angles (instant Day-1 desync).
    //     DamageIndicatorTracker.active / activeShield also persist across game loads.
    //     Replace the two visual Rand calls with a non-sim xorshift32 and clear static dicts on load.
    // =========================================================================
    [MpCompatFor("mjcg.drdamageindicators")]
    internal class AuditDreamsDamageIndicators
    {
        [ThreadStatic] private static uint visualRngState;
        private static FieldInfo fActive;
        private static FieldInfo fActiveShield;

        public AuditDreamsDamageIndicators(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var mAddDamage = AccessTools.DeclaredMethod("DreamsDamageIndicators.DamageNumberMote:AddDamage",
                    new[] { typeof(float), typeof(DamageDef) });
                if (mAddDamage != null)
                {
                    MpCompat.harmony.Patch(mAddDamage,
                        transpiler: new HarmonyMethod(typeof(AuditDreamsDamageIndicators), nameof(TranspileVisualRange)));
                    patched++;
                }

                var mSpawnFlying = AccessTools.DeclaredMethod("DreamsDamageIndicators.FlyingDamageNumberMote:SpawnFor",
                    new[] { typeof(Thing), typeof(float), typeof(DamageDef) });
                if (mSpawnFlying != null)
                {
                    MpCompat.harmony.Patch(mSpawnFlying,
                        transpiler: new HarmonyMethod(typeof(AuditDreamsDamageIndicators), nameof(TranspileVisualUnitVec)));
                    patched++;
                }

                var trackerT = AccessTools.TypeByName("DreamsDamageIndicators.DamageIndicatorTracker");
                if (trackerT != null)
                {
                    fActive = AccessTools.DeclaredField(trackerT, "active");
                    fActiveShield = AccessTools.DeclaredField(trackerT, "activeShield");
                    var mClear = AccessTools.Method(typeof(Verse.Profile.MemoryUtility), nameof(Verse.Profile.MemoryUtility.ClearAllMapsAndWorld));
                    if (mClear != null && (fActive != null || fActiveShield != null))
                    {
                        MpCompat.harmony.Patch(mClear,
                            postfix: new HarmonyMethod(typeof(AuditDreamsDamageIndicators), nameof(PostClearTracker)));
                        patched++;
                    }
                }

                if (patched == 3)
                    AuditGameplayUtil.Ok("DreamsDamageIndicators", "isolated visual Rand + cleared static tracker on load (3/3)");
                else
                    AuditGameplayUtil.Warn("DreamsDamageIndicators", $"partial init ({patched}/3)");
            }
            catch (Exception e)
            {
                AuditGameplayUtil.Fail("DreamsDamageIndicators", "init", e);
            }
        }

        private static uint NextVisualUInt()
        {
            uint s = visualRngState;
            if (s == 0u) s = 0x9E3779B9u;
            s ^= s << 13;
            s ^= s >> 17;
            s ^= s << 5;
            visualRngState = s;
            return s;
        }

        public static float VisualRange(float min, float max)
        {
            float t = (NextVisualUInt() & 0x00FFFFFFu) / 16777216f;
            return min + (max - min) * t;
        }

        public static UnityEngine.Vector2 VisualUnitVector2()
        {
            float angle = ((NextVisualUInt() & 0x00FFFFFFu) / 16777216f) * 6.2831853f;
            return new UnityEngine.Vector2(UnityEngine.Mathf.Cos(angle), UnityEngine.Mathf.Sin(angle));
        }

        private static IEnumerable<CodeInstruction> TranspileVisualRange(IEnumerable<CodeInstruction> instructions)
        {
            var mOrig = AccessTools.Method(typeof(Rand), nameof(Rand.Range), new[] { typeof(float), typeof(float) });
            var mRepl = AccessTools.Method(typeof(AuditDreamsDamageIndicators), nameof(VisualRange));
            int replaced = 0;
            foreach (var ci in instructions)
            {
                if (ci.Calls(mOrig))
                {
                    replaced++;
                    yield return new CodeInstruction(OpCodes.Call, mRepl) { labels = ci.labels, blocks = ci.blocks };
                }
                else
                {
                    yield return ci;
                }
            }
            if (replaced == 0)
                AuditGameplayUtil.Warn("DreamsDamageIndicators", "TranspileVisualRange replaced 0 Rand.Range calls");
        }

        private static IEnumerable<CodeInstruction> TranspileVisualUnitVec(IEnumerable<CodeInstruction> instructions)
        {
            var mOrig = AccessTools.PropertyGetter(typeof(Rand), nameof(Rand.UnitVector2));
            var mRepl = AccessTools.Method(typeof(AuditDreamsDamageIndicators), nameof(VisualUnitVector2));
            int replaced = 0;
            foreach (var ci in instructions)
            {
                if (ci.Calls(mOrig))
                {
                    replaced++;
                    yield return new CodeInstruction(OpCodes.Call, mRepl) { labels = ci.labels, blocks = ci.blocks };
                }
                else
                {
                    yield return ci;
                }
            }
            if (replaced == 0)
                AuditGameplayUtil.Warn("DreamsDamageIndicators", "TranspileVisualUnitVec replaced 0 Rand.UnitVector2 calls");
        }

        private static void PostClearTracker()
        {
            try { (fActive?.GetValue(null) as System.Collections.IDictionary)?.Clear(); } catch { }
            try { (fActiveShield?.GetValue(null) as System.Collections.IDictionary)?.Clear(); } catch { }
        }
    }

    // =========================================================================
    // 26. Scattered Stones 1.7 (owlchemist.scatteredstones)
    //     Graphic_RandomSpread.Print mutates an unlocked Dictionary<int, float[]> sessionCache
    //     from Waylith 1.7.5028's 29 parallel section-print worker threads. Serialize Print access.
    // =========================================================================
    [MpCompatFor("owlchemist.scatteredstones")]
    internal class AuditScatteredStonesThreadSafety
    {
        private static readonly object PrintLock = new object();

        public AuditScatteredStonesThreadSafety(ModContentPack mod)
        {
            try
            {
                var mPrint = AccessTools.DeclaredMethod("ScatteredStones.Graphic_RandomSpread:Print",
                    new[] { typeof(SectionLayer), typeof(Thing), typeof(float) });
                if (mPrint != null)
                {
                    MpCompat.harmony.Patch(mPrint,
                        prefix: new HarmonyMethod(typeof(AuditScatteredStonesThreadSafety), nameof(PrePrint)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(typeof(AuditScatteredStonesThreadSafety), nameof(FinPrint)) { priority = Priority.Last });
                    AuditGameplayUtil.Ok("ScatteredStones", "serialized Graphic_RandomSpread.Print sessionCache for parallel section workers");
                }
                else
                {
                    AuditGameplayUtil.Warn("ScatteredStones", "Graphic_RandomSpread.Print not found");
                }
            }
            catch (Exception e)
            {
                AuditGameplayUtil.Fail("ScatteredStones", "init", e);
            }
        }

        private static void PrePrint(ref bool __state)
        {
            __state = false;
            System.Threading.Monitor.Enter(PrintLock, ref __state);
        }

        private static Exception FinPrint(Exception __exception, bool __state)
        {
            if (__state)
                System.Threading.Monitor.Exit(PrintLock);
            return __exception;
        }
    }
}
