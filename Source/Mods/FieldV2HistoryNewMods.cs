using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;
using Verse.Profile;

namespace Multiplayer.Compat
{
    // =========================================================================
    // Field v2 Phase B — MP Compat for the 5 viable new History 1.7 C# mods
    // (3781719315 TalkBeforeBloodshed is structurally single-colony -> DROP for Field v2)
    //   1. emitbreaker.Faith.Framework (3286396231)
    //   2. emitbreaker.MIM.WH40k.WnG.Cybernetics (3265314244)
    //   3. HICON.EraInfluencedQuestRewards (3857740303)
    //   4. UFHICHE.AdaptiveVehicleGate (3851653350)
    //   5. emitbreaker.MIM.WH40k.Psycast (3201589663)
    // =========================================================================

    internal static class FieldV2NewModsUtil
    {
        internal static bool IsRealPlayer(Faction f)
            => f != null && f.IsPlayer && !FullCust3.IsSpectator(f);

        internal static bool TryPushOwner(Faction owner, Map map, out Map pushedMap)
        {
            pushedMap = null;
            if (!MP.IsInMultiplayer || !IsRealPlayer(owner))
                return false;
            if (owner == Faction.OfPlayerSilentFail)
                return false;
            if (map != null && (Find.Maps == null || !Find.Maps.Contains(map)))
                map = null;
            FullCust3.Push(map, owner);
            pushedMap = map;
            return true;
        }

        internal static void SafePop(bool pushed, Map map)
        {
            if (pushed) FullCust3.Pop(map);
        }

        internal static bool PreLineInViewNullCamera(ref bool __result)
        {
            if (Find.CameraDriver == null)
            {
                __result = false;
                return false;
            }
            return true;
        }

        internal static void ExposeIntField(object instance, FieldInfo field, string tag, int defaultVal)
        {
            if (instance == null || field == null) return;
            int v = (int)field.GetValue(instance);
            Scribe_Values.Look(ref v, tag, defaultVal);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                field.SetValue(instance, v);
        }

        internal static bool IsAnyRealPlayerFaction(Faction f)
            => f != null && f.IsPlayer && !FullCust3.IsSpectator(f);

        // Shared transpiler: replaces `Faction.OfPlayer` equality/inequality checks (`ldsfld/call get_OfPlayer; ceq` or `beq/bne.un`)
        // is risky across compiler patterns; instead, push-owner or replace `get_OfPlayer` when paired with a known faction.
        internal static IEnumerable<CodeInstruction> TranspileOfPlayerChecks(IEnumerable<CodeInstruction> instructions)
        {
            var getOfPlayer = AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
            var helperEq = AccessTools.Method(typeof(FieldV2NewModsUtil), nameof(IsAnyRealPlayerFaction));
            var list = new List<CodeInstruction>(instructions);
            for (int i = 0; i < list.Count; i++)
            {
                if (i + 1 < list.Count && list[i].Calls(getOfPlayer))
                {
                    var next = list[i + 1];
                    if (next.opcode == OpCodes.Ceq)
                    {
                        list[i].opcode = OpCodes.Call;
                        list[i].operand = helperEq;
                        list[i + 1].opcode = OpCodes.Nop;
                        list[i + 1].operand = null;
                    }
                    else if (next.opcode == OpCodes.Beq || next.opcode == OpCodes.Beq_S)
                    {
                        list[i].opcode = OpCodes.Call;
                        list[i].operand = helperEq;
                        list[i + 1].opcode = next.opcode == OpCodes.Beq ? OpCodes.Brtrue : OpCodes.Brtrue_S;
                    }
                    else if (next.opcode == OpCodes.Bne_Un || next.opcode == OpCodes.Bne_Un_S)
                    {
                        list[i].opcode = OpCodes.Call;
                        list[i].operand = helperEq;
                        list[i + 1].opcode = next.opcode == OpCodes.Bne_Un ? OpCodes.Brfalse : OpCodes.Brfalse_S;
                    }
                }
            }
            return list;
        }
    }

    // =========================================================================
    // 1. emitbreaker.Faith.Framework (3286396231)
    // =========================================================================
    [MpCompatFor("emitbreaker.Faith.Framework")]
    public class FieldV2FaithFramework
    {
        private const string Tag = "[MPCompat - Faith] ";
        private static FieldInfo fNemeses, fNemTarget, fNemIncident, fNemInterval, fNemNextTick;
        private static MethodInfo mNextNemesisTick;
        private static FieldInfo fAuraNextReach;
        private static FieldInfo fChaosUnaware, fChaosWatchedTick, fChaosSettledKiller, fChaosSettledVictim, fChaosSettledTick;

        public FieldV2FaithFramework(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                int patched = 0;

                // 1a) GameComponent_DaemonLedger.GameComponentTick: push mapHeld.ParentFaction before TryExecute
                var ledgerType = AccessTools.TypeByName("MIM40kFactions.Faith.GameComponent_DaemonLedger");
                var nemType = AccessTools.TypeByName("MIM40kFactions.Faith.NemesisEntry");
                if (ledgerType != null && nemType != null)
                {
                    fNemeses = AccessTools.DeclaredField(ledgerType, "nemeses");
                    mNextNemesisTick = AccessTools.DeclaredMethod(ledgerType, "NextNemesisTick", new[] { typeof(int), typeof(int), typeof(int) });
                    fNemTarget = AccessTools.Field(nemType, "target");
                    fNemIncident = AccessTools.Field(nemType, "incident");
                    fNemInterval = AccessTools.Field(nemType, "intervalTicks");
                    fNemNextTick = AccessTools.Field(nemType, "nextTick");
                    var mTick = AccessTools.DeclaredMethod(ledgerType, "GameComponentTick", Type.EmptyTypes);
                    if (mTick != null && fNemeses != null && mNextNemesisTick != null && fNemTarget != null && fNemIncident != null && fNemInterval != null && fNemNextTick != null)
                    {
                        h.Patch(mTick, prefix: new HarmonyMethod(typeof(FieldV2FaithFramework), nameof(PreDaemonLedgerTick)));
                        patched++;
                    }
                }

                // 1b) Hediff_Belief.GetFaithorCorruptionfromTime & BeliefDeeds.NotifyLevelGained: push pawn.Faction in multifaction MP
                var beliefType = AccessTools.TypeByName("MIM40kFactions.Faith.Hediff_Belief");
                if (beliefType != null)
                {
                    var mTime = AccessTools.DeclaredMethod(beliefType, "GetFaithorCorruptionfromTime", Type.EmptyTypes);
                    if (mTime != null)
                    {
                        h.Patch(mTime,
                            prefix: new HarmonyMethod(typeof(FieldV2FaithFramework), nameof(PrePushBeliefPawnFaction)),
                            finalizer: new HarmonyMethod(typeof(FieldV2FaithFramework), nameof(FinPopFaction)));
                        patched++;
                    }
                    var mChangeLevel = AccessTools.DeclaredMethod(beliefType, "ChangeLevel", new[] { typeof(int), typeof(bool) });
                    if (mChangeLevel != null)
                    {
                        MP.RegisterSyncMethod(mChangeLevel).SetDebugOnly();
                        patched++;
                    }
                }

                var deedsType = AccessTools.TypeByName("MIM40kFactions.Faith.BeliefDeeds");
                if (deedsType != null && beliefType != null)
                {
                    var mNotify = AccessTools.DeclaredMethod(deedsType, "NotifyLevelGained", new[] { beliefType });
                    if (mNotify != null)
                    {
                        h.Patch(mNotify,
                            prefix: new HarmonyMethod(typeof(FieldV2FaithFramework), nameof(PrePushBeliefArgFaction)),
                            finalizer: new HarmonyMethod(typeof(FieldV2FaithFramework), nameof(FinPopFaction)));
                        patched++;
                    }
                }

                // 1c) HediffComp_AuraLink: save nextReachCheck + guard LineInView on null CameraDriver
                var auraType = AccessTools.TypeByName("MIM40kFactions.Faith.HediffComp_AuraLink");
                if (auraType != null)
                {
                    fAuraNextReach = AccessTools.DeclaredField(auraType, "nextReachCheck");
                    var mExpose = AccessTools.DeclaredMethod(auraType, "CompExposeData", Type.EmptyTypes);
                    if (mExpose != null && fAuraNextReach != null)
                    {
                        h.Patch(mExpose, postfix: new HarmonyMethod(typeof(FieldV2FaithFramework), nameof(PostFaithAuraExpose)));
                        patched++;
                    }
                    var mLine = AccessTools.DeclaredMethod(auraType, "LineInView", Type.EmptyTypes);
                    if (mLine != null)
                    {
                        h.Patch(mLine, prefix: new HarmonyMethod(typeof(FieldV2NewModsUtil), nameof(FieldV2NewModsUtil.PreLineInViewNullCamera)));
                        patched++;
                    }
                }

                // 1d) HediffComp_ChaosDeeds: save unaware/watchedTick + reset static settled* on ClearAllMapsAndWorld
                var chaosType = AccessTools.TypeByName("MIM40kFactions.Faith.HediffComp_ChaosDeeds");
                if (chaosType != null)
                {
                    fChaosUnaware = AccessTools.DeclaredField(chaosType, "unaware");
                    fChaosWatchedTick = AccessTools.DeclaredField(chaosType, "watchedTick");
                    fChaosSettledKiller = AccessTools.DeclaredField(chaosType, "settledKiller");
                    fChaosSettledVictim = AccessTools.DeclaredField(chaosType, "settledVictim");
                    fChaosSettledTick = AccessTools.DeclaredField(chaosType, "settledTick");
                    var mExpose = AccessTools.DeclaredMethod(chaosType, "CompExposeData", Type.EmptyTypes);
                    if (mExpose != null && (fChaosUnaware != null || fChaosWatchedTick != null))
                    {
                        h.Patch(mExpose, postfix: new HarmonyMethod(typeof(FieldV2FaithFramework), nameof(PostChaosDeedsExpose)));
                        patched++;
                    }
                    var clearAll = AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
                    if (clearAll != null)
                    {
                        h.Patch(clearAll, postfix: new HarmonyMethod(typeof(FieldV2FaithFramework), nameof(PostClearChaosStatics)));
                        patched++;
                    }
                }

                Log.Message($"{Tag}installed {patched} hooks.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreDaemonLedgerTick(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            int ticksGame = Find.TickManager.TicksGame;
            var list = fNemeses.GetValue(__instance) as IList;
            if (list == null || list.Count == 0 || ticksGame % 2500 != 0)
                return false;

            for (int i = 0; i < list.Count; i++)
            {
                var entry = list[i];
                if (entry == null) continue;
                var target = fNemTarget.GetValue(entry) as Pawn;
                var incident = fNemIncident.GetValue(entry) as IncidentDef;
                int nextTick = (int)fNemNextTick.GetValue(entry);
                if (target == null || incident == null || ticksGame < nextTick) continue;

                int interval = (int)fNemInterval.GetValue(entry);
                int computed = (int)mNextNemesisTick.Invoke(null, new object[] { nextTick, interval, ticksGame });
                fNemNextTick.SetValue(entry, computed);

                Map mapHeld = target.MapHeld;
                if (target.Dead || mapHeld == null) continue;

                Faction owner = FieldV2NewModsUtil.IsRealPlayer(mapHeld.ParentFaction)
                    ? mapHeld.ParentFaction
                    : (FieldV2NewModsUtil.IsRealPlayer(target.Faction) ? target.Faction : null);
                bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, mapHeld, out var pushedMap);
                try
                {
                    IncidentParms parms = StorytellerUtility.DefaultParmsNow(incident.category, mapHeld);
                    incident.Worker.TryExecute(parms);
                }
                finally
                {
                    FieldV2NewModsUtil.SafePop(pushed, pushedMap);
                }
            }
            return false;
        }

        private static void PrePushBeliefPawnFaction(Hediff __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (__instance?.pawn == null) return;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(__instance.pawn.Faction, __instance.pawn.MapHeld, out var m);
            __state = (pushed, m);
        }

        private static void PrePushBeliefArgFaction(Hediff belief, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (belief?.pawn == null) return;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(belief.pawn.Faction, belief.pawn.MapHeld, out var m);
            __state = (pushed, m);
        }

        private static Exception FinPopFaction((bool pushed, Map map) __state, Exception __exception)
        {
            FieldV2NewModsUtil.SafePop(__state.pushed, __state.map);
            return __exception;
        }

        private static void PostFaithAuraExpose(object __instance)
            => FieldV2NewModsUtil.ExposeIntField(__instance, fAuraNextReach, "mp_nextReachCheck", 0);

        private static void PostChaosDeedsExpose(object __instance)
        {
            if (__instance == null) return;
            FieldV2NewModsUtil.ExposeIntField(__instance, fChaosWatchedTick, "mp_watchedTick", -1);
            if (fChaosUnaware?.GetValue(__instance) is List<int> list)
            {
                List<int> tmp = Scribe.mode == LoadSaveMode.Saving ? new List<int>(list) : null;
                Scribe_Collections.Look(ref tmp, "mp_unaware", LookMode.Value);
                if (Scribe.mode == LoadSaveMode.LoadingVars)
                {
                    list.Clear();
                    if (tmp != null) list.AddRange(tmp);
                }
            }
        }

        private static void PostClearChaosStatics()
        {
            fChaosSettledKiller?.SetValue(null, -1);
            fChaosSettledVictim?.SetValue(null, -1);
            fChaosSettledTick?.SetValue(null, -1);
        }
    }

    // =========================================================================
    // 2. emitbreaker.MIM.WH40k.WnG.Cybernetics (3265314244)
    // =========================================================================
    [MpCompatFor("emitbreaker.MIM.WH40k.WnG.Cybernetics")]
    public class FieldV2MimCybernetics
    {
        private const string Tag = "[MPCompat - Cybernetics] ";
        private static FieldInfo fAuraNextReach;

        public FieldV2MimCybernetics(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                int patched = 0;

                // P0: ConcealedCavity.Conceal / Retrieve
                var cavType = AccessTools.TypeByName("MIM40kFactions.Cybernetics.Hediff_ConcealedCavity");
                if (cavType != null)
                {
                    var mConceal = AccessTools.DeclaredMethod(cavType, "Conceal", new[] { typeof(Thing) });
                    var mRetrieve = AccessTools.DeclaredMethod(cavType, "Retrieve", Type.EmptyTypes);
                    if (mConceal != null) { MP.RegisterSyncMethod(mConceal).CancelIfAnyArgNull(); patched++; }
                    if (mRetrieve != null) { MP.RegisterSyncMethod(mRetrieve); patched++; }
                }

                // P0: HediffComp_InjectorRig.Inject
                var rigType = AccessTools.TypeByName("MIM40kFactions.Cybernetics.HediffComp_InjectorRig");
                if (rigType != null)
                {
                    var mInject = AccessTools.DeclaredMethod(rigType, "Inject", new[] { typeof(ThingDef) });
                    if (mInject != null) { MP.RegisterSyncMethod(mInject).CancelIfAnyArgNull(); patched++; }
                }

                // P1: HediffComp_AuraLink nextReachCheck + LineInView camera guard
                var auraType = AccessTools.TypeByName("MIM40kFactions.Cybernetics.HediffComp_AuraLink");
                if (auraType != null)
                {
                    fAuraNextReach = AccessTools.DeclaredField(auraType, "nextReachCheck");
                    var mExpose = AccessTools.DeclaredMethod(auraType, "CompExposeData", Type.EmptyTypes);
                    if (mExpose != null && fAuraNextReach != null)
                    {
                        h.Patch(mExpose, postfix: new HarmonyMethod(typeof(FieldV2MimCybernetics), nameof(PostCybAuraExpose)));
                        patched++;
                    }
                    var mLine = AccessTools.DeclaredMethod(auraType, "LineInView", Type.EmptyTypes);
                    if (mLine != null)
                    {
                        h.Patch(mLine, prefix: new HarmonyMethod(typeof(FieldV2NewModsUtil), nameof(FieldV2NewModsUtil.PreLineInViewNullCamera)));
                        patched++;
                    }
                }

                // P1: Multifaction Faction.OfPlayer checks
                var recipeType = AccessTools.TypeByName("MIM40kFactions.Cybernetics.Recipe_RemoveCerebralImplant");
                var mApply = recipeType == null ? null : AccessTools.DeclaredMethod(recipeType, "ApplyOnPawn");
                if (mApply != null)
                {
                    h.Patch(mApply,
                        prefix: new HarmonyMethod(typeof(FieldV2MimCybernetics), nameof(PrePushBillDoerFaction)),
                        finalizer: new HarmonyMethod(typeof(FieldV2MimCybernetics), nameof(FinPopFaction)));
                    patched++;
                }

                var transpiler = new HarmonyMethod(typeof(FieldV2NewModsUtil), nameof(FieldV2NewModsUtil.TranspileOfPlayerChecks));
                foreach (var (tn, mn) in new[] {
                    ("MIM40kFactions.Cybernetics.CompAbilityEffect_StunbyKeyword", "FactionValidator"),
                    ("MIM40kFactions.Cybernetics.Utility_PawnValidator", "FactionValidator"),
                    ("MIM40kFactions.Cybernetics.CompAbilityEffect_Shoot", "AICanTargetNow"),
                })
                {
                    var t = AccessTools.TypeByName(tn);
                    if (t == null)
                    {
                        Log.Error($"{Tag}type not found for OfPlayer transpiler: {tn}");
                        continue;
                    }
                    int matched = 0;
                    foreach (var m in AccessTools.GetDeclaredMethods(t))
                    {
                        if (m.Name != mn || m.IsAbstract || m.ContainsGenericParameters) continue;
                        h.Patch(m, transpiler: transpiler);
                        patched++;
                        matched++;
                    }
                    if (matched == 0)
                        Log.Error($"{Tag}method not found for OfPlayer transpiler: {tn}::{mn}");
                }

                Log.Message($"{Tag}installed {patched} hooks.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void PostCybAuraExpose(object __instance)
            => FieldV2NewModsUtil.ExposeIntField(__instance, fAuraNextReach, "mp_nextReachCheck", 0);

        private static void PrePushBillDoerFaction(Pawn billDoer, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (billDoer == null) return;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(billDoer.Faction, billDoer.MapHeld, out var m);
            __state = (pushed, m);
        }

        private static Exception FinPopFaction((bool pushed, Map map) __state, Exception __exception)
        {
            FieldV2NewModsUtil.SafePop(__state.pushed, __state.map);
            return __exception;
        }
    }

    // =========================================================================
    // 3. HICON.EraInfluencedQuestRewards (3857740303)
    // =========================================================================
    [MpCompatFor("HICON.EraInfluencedQuestRewards")]
    public class FieldV2EraQuestRewards
    {
        private const string Tag = "[MPCompat - EraQuestRewards] ";
        internal static bool Active;

        private static Type modType, settingsType;
        private static FieldInfo fOptions, fHomeOnly;
        private static FieldInfo[] allSettingsFields;
        private static object localBackup;

        public FieldV2EraQuestRewards(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                int patched = 0;

                modType = AccessTools.TypeByName("EraInfluencedQuestRewards.RewardsMod");
                settingsType = AccessTools.TypeByName("EraInfluencedQuestRewards.Settings");
                fOptions = modType == null ? null : AccessTools.DeclaredField(modType, "Options");
                fHomeOnly = settingsType == null ? null : AccessTools.DeclaredField(settingsType, "homeOnly");

                // 3a) Disable live Preview simulator in MP (prevents shallow UniqueIDsManager / third-party patch side effects)
                var pCanPreview = modType == null ? null : AccessTools.DeclaredPropertyGetter(modType, "CanPreview");
                if (pCanPreview != null)
                {
                    h.Patch(pCanPreview, prefix: new HarmonyMethod(typeof(FieldV2EraQuestRewards), nameof(PreCanPreview)));
                    patched++;
                }

                // 3b) Education.Snapshot(Settings): force homeOnly=false in MP so Find.CurrentMap is never read
                var eduType = AccessTools.TypeByName("EraInfluencedQuestRewards.Education");
                var mSnapshot = eduType == null || settingsType == null ? null : AccessTools.DeclaredMethod(eduType, "Snapshot", new[] { settingsType });
                if (mSnapshot != null && fHomeOnly != null)
                {
                    h.Patch(mSnapshot,
                        prefix: new HarmonyMethod(typeof(FieldV2EraQuestRewards), nameof(PreEducationSnapshot)),
                        finalizer: new HarmonyMethod(typeof(FieldV2EraQuestRewards), nameof(FinEducationSnapshot)));
                    patched++;
                }

                // 3c) Rules.CurrentEra: avoid Spectator faction techLevel during world-tick quest gen
                var rulesType = AccessTools.TypeByName("EraInfluencedQuestRewards.Rules");
                var pCurrentEra = rulesType == null ? null : AccessTools.DeclaredPropertyGetter(rulesType, "CurrentEra");
                if (pCurrentEra != null)
                {
                    h.Patch(pCurrentEra, prefix: new HarmonyMethod(typeof(FieldV2EraQuestRewards), nameof(PreCurrentEra)));
                    patched++;
                }

                // 3d) Full host-synced ModSettings (via Settings.ExposeData, including collections/dicts) + mid-session edit lock in MP
                if (settingsType != null && fOptions != null && typeof(IExposable).IsAssignableFrom(settingsType))
                {
                    allSettingsFields = settingsType.GetFields(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    var doWin = modType == null ? null : AccessTools.DeclaredMethod(modType, "DoSettingsWindowContents");
                    if (doWin != null)
                    {
                        h.Patch(doWin, prefix: new HarmonyMethod(typeof(FieldV2EraQuestRewards), nameof(PreDoSettingsWindow)));
                        patched++;
                    }
                    var clearAll = AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
                    if (clearAll != null)
                    {
                        h.Patch(clearAll, postfix: new HarmonyMethod(typeof(FieldV2EraQuestRewards), nameof(PostClearAll)));
                        patched++;
                    }
                    Active = true;
                }

                Log.Message($"{Tag}installed {patched} hooks (CanPreview guard, Education homeOnly fix, Spectator CurrentEra fix, full ExposeData settings sync across {allSettingsFields?.Length ?? 0} fields).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreCanPreview(ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = false;
            return false;
        }

        private static void PreEducationSnapshot(object options, out (object opts, bool prevHomeOnly, bool changed) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || options == null || fHomeOnly == null) return;
            bool prev = (bool)fHomeOnly.GetValue(options);
            if (!prev) return;
            fHomeOnly.SetValue(options, false);
            __state = (options, prev, true);
        }

        private static Exception FinEducationSnapshot((object opts, bool prevHomeOnly, bool changed) __state, Exception __exception)
        {
            if (__state.changed && __state.opts != null && fHomeOnly != null)
                fHomeOnly.SetValue(__state.opts, __state.prevHomeOnly);
            return __exception;
        }

        private static bool PreCurrentEra(ref TechLevel __result)
        {
            if (!MP.IsInMultiplayer) return true;
            var cur = Faction.OfPlayerSilentFail;
            if (cur != null && !FullCust3.IsSpectator(cur)) return true;
            var real = FullCust3.LowestRealPlayer();
            __result = real?.def?.techLevel ?? TechLevel.Neolithic;
            return false;
        }

        private static bool PreDoSettingsWindow(UnityEngine.Rect rect)
        {
            if (!MP.IsInMultiplayer) return true;
            Widgets.Label(rect, "Era Influenced Quest Rewards settings are locked to the host's session settings during multiplayer. Change them from the main menu before hosting.");
            return false;
        }

        internal static IExposable CreateSettingsInstance()
            => settingsType == null ? null : Activator.CreateInstance(settingsType) as IExposable;

        internal static IExposable CloneLiveSettings()
        {
            var live = fOptions?.GetValue(null);
            if (live == null) return null;
            var copy = CreateSettingsInstance();
            if (copy != null) CopySettingsFields(live, copy);
            return copy;
        }

        internal static void ApplySnapshot(IExposable snapshot)
        {
            var live = fOptions?.GetValue(null);
            if (live == null || snapshot == null) return;
            if (localBackup == null)
            {
                localBackup = CreateSettingsInstance();
                if (localBackup != null) CopySettingsFields(live, localBackup);
            }
            CopySettingsFields(snapshot, live);
        }

        private static void CopySettingsFields(object src, object dst)
        {
            if (src == null || dst == null || allSettingsFields == null) return;
            for (int i = 0; i < allSettingsFields.Length; i++)
            {
                var f = allSettingsFields[i];
                if (f.IsInitOnly || f.IsLiteral) continue;
                var val = f.GetValue(src);
                if (val == null) { f.SetValue(dst, null); continue; }
                var ft = f.FieldType;
                if (ft.IsValueType || ft == typeof(string))
                {
                    f.SetValue(dst, val);
                }
                else if (ft.IsGenericType)
                {
                    var gen = ft.GetGenericTypeDefinition();
                    if (gen == typeof(List<>) || gen == typeof(HashSet<>))
                    {
                        var ctor = ft.GetConstructor(new[] { typeof(IEnumerable<>).MakeGenericType(ft.GetGenericArguments()[0]) });
                        f.SetValue(dst, ctor != null ? ctor.Invoke(new[] { val }) : val);
                    }
                    else if (gen == typeof(Dictionary<,>))
                    {
                        var ctor = ft.GetConstructor(new[] { typeof(IDictionary<,>).MakeGenericType(ft.GetGenericArguments()) });
                        f.SetValue(dst, ctor != null ? ctor.Invoke(new[] { val }) : val);
                    }
                }
            }
        }

        private static void PostClearAll()
        {
            if (localBackup == null) return;
            var live = fOptions?.GetValue(null);
            if (live != null)
                CopySettingsFields(localBackup, live);
            localBackup = null;
        }
    }

    public class GameComponent_EraQuestRewardsMp : GameComponent
    {
        public bool captured;
        private IExposable hostSettings;

        public GameComponent_EraQuestRewardsMp(Game game) { }

        private void SyncSession()
        {
            if (!FieldV2EraQuestRewards.Active || !MP.IsInMultiplayer) return;
            if (!captured && MP.IsHosting)
            {
                hostSettings = FieldV2EraQuestRewards.CloneLiveSettings();
                captured = hostSettings != null;
            }
            if (captured && hostSettings != null)
                FieldV2EraQuestRewards.ApplySnapshot(hostSettings);
        }

        public override void StartedNewGame() { base.StartedNewGame(); SyncSession(); }
        public override void LoadedGame() { base.LoadedGame(); SyncSession(); }
        public override void FinalizeInit() { base.FinalizeInit(); SyncSession(); }

        public override void ExposeData()
        {
            base.ExposeData();
            if (!FieldV2EraQuestRewards.Active) return;
            if (Scribe.mode == LoadSaveMode.Saving && !captured && MP.IsInMultiplayer && MP.IsHosting)
            {
                hostSettings = FieldV2EraQuestRewards.CloneLiveSettings();
                captured = hostSettings != null;
            }
            Scribe_Values.Look(ref captured, "eqrMpCaptured", false);
            if (captured && (Scribe.mode == LoadSaveMode.Saving || Scribe.mode == LoadSaveMode.LoadingVars))
            {
                if (Scribe.mode == LoadSaveMode.LoadingVars && hostSettings == null)
                    hostSettings = FieldV2EraQuestRewards.CreateSettingsInstance();
                if (hostSettings != null && Scribe.EnterNode("eqrMpHostSettings"))
                {
                    try { hostSettings.ExposeData(); }
                    finally { Scribe.ExitNode(); }
                }
            }
            if (Scribe.mode == LoadSaveMode.PostLoadInit && captured && MP.IsInMultiplayer && hostSettings != null)
                FieldV2EraQuestRewards.ApplySnapshot(hostSettings);
        }
    }

    // =========================================================================
    // 4. UFHICHE.AdaptiveVehicleGate (3851653350)
    // =========================================================================
    [MpCompatFor("UFHICHE.AdaptiveVehicleGate")]
    public class FieldV2AdaptiveVehicleGate
    {
        private const string Tag = "[MPCompat - AdaptiveVehicleGate] ";
        private static FieldInfo fPassageBarrier;
        private static ThingDef barrierDef;

        public FieldV2AdaptiveVehicleGate(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                int patched = 0;

                var gateType = AccessTools.TypeByName("AdaptiveVehicleGate.Building_AdaptiveGate");
                if (gateType == null)
                {
                    Log.Warning(Tag + "Building_AdaptiveGate not found, skipped.");
                    return;
                }

                // P0: SelectMode(Operation) gizmo sync
                var opType = AccessTools.Inner(gateType, "Operation");
                var mSelect = opType == null ? null : AccessTools.DeclaredMethod(gateType, "SelectMode", new[] { opType });
                if (mSelect != null)
                {
                    MP.RegisterSyncMethod(mSelect);
                    patched++;
                }

                // P0: SpawnSetup(Map, bool respawningAfterLoad) barrier reuse (no nextThingID rollback; avoids ThingsById collisions)
                fPassageBarrier = AccessTools.DeclaredField(gateType, "passageBarrier");
                var mSpawn = AccessTools.DeclaredMethod(gateType, "SpawnSetup", new[] { typeof(Map), typeof(bool) });
                if (mSpawn != null && fPassageBarrier != null)
                {
                    h.Patch(mSpawn, prefix: new HarmonyMethod(typeof(FieldV2AdaptiveVehicleGate), nameof(PreGateSpawnSetup)));
                    patched++;
                }

                Log.Message($"{Tag}installed {patched} hooks.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void PreGateSpawnSetup(Thing __instance, Map map, bool respawningAfterLoad)
        {
            if (!MP.IsInMultiplayer || !respawningAfterLoad || __instance == null || map == null)
                return;

            barrierDef ??= DefDatabase<ThingDef>.GetNamedSilentFail("AVG_ClosedGateBarrier");
            if (barrierDef != null && fPassageBarrier.GetValue(__instance) == null && __instance.Position.InBounds(map))
            {
                var atCell = map.thingGrid.ThingsListAtFast(__instance.Position);
                for (int i = 0; i < atCell.Count; i++)
                {
                    if (atCell[i] != null && atCell[i].def == barrierDef)
                    {
                        fPassageBarrier.SetValue(__instance, atCell[i]);
                        break;
                    }
                }
            }
        }
    }

    // =========================================================================
    // 5. emitbreaker.MIM.WH40k.Psycast (3201589663)
    // =========================================================================
    [MpCompatFor("emitbreaker.MIM.WH40k.Psycast")]
    public class FieldV2MimPsycast
    {
        private const string Tag = "[MPCompat - MIM Psycast] ";
        internal static bool Active;

        private static Type modType, settingsType;
        private static PropertyInfo pSettings;
        private static FieldInfo fSettings;
        private static FieldInfo fPerilsEnabled, fPerilsUnmarked;
        private static FieldInfo fAuraNextReach, fScanNextTick;
        private static bool localBackupCaptured, localPerils = true, localUnmarked = true;

        public FieldV2MimPsycast(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                int patched = 0;

                // 5a) PsycastSettings sync + client edit lock
                modType = AccessTools.TypeByName("MIM40kFactions.Psycast.PsycastMod");
                settingsType = AccessTools.TypeByName("MIM40kFactions.Psycast.PsycastSettings");
                if (modType != null && settingsType != null)
                {
                    pSettings = AccessTools.Property(modType, "Settings");
                    fSettings = AccessTools.Field(modType, "Settings");
                    fPerilsEnabled = AccessTools.Field(settingsType, "perilsEnabled");
                    fPerilsUnmarked = AccessTools.Field(settingsType, "perilsForUnmarkedPsycasts");
                    if ((pSettings != null || fSettings != null) && fPerilsEnabled != null && fPerilsUnmarked != null)
                    {
                        var doWin = AccessTools.DeclaredMethod(modType, "DoSettingsWindowContents");
                        if (doWin != null)
                        {
                            h.Patch(doWin, prefix: new HarmonyMethod(typeof(FieldV2MimPsycast), nameof(PreDoSettingsWindow)));
                            patched++;
                        }
                        var clearAll = AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
                        if (clearAll != null)
                        {
                            h.Patch(clearAll, postfix: new HarmonyMethod(typeof(FieldV2MimPsycast), nameof(PostClearAll)));
                            patched++;
                        }
                        Active = true;
                    }
                }

                // 5b) Multifaction Faction.OfPlayer checks (FloodUnfog, DeepStrike, PsySwap, Auras, TargetFilter)
                var transpiler = new HarmonyMethod(typeof(FieldV2NewModsUtil), nameof(FieldV2NewModsUtil.TranspileOfPlayerChecks));
                foreach (var (tn, mn) in new[] {
                    ("MIM40kFactions.Psycast.Abilities.CompAbilityEffect_PsyDeepStrike", "CanLand"),
                    ("MIM40kFactions.Psycast.Abilities.CompAbilityEffect_PsyDeepStrike", "AICanTargetNow"),
                    ("MIM40kFactions.Psycast.Abilities.CompAbilityEffect_PsyDeepStrike", "Apply"),
                    ("MIM40kFactions.Psycast.Abilities.CompAbilityEffect_PsySwap", "Land"),
                    ("MIM40kFactions.Psycast.Keywords.PsyEffectTargetFilter", "Matches"),
                })
                {
                    var t = AccessTools.TypeByName(tn);
                    var m = t == null ? null : AccessTools.DeclaredMethod(t, mn);
                    if (m != null)
                    {
                        h.Patch(m, transpiler: transpiler);
                        patched++;
                    }
                }

                // HediffComp_PsyGiveHediffsInRange: transpile any method comparing Faction.OfPlayer + save nextScanTick
                var rangeType = AccessTools.TypeByName("MIM40kFactions.Psycast.Keywords.HediffComp_PsyGiveHediffsInRange");
                if (rangeType != null)
                {
                    fScanNextTick = AccessTools.DeclaredField(rangeType, "nextScanTick");
                    var mExpose = AccessTools.DeclaredMethod(rangeType, "CompExposeData", Type.EmptyTypes);
                    if (mExpose != null && fScanNextTick != null)
                    {
                        h.Patch(mExpose, postfix: new HarmonyMethod(typeof(FieldV2MimPsycast), nameof(PostPsyRangeExpose)));
                        patched++;
                    }
                    var getOfPlayer = AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
                    foreach (var m in AccessTools.GetDeclaredMethods(rangeType))
                    {
                        if (m.IsAbstract || m.ContainsGenericParameters) continue;
                        try
                        {
                            var ins = PatchProcessor.GetCurrentInstructions(m);
                            bool usesOfPlayer = false;
                            for (int i = 0; i < ins.Count; i++)
                                if (ins[i].Calls(getOfPlayer)) { usesOfPlayer = true; break; }
                            if (usesOfPlayer)
                            {
                                h.Patch(m, transpiler: transpiler);
                                patched++;
                            }
                        }
                        catch { }
                    }
                }

                // 5c) HediffComp_AuraLink: save nextReachCheck + LineInView camera null guard
                var auraType = AccessTools.TypeByName("MIM40kFactions.Psycast.Keywords.HediffComp_AuraLink");
                if (auraType != null)
                {
                    fAuraNextReach = AccessTools.DeclaredField(auraType, "nextReachCheck");
                    var mExpose = AccessTools.DeclaredMethod(auraType, "CompExposeData", Type.EmptyTypes);
                    if (mExpose != null && fAuraNextReach != null)
                    {
                        h.Patch(mExpose, postfix: new HarmonyMethod(typeof(FieldV2MimPsycast), nameof(PostPsyAuraExpose)));
                        patched++;
                    }
                    var mLine = AccessTools.DeclaredMethod(auraType, "LineInView", Type.EmptyTypes);
                    if (mLine != null)
                    {
                        h.Patch(mLine, prefix: new HarmonyMethod(typeof(FieldV2NewModsUtil), nameof(FieldV2NewModsUtil.PreLineInViewNullCamera)));
                        patched++;
                    }
                }

                Log.Message($"{Tag}installed {patched} hooks.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static object GetSettingsObj()
            => pSettings != null ? pSettings.GetValue(null) : fSettings?.GetValue(null);

        internal static void ReadSettings(out bool perils, out bool unmarked)
        {
            var s = GetSettingsObj();
            perils = s == null || (bool)fPerilsEnabled.GetValue(s);
            unmarked = s == null || (bool)fPerilsUnmarked.GetValue(s);
        }

        internal static void ApplySettings(bool perils, bool unmarked)
        {
            var s = GetSettingsObj();
            if (s == null) return;
            if (!localBackupCaptured)
            {
                localPerils = (bool)fPerilsEnabled.GetValue(s);
                localUnmarked = (bool)fPerilsUnmarked.GetValue(s);
                localBackupCaptured = true;
            }
            fPerilsEnabled.SetValue(s, perils);
            fPerilsUnmarked.SetValue(s, unmarked);
        }

        private static bool PreDoSettingsWindow(UnityEngine.Rect inRect)
        {
            if (!MP.IsInMultiplayer) return true;
            Widgets.Label(inRect, "MIM WH40k Psycast perils settings are locked to the host's session settings during multiplayer. Change them from the main menu before hosting.");
            return false;
        }

        private static void PostClearAll()
        {
            if (!localBackupCaptured) return;
            var s = GetSettingsObj();
            if (s != null)
            {
                fPerilsEnabled.SetValue(s, localPerils);
                fPerilsUnmarked.SetValue(s, localUnmarked);
            }
            localBackupCaptured = false;
        }

        private static void PostPsyAuraExpose(object __instance)
            => FieldV2NewModsUtil.ExposeIntField(__instance, fAuraNextReach, "mp_nextReachCheck", 0);

        private static void PostPsyRangeExpose(object __instance)
            => FieldV2NewModsUtil.ExposeIntField(__instance, fScanNextTick, "mp_nextScanTick", 0);
    }

    public class GameComponent_MimPsycastMp : GameComponent
    {
        public bool captured;
        public bool perilsEnabled = true;
        public bool perilsUnmarked = true;

        public GameComponent_MimPsycastMp(Game game) { }

        private void SyncSession()
        {
            if (!FieldV2MimPsycast.Active || !MP.IsInMultiplayer) return;
            if (!captured && MP.IsHosting)
            {
                FieldV2MimPsycast.ReadSettings(out perilsEnabled, out perilsUnmarked);
                captured = true;
            }
            if (captured)
                FieldV2MimPsycast.ApplySettings(perilsEnabled, perilsUnmarked);
        }

        public override void StartedNewGame() { base.StartedNewGame(); SyncSession(); }
        public override void LoadedGame() { base.LoadedGame(); SyncSession(); }
        public override void FinalizeInit() { base.FinalizeInit(); SyncSession(); }

        public override void ExposeData()
        {
            base.ExposeData();
            if (!FieldV2MimPsycast.Active) return;
            if (Scribe.mode == LoadSaveMode.Saving && !captured && MP.IsInMultiplayer && MP.IsHosting)
            {
                FieldV2MimPsycast.ReadSettings(out perilsEnabled, out perilsUnmarked);
                captured = true;
            }
            Scribe_Values.Look(ref captured, "mimPsyMpCaptured", false);
            Scribe_Values.Look(ref perilsEnabled, "mimPsyPerils", true);
            Scribe_Values.Look(ref perilsUnmarked, "mimPsyPerilsUnmarked", true);
            if (Scribe.mode == LoadSaveMode.PostLoadInit && captured && MP.IsInMultiplayer)
                FieldV2MimPsycast.ApplySettings(perilsEnabled, perilsUnmarked);
        }
    }
}
