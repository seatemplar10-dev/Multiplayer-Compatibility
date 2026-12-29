using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Profile;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Do The Rituals Yourselves (woolyung.dotheritualsyourselves, 3511385838) full multifaction &amp; MP determinism compat (DTRY-1 &amp; DTRY-2).
    /// </summary>
    [MpCompatFor("woolyung.dotheritualsyourselves")]
    public class FullDoTheRitualsYourselves
    {
        private const string LogPrefix = "[MPCompat - DoTheRitualsYourselves] ";

        internal static bool Active;

        private static Type wcAutoType, wcPolicyType, extraDataType, ritualType, ritualGroupType, ritualListerType, ritualStarterType;
        private static Type policyType, editablePolicyType;
        private static Type mainTabType, dialogAssignType, dialogEditPolicyType;

        // WorldComponent_AutoRituals fields/methods
        private static PropertyInfo pAutoInstance;
        private static FieldInfo fExtraDatas, fNextRitualTick;
        private static MethodInfo mGetExtraData, mGetRitualPolicy, mAutoTick;
        private static Func<object, IDictionary> gExtraDatas;
        private static Action<object, IDictionary> sExtraDatas;
        private static Func<object, int> gNextRitualTick;
        private static Action<object, int> sNextRitualTick;
        private static FastInvokeHandler autoTickHandler;
        private static FastInvokeHandler autoInstanceGetter;
        private static ConstructorInfo extraDatasDictCtor;
        private static RimWorld.Planet.World cachedAutoWorld;
        private static object cachedAutoComp;
        private static readonly List<Faction> tickFactionsBuf = new List<Faction>(8);

        internal sealed class DtryLiveSlot
        {
            public int nextRitualTick;
            public IDictionary extraDatas;
        }

        internal static bool CanFastSwap => extraDatasDictCtor != null && fExtraDatas != null && fNextRitualTick != null;

        // RitualExtraData fields
        private static FieldInfo fAutoStart, fPolicyId, fNextCheckTick, fRitualSpot, fRoles;

        // Ritual / RitualGroup / RitualLister / RitualStarter
        private static PropertyInfo pRitualId, pRitualPrecept;
        private static MethodInfo mGetRitualGroups, mGetAllRituals, mTryStart1, mTryStart5;

        // WorldComponent_RitualPolicy / RitualPolicy
        private static PropertyInfo pPolicyInstance;
        private static FieldInfo fPolicies, fNextPolicyId;
        private static MethodInfo mInsertPolicy, mRemovePolicy, mGetPolicy;
        private static FieldInfo fPolLabel, fPolMinPawn, fPolMaxNonRole, fPolAvgMood, fPolTime, fPolInvertTime, fPolMinQual;
        private static FieldInfo fPolPawnHealth, fPolPawnMood, fPolExceptRest, fPolRespectArea, fPolAllowCol, fPolAllowSlave, fPolAllowOtherIdeo;
        private static PropertyInfo pPolIsConst;
        private static ConstructorInfo editablePolicyCtor;

        // Dialog fields
        private static FieldInfo fAssignRitual, fAssignExtra;
        private static FieldInfo fEditSelectedPolicy;

        // UI / Tick state
        [ThreadStatic] private static bool inTick;
        [ThreadStatic] private static bool inAutoRitualsDraw;
        [ThreadStatic] private static bool inAssignRoleCtor;
        [ThreadStatic] private static bool inDtrySwap;
        private static readonly Dictionary<object, int> extraToRitualId = new Dictionary<object, int>();
        private static readonly Dictionary<object, PolicyEditBuffer> policyEditBuffers = new Dictionary<object, PolicyEditBuffer>();

        private sealed class PolicyEditBuffer
        {
            public int policyId;
            public object realPolicy;
            public object workingCopy;
        }

        public FullDoTheRitualsYourselves(ModContentPack mod)
        {
            wcAutoType = AccessTools.TypeByName("DoTheRitualsYourselves.WorldComponents.WorldComponent_AutoRituals");
            wcPolicyType = AccessTools.TypeByName("DoTheRitualsYourselves.WorldComponents.WorldComponent_RitualPolicy");
            extraDataType = AccessTools.TypeByName("DoTheRitualsYourselves.Extra.RitualExtraData");
            ritualType = AccessTools.TypeByName("DoTheRitualsYourselves.Lister.Rituals.Ritual");
            ritualGroupType = AccessTools.TypeByName("DoTheRitualsYourselves.Lister.Group.RitualGroup");
            ritualListerType = AccessTools.TypeByName("DoTheRitualsYourselves.RitualLister");
            ritualStarterType = AccessTools.TypeByName("DoTheRitualsYourselves.Core.RitualStarter");
            policyType = AccessTools.TypeByName("DoTheRitualsYourselves.RitualPolicies.RitualPolicy");
            editablePolicyType = AccessTools.TypeByName("DoTheRitualsYourselves.RitualPolicies.RitualPolicy_Editable");
            mainTabType = AccessTools.TypeByName("DoTheRitualsYourselves.Windows.MainTabWindow_AutoRituals");
            dialogAssignType = AccessTools.TypeByName("DoTheRitualsYourselves.Windows.Dialog_AssignRole");
            dialogEditPolicyType = AccessTools.TypeByName("DoTheRitualsYourselves.Windows.Dialog_EditRitualPolicy");

            if (wcAutoType == null || wcPolicyType == null || extraDataType == null || ritualType == null || ritualStarterType == null)
            {
                Log.Error(LogPrefix + "core types not found, compat inactive");
                return;
            }

            pAutoInstance = AccessTools.Property(wcAutoType, "Instance");
            fExtraDatas = AccessTools.Field(wcAutoType, "extraDatas");
            fNextRitualTick = AccessTools.Field(wcAutoType, "nextRitualTick");
            mGetExtraData = AccessTools.DeclaredMethod(wcAutoType, "GetRitualExtraData", new[] { typeof(int) });
            mGetRitualPolicy = AccessTools.DeclaredMethod(wcAutoType, "GetRitualPolicy", new[] { typeof(int) });
            mAutoTick = AccessTools.DeclaredMethod(wcAutoType, "WorldComponentTick");

            gExtraDatas = FastField.MakeGetter<IDictionary>(fExtraDatas);
            sExtraDatas = FastField.MakeSetter<IDictionary>(fExtraDatas);
            gNextRitualTick = FastField.MakeGetter<int>(fNextRitualTick);
            sNextRitualTick = FastField.MakeSetter<int>(fNextRitualTick);
            extraDatasDictCtor = fExtraDatas?.FieldType.GetConstructor(Type.EmptyTypes);
            var mAutoInst = pAutoInstance?.GetGetMethod(true);
            if (mAutoInst != null) autoInstanceGetter = MethodInvoker.GetHandler(mAutoInst);
            if (mAutoTick != null) autoTickHandler = MethodInvoker.GetHandler(mAutoTick);

            fAutoStart = AccessTools.Field(extraDataType, "autoStart");
            fPolicyId = AccessTools.Field(extraDataType, "policyID");
            fNextCheckTick = AccessTools.Field(extraDataType, "nextCheckTick");
            fRitualSpot = AccessTools.Field(extraDataType, "ritualSpot");
            fRoles = AccessTools.Field(extraDataType, "roles");

            pRitualId = AccessTools.Property(ritualType, "Id");
            pRitualPrecept = AccessTools.Property(ritualType, "Precept");
            mGetRitualGroups = ritualListerType == null ? null : AccessTools.Method(ritualListerType, "GetRitualGroups");
            mGetAllRituals = ritualGroupType == null ? null : AccessTools.Method(ritualGroupType, "GetAllRituals");
            mTryStart1 = AccessTools.DeclaredMethod(ritualStarterType, "TryStart", new[] { ritualType });
            mTryStart5 = AccessTools.DeclaredMethod(ritualStarterType, "TryStart",
                new[] { ritualType, typeof(string).MakeByRefType(), typeof(bool), typeof(bool), typeof(Map) });

            pPolicyInstance = AccessTools.Property(wcPolicyType, "Instance");
            fPolicies = AccessTools.Field(wcPolicyType, "policies");
            fNextPolicyId = AccessTools.Field(wcPolicyType, "nextID");
            mInsertPolicy = AccessTools.DeclaredMethod(wcPolicyType, "InsertPolicy");
            mRemovePolicy = AccessTools.DeclaredMethod(wcPolicyType, "RemovePolicy");
            mGetPolicy = AccessTools.DeclaredMethod(wcPolicyType, "GetPolicy", new[] { typeof(int) });

            if (policyType != null)
            {
                fPolLabel = AccessTools.Field(policyType, "label");
                fPolMinPawn = AccessTools.Field(policyType, "minPawnCount");
                fPolMaxNonRole = AccessTools.Field(policyType, "maxNonRoleCount");
                fPolAvgMood = AccessTools.Field(policyType, "avgMood");
                fPolTime = AccessTools.Field(policyType, "time");
                fPolInvertTime = AccessTools.Field(policyType, "invertTime");
                fPolMinQual = AccessTools.Field(policyType, "minQuality");
                fPolPawnHealth = AccessTools.Field(policyType, "pawnHealth");
                fPolPawnMood = AccessTools.Field(policyType, "pawnMood");
                fPolExceptRest = AccessTools.Field(policyType, "exceptResting");
                fPolRespectArea = AccessTools.Field(policyType, "respectAllowedArea");
                fPolAllowCol = AccessTools.Field(policyType, "allowColonist");
                fPolAllowSlave = AccessTools.Field(policyType, "allowSlave");
                fPolAllowOtherIdeo = AccessTools.Field(policyType, "allowOtherIdeo");
                pPolIsConst = AccessTools.Property(policyType, "IsConst");
            }
            if (editablePolicyType != null)
                editablePolicyCtor = AccessTools.Constructor(editablePolicyType, new[] { typeof(string) });

            if (dialogAssignType != null)
            {
                fAssignRitual = AccessTools.Field(dialogAssignType, "ritual");
                fAssignExtra = AccessTools.Field(dialogAssignType, "extra");
            }
            if (dialogEditPolicyType != null)
                fEditSelectedPolicy = AccessTools.Field(dialogEditPolicyType, "selectedPolicy");

            var h = MpCompat.harmony;

            // 1) UnityEngine.Random determinism:
            //    - PatchUnityRand on WorldComponentTick (uses Verse.Rand deterministically)
            //    - Transpile RitualExtraData.ExposeData to replace UnityEngine.Random.Range(2500, 7500) with constant 5000 (zero RNG on load!)
            if (mAutoTick != null)
                PatchingUtilities.PatchUnityRand(new MethodBase[] { mAutoTick }, false);

            var extraExpose = AccessTools.DeclaredMethod(extraDataType, "ExposeData");
            if (extraExpose != null)
                h.Patch(extraExpose, transpiler: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(TranspileExtraExposeRand)));

            // 2) Register SyncMethods (all primitive/Pawn/Thing/Map/Precept_Ritual args -> 100% serializer-safe).
            MP.RegisterSyncMethod(typeof(FullDoTheRitualsYourselves), nameof(SyncCancelRitual));
            MP.RegisterSyncMethod(typeof(FullDoTheRitualsYourselves), nameof(SyncManualStartRitual));
            MP.RegisterSyncMethod(typeof(FullDoTheRitualsYourselves), nameof(SyncSetAutoStart));
            MP.RegisterSyncMethod(typeof(FullDoTheRitualsYourselves), nameof(SyncSetRitualPolicy));
            MP.RegisterSyncMethod(typeof(FullDoTheRitualsYourselves), nameof(SyncSetRitualSpot));
            MP.RegisterSyncMethod(typeof(FullDoTheRitualsYourselves), nameof(SyncSetRitualRoles));
            MP.RegisterSyncMethod(typeof(FullDoTheRitualsYourselves), nameof(SyncInsertPolicy));
            MP.RegisterSyncMethod(typeof(FullDoTheRitualsYourselves), nameof(SyncRemovePolicy));
            MP.RegisterSyncMethod(typeof(FullDoTheRitualsYourselves), nameof(SyncRenamePolicy));
            MP.RegisterSyncMethod(typeof(FullDoTheRitualsYourselves), nameof(SyncUpdatePolicy));

            // 3) Per-faction isolation hooks (MpLifecycleBridge + WorldComponentTick + RitualStarter.TryStart map scope + read-only UI GetRitualExtraData/GetRitualPolicy).
            MpLifecycleBridge.SubscribeFactionContextChanged(OnFactionContextChanged, LifecyclePriority.Normal, h);

            if (mAutoTick != null)
                h.Patch(mAutoTick, prefix: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(PreWorldComponentTick)));

            if (mTryStart1 != null)
                h.Patch(mTryStart1, prefix: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(PreTryStartAuto)));

            if (mTryStart5 != null)
                h.Patch(mTryStart5, prefix: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(PreTryStartManual)));

            if (mGetExtraData != null)
                h.Patch(mGetExtraData, prefix: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(PreGetRitualExtraData)));

            if (mGetRitualPolicy != null)
                h.Patch(mGetRitualPolicy, prefix: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(PreGetRitualPolicy)));

            // 4) Sync MainTabWindow_AutoRituals UI mutations.
            if (mainTabType != null)
            {
                var doWin = AccessTools.DeclaredMethod(mainTabType, "DoWindowContents");
                if (doWin != null)
                    h.Patch(doWin,
                        prefix: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(PreMainTabDraw)),
                        finalizer: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(FinalizerMainTabDraw)));

                var assignSpot = AccessTools.DeclaredMethod(mainTabType, "AssignRitualSpot");
                if (assignSpot != null)
                    h.Patch(assignSpot, prefix: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(PreAssignRitualSpot)));

                var clearSpot = AccessTools.DeclaredMethod(mainTabType, "ClearRitualSpot");
                if (clearSpot != null)
                    h.Patch(clearSpot, prefix: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(PreClearRitualSpot)));
            }

            var cancelRitual = AccessTools.DeclaredMethod(typeof(LordJob_Ritual), nameof(LordJob_Ritual.Cancel));
            if (cancelRitual != null)
                h.Patch(cancelRitual, prefix: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(PreLordJobRitualCancel)));

            var winAdd = AccessTools.DeclaredMethod(typeof(WindowStack), nameof(WindowStack.Add), new[] { typeof(Window) });
            if (winAdd != null)
                h.Patch(winAdd, prefix: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(PreWindowStackAdd)));

            // 5) Dialog_AssignRole working copy isolation & synced commit on close/drop/remove.
            if (dialogAssignType != null)
            {
                var ctor = AccessTools.Constructor(dialogAssignType, new[] { ritualType });
                if (ctor != null)
                    h.Patch(ctor,
                        prefix: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(PreAssignRoleCtor)),
                        finalizer: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(FinalizerAssignRoleCtor)));
            }

            // 6) Dialog_EditRitualPolicy & WorldComponent_RitualPolicy sync.
            if (mInsertPolicy != null)
                h.Patch(mInsertPolicy, prefix: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(PreInsertPolicy)));
            if (mRemovePolicy != null)
                h.Patch(mRemovePolicy, prefix: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(PreRemovePolicy)));

            var setRenamable = policyType == null ? null : AccessTools.PropertySetter(policyType, "RenamableLabel");
            if (setRenamable != null)
                h.Patch(setRenamable, prefix: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(PreSetPolicyRename)));

            if (dialogEditPolicyType != null)
            {
                var editDoWin = AccessTools.DeclaredMethod(dialogEditPolicyType, "DoWindowContents");
                if (editDoWin != null)
                    h.Patch(editDoWin,
                        prefix: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(PreEditPolicyDraw)),
                        finalizer: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(FinalizerEditPolicyDraw)));
            }

            var winPreClose = AccessTools.DeclaredMethod(typeof(Window), nameof(Window.PreClose));
            if (winPreClose != null)
                h.Patch(winPreClose, prefix: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(PreWindowClose)));

            var clearAll = AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
            if (clearAll != null)
                h.Patch(clearAll, postfix: new HarmonyMethod(typeof(FullDoTheRitualsYourselves), nameof(PostClearAllMapsAndWorld)));

            Active = true;
            Log.Message(LogPrefix + "Full multifaction & MP determinism compat installed (ExposeData RNG fix, per-faction auto-rituals, map-scoped TryStart, synced UI/roles/policies).");
        }

        // ---- ExposeData UnityEngine.Random.Range(int, int) -> fixed 5000 ----

        public static int FixedExposeDefault(int min, int max) => MP.IsInMultiplayer ? 5000 : UnityEngine.Random.Range(min, max);

        private static IEnumerable<CodeInstruction> TranspileExtraExposeRand(IEnumerable<CodeInstruction> instr)
        {
            var unityRangeInt = AccessTools.Method(typeof(UnityEngine.Random), nameof(UnityEngine.Random.Range), new[] { typeof(int), typeof(int) });
            var fixedM = AccessTools.Method(typeof(FullDoTheRitualsYourselves), nameof(FixedExposeDefault));
            foreach (var ci in instr)
            {
                if (unityRangeInt != null && ci.Calls(unityRangeInt))
                {
                    var repl = new CodeInstruction(OpCodes.Call, fixedM);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                }
                else yield return ci;
            }
        }

        // ---- Faction Helpers ----

        internal static bool IsRealPlayer(Faction f)
            => f != null && f.IsPlayer && !TribalsEraStore.IsSpectator(f, TribalsEraStore.Spectator());

        internal static object GetAutoComp()
        {
            var world = Find.World;
            if (world == null) return null;
            if (ReferenceEquals(world, cachedAutoWorld) && cachedAutoComp != null)
                return cachedAutoComp;
            object comp = autoInstanceGetter != null ? autoInstanceGetter(null) : pAutoInstance?.GetValue(null);
            if (comp != null)
            {
                cachedAutoWorld = world;
                cachedAutoComp = comp;
            }
            return comp;
        }

        private static object GetPolicyComp() => pPolicyInstance?.GetValue(null);

        private static bool IsUiContext() => MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand;

        // ---- FactionContext Swap Hooks ----

        private static void OnFactionContextChanged(Faction faction)
        {
            if (Scribe.mode == LoadSaveMode.Inactive && MP.IsInMultiplayer)
                GameComponent_DtryMp.Instance?.SwapToFaction(faction ?? Faction.OfPlayerSilentFail);
        }

        // ---- Per-Faction WorldComponentTick & Map-Scoped TryStart ----

        private static bool PreWorldComponentTick(object __instance)
        {
            if (!MP.IsInMultiplayer || inTick) return true;
            // WorldComponent_AutoRituals.WorldComponentTick returns immediately when TicksGame % 10 != 0.
            if (Find.TickManager == null || Find.TickManager.TicksGame % 10 != 0) return false;
            var mpComp = GameComponent_DtryMp.Instance;
            if (mpComp == null || Find.World == null || Find.World.factionManager == null) return false;

            tickFactionsBuf.Clear();
            try
            {
                var allFactions = Find.World.factionManager.AllFactionsListForReading;
                var spec = TribalsEraStore.Spectator();
                for (int i = 0; i < allFactions.Count; i++)
                {
                    var f = allFactions[i];
                    if (f != null && f.IsPlayer && !TribalsEraStore.IsSpectator(f, spec))
                        tickFactionsBuf.Add(f);
                }
                if (tickFactionsBuf.Count > 1)
                    tickFactionsBuf.Sort((a, b) => a.loadID.CompareTo(b.loadID));

                for (int i = 0; i < tickFactionsBuf.Count; i++)
                {
                    var f = tickFactionsBuf[i];
                    FullCust3.Push(null, f);
                    inTick = true;
                    try
                    {
                        TribalsEraStore.Ensure();
                        mpComp.SwapToFaction(f);
                        if (autoTickHandler != null) autoTickHandler(__instance);
                        else mAutoTick?.Invoke(__instance, null);
                        mpComp.FlushActiveFaction();
                    }
                    finally
                    {
                        inTick = false;
                        FullCust3.Pop(null);
                    }
                }
            }
            finally
            {
                tickFactionsBuf.Clear();
            }
            return false;
        }

        private static bool PreTryStartAuto(object ritual, ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = false;
            if (ritual == null || mTryStart5 == null) return false;
            var activeFaction = Faction.OfPlayerSilentFail;
            if (!IsRealPlayer(activeFaction)) return false;

            int ritualId = (int)pRitualId.GetValue(ritual);
            var autoComp = GetAutoComp();
            var extra = autoComp != null ? mGetExtraData.Invoke(autoComp, new object[] { ritualId }) : null;
            if (extra == null || !(bool)fAutoStart.GetValue(extra)) return false;

            var spot = fRitualSpot.GetValue(extra) as Thing;
            if (spot != null && spot.Spawned && spot.Map != null && spot.Map.ParentFaction == activeFaction)
            {
                var args = new object[] { ritual, "", false, false, spot.Map };
                if ((bool)mTryStart5.Invoke(null, args))
                {
                    __result = true;
                    return false;
                }
            }

            if (Find.Maps != null)
            {
                var ownMaps = Find.Maps.Where(m => m != null && m.ParentFaction == activeFaction).OrderBy(m => m.uniqueID).ToList();
                for (int i = 0; i < ownMaps.Count; i++)
                {
                    var args = new object[] { ritual, "", false, false, ownMaps[i] };
                    if ((bool)mTryStart5.Invoke(null, args))
                    {
                        __result = true;
                        return false;
                    }
                }
            }
            return false;
        }

        // ---- Non-mutating UI GetRitualExtraData / GetRitualPolicy ----

        private static object CloneExtraData(object src)
        {
            var copy = Activator.CreateInstance(extraDataType);
            if (src == null) return copy;
            fAutoStart.SetValue(copy, fAutoStart.GetValue(src));
            fPolicyId.SetValue(copy, fPolicyId.GetValue(src));
            fNextCheckTick.SetValue(copy, fNextCheckTick.GetValue(src));
            fRitualSpot.SetValue(copy, fRitualSpot.GetValue(src));
            var srcRoles = fRoles.GetValue(src) as Dictionary<string, List<Pawn>>;
            var dstRoles = new Dictionary<string, List<Pawn>>();
            if (srcRoles != null)
            {
                foreach (var kv in srcRoles)
                    dstRoles[kv.Key] = kv.Value != null ? new List<Pawn>(kv.Value) : new List<Pawn>();
            }
            fRoles.SetValue(copy, dstRoles);
            return copy;
        }

        private static bool PreGetRitualExtraData(object __instance, int ritualID, ref object __result)
        {
            if (!MP.IsInMultiplayer) return true;
            var dict = fExtraDatas.GetValue(__instance) as IDictionary;
            if (inAssignRoleCtor)
            {
                object existing = (dict != null && dict.Contains(ritualID)) ? dict[ritualID] : null;
                __result = CloneExtraData(existing);
                return false;
            }
            if (IsUiContext())
            {
                if (dict != null && dict.Contains(ritualID))
                {
                    __result = dict[ritualID];
                }
                else
                {
                    __result = Activator.CreateInstance(extraDataType);
                }
                if (__result != null) extraToRitualId[__result] = ritualID;
                return false;
            }
            return true;
        }

        private static bool PreGetRitualPolicy(object __instance, int ritualID, ref object __result)
        {
            if (!IsUiContext()) return true;
            var dict = fExtraDatas.GetValue(__instance) as IDictionary;
            int policyId = 1;
            if (dict != null && dict.Contains(ritualID) && dict[ritualID] != null)
                policyId = (int)fPolicyId.GetValue(dict[ritualID]);
            var polComp = GetPolicyComp();
            var pol = polComp != null ? mGetPolicy.Invoke(polComp, new object[] { policyId }) : null;
            if (pol == null && polComp != null)
                pol = mGetPolicy.Invoke(polComp, new object[] { 0 });
            __result = pol;
            return false;
        }

        // ---- MainTabWindow_AutoRituals UI Sync ----

        private sealed class MainTabSnapshot
        {
            public readonly Dictionary<int, (object extra, bool autoStart, int policyId, Thing spot)> rows =
                new Dictionary<int, (object, bool, int, Thing)>();
        }

        private static void PreMainTabDraw(ref MainTabSnapshot __state)
        {
            __state = null;
            if (!IsUiContext()) return;
            GameComponent_DtryMp.Instance?.EnsureActiveFaction(Faction.OfPlayerSilentFail);
            extraToRitualId.Clear();
            var snap = new MainTabSnapshot();
            var autoComp = GetAutoComp();
            if (autoComp != null && fExtraDatas.GetValue(autoComp) is IDictionary dict)
            {
                foreach (DictionaryEntry de in dict)
                {
                    int rid = (int)de.Key;
                    var ex = de.Value;
                    if (ex == null) continue;
                    extraToRitualId[ex] = rid;
                    snap.rows[rid] = (ex, (bool)fAutoStart.GetValue(ex), (int)fPolicyId.GetValue(ex), fRitualSpot.GetValue(ex) as Thing);
                }
            }
            __state = snap;
            inAutoRitualsDraw = true;
        }

        private static Exception FinalizerMainTabDraw(MainTabSnapshot __state, Exception __exception)
        {
            inAutoRitualsDraw = false;
            if (__state == null) return __exception;

            // Detect any checkbox toggle on existing OR ephemeral rows and route through SyncSetAutoStart; revert unsynced ritualSpot clears.
            foreach (var kv in extraToRitualId.ToList())
            {
                var ex = kv.Key;
                int rid = kv.Value;
                if (ex == null) continue;
                bool curAuto = (bool)fAutoStart.GetValue(ex);
                Thing curSpot = fRitualSpot.GetValue(ex) as Thing;
                if (__state.rows.TryGetValue(rid, out var prev))
                {
                    if (curAuto != prev.autoStart)
                    {
                        fAutoStart.SetValue(ex, prev.autoStart);
                        SyncSetAutoStart(rid, curAuto);
                    }
                    if (curSpot != prev.spot)
                    {
                        // Revert silent despawn clear on UI render.
                        fRitualSpot.SetValue(ex, prev.spot);
                    }
                }
                else if (curAuto)
                {
                    // Ephemeral row toggled autoStart from default false -> true.
                    fAutoStart.SetValue(ex, false);
                    SyncSetAutoStart(rid, true);
                }
            }
            return __exception;
        }

        private static bool PreLordJobRitualCancel(LordJob_Ritual __instance)
        {
            if (!inAutoRitualsDraw || !IsUiContext()) return true;
            if (__instance?.Map != null && __instance.Ritual != null)
                SyncCancelRitual(__instance.Map, __instance.Ritual);
            return false;
        }

        private static bool PreTryStartManual(object ritual, ref string reason, bool forced, bool simulated, Map map, ref bool __result)
        {
            if (!inAutoRitualsDraw || simulated || !IsUiContext()) return true;
            if (ritual != null)
            {
                int rid = (int)pRitualId.GetValue(ritual);
                SyncManualStartRitual(rid, map ?? Find.CurrentMap);
            }
            __result = true;
            return false;
        }

        private static bool PreAssignRitualSpot(Precept_Ritual ritual, object extra, Delegate validator)
        {
            if (!IsUiContext()) return true;
            if (extra == null || !extraToRitualId.TryGetValue(extra, out int rid))
                return false;

            var tp = new TargetingParameters
            {
                canTargetBuildings = true,
                validator = t => validator != null && (bool)validator.DynamicInvoke(t, ritual)
            };
            Find.Targeter.BeginTargeting(tp, target =>
            {
                SyncSetRitualSpot(rid, target.Thing);
            }, null);
            return false;
        }

        private static bool PreClearRitualSpot(object extra)
        {
            if (!IsUiContext()) return true;
            if (extra != null && extraToRitualId.TryGetValue(extra, out int rid))
                SyncSetRitualSpot(rid, null);
            return false;
        }

        private static void PreWindowStackAdd(Window window)
        {
            if (!inAutoRitualsDraw || !IsUiContext() || !(window is FloatMenu fm)) return;
            if (fm.options == null) return;
            for (int i = 0; i < fm.options.Count; i++)
            {
                var opt = fm.options[i];
                if (opt?.action == null) continue;
                var origAction = opt.action;
                // Snapshot extraToRitualId so FloatMenu policy selection detects policyID writes and syncs them!
                var tracked = new List<(object extra, int rid, int oldPol)>();
                foreach (var kv in extraToRitualId)
                {
                    if (kv.Key != null)
                        tracked.Add((kv.Key, kv.Value, (int)fPolicyId.GetValue(kv.Key)));
                }
                opt.action = () =>
                {
                    origAction();
                    for (int k = 0; k < tracked.Count; k++)
                    {
                        var t = tracked[k];
                        int newPol = (int)fPolicyId.GetValue(t.extra);
                        if (newPol != t.oldPol)
                        {
                            fPolicyId.SetValue(t.extra, t.oldPol);
                            SyncSetRitualPolicy(t.rid, newPol);
                            break;
                        }
                    }
                };
            }
        }

        // ---- Dialog_AssignRole Working Copy & Sync ----

        private static void PreAssignRoleCtor()
        {
            if (IsUiContext()) inAssignRoleCtor = true;
        }

        private static Exception FinalizerAssignRoleCtor(Exception __exception)
        {
            inAssignRoleCtor = false;
            return __exception;
        }

        private static void CommitAssignRoleDialog(Window win)
        {
            if (win == null || fAssignRitual == null || fAssignExtra == null) return;
            var ritual = fAssignRitual.GetValue(win);
            var extra = fAssignExtra.GetValue(win);
            if (ritual == null || extra == null) return;

            int rid = (int)pRitualId.GetValue(ritual);
            var roles = fRoles.GetValue(extra) as Dictionary<string, List<Pawn>>;
            var keys = new List<string>();
            var counts = new List<int>();
            var flat = new List<Pawn>();
            if (roles != null)
            {
                foreach (var kv in roles.OrderBy(x => x.Key, StringComparer.Ordinal))
                {
                    keys.Add(kv.Key);
                    var list = kv.Value ?? new List<Pawn>();
                    int c = 0;
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (list[i] != null && !list[i].Destroyed)
                        {
                            flat.Add(list[i]);
                            c++;
                        }
                    }
                    counts.Add(c);
                }
            }
            SyncSetRitualRoles(rid, keys.ToArray(), counts.ToArray(), flat.ToArray());
        }

        // ---- Dialog_EditRitualPolicy & WorldComponent_RitualPolicy Sync ----

        private static int FindPolicyId(object policy)
        {
            var polComp = GetPolicyComp();
            if (polComp == null || policy == null) return -1;
            if (fPolicies.GetValue(polComp) is IDictionary dict)
            {
                foreach (DictionaryEntry de in dict)
                {
                    if (ReferenceEquals(de.Value, policy)) return (int)de.Key;
                }
            }
            return -1;
        }

        private static bool PreInsertPolicy(object policy)
        {
            if (!IsUiContext()) return true;
            string label = policy != null ? (fPolLabel?.GetValue(policy) as string ?? "Policy") : "Policy";
            SyncInsertPolicy(label);
            return false;
        }

        private static bool PreRemovePolicy(object policy)
        {
            if (!IsUiContext()) return true;
            int id = FindPolicyId(policy);
            // If policy is our working copy inside Dialog_EditRitualPolicy, map back to real id.
            if (id < 0)
            {
                foreach (var buf in policyEditBuffers.Values)
                {
                    if (ReferenceEquals(buf.workingCopy, policy) || ReferenceEquals(buf.realPolicy, policy))
                    {
                        id = buf.policyId;
                        break;
                    }
                }
            }
            if (id >= 0) SyncRemovePolicy(id);
            return false;
        }

        private static bool PreSetPolicyRename(object __instance, string value)
        {
            if (!IsUiContext()) return true;
            int id = FindPolicyId(__instance);
            if (id < 0)
            {
                foreach (var buf in policyEditBuffers.Values)
                {
                    if (ReferenceEquals(buf.workingCopy, __instance) || ReferenceEquals(buf.realPolicy, __instance))
                    {
                        id = buf.policyId;
                        fPolLabel?.SetValue(buf.workingCopy, value);
                        break;
                    }
                }
            }
            if (id >= 0) SyncRenamePolicy(id, value);
            return false;
        }

        private static object CloneEditablePolicy(object src)
        {
            if (src == null || editablePolicyCtor == null) return null;
            var copy = editablePolicyCtor.Invoke(new object[] { fPolLabel?.GetValue(src) as string ?? "" });
            CopyPolicyFields(src, copy);
            return copy;
        }

        private static void CopyPolicyFields(object src, object dst)
        {
            if (src == null || dst == null) return;
            fPolLabel.SetValue(dst, fPolLabel.GetValue(src));
            fPolMinPawn.SetValue(dst, fPolMinPawn.GetValue(src));
            fPolMaxNonRole.SetValue(dst, fPolMaxNonRole.GetValue(src));
            fPolAvgMood.SetValue(dst, fPolAvgMood.GetValue(src));
            fPolTime.SetValue(dst, fPolTime.GetValue(src));
            fPolInvertTime.SetValue(dst, fPolInvertTime.GetValue(src));
            fPolMinQual.SetValue(dst, fPolMinQual.GetValue(src));
            fPolPawnHealth.SetValue(dst, fPolPawnHealth.GetValue(src));
            fPolPawnMood.SetValue(dst, fPolPawnMood.GetValue(src));
            fPolExceptRest.SetValue(dst, fPolExceptRest.GetValue(src));
            fPolRespectArea.SetValue(dst, fPolRespectArea.GetValue(src));
            fPolAllowCol.SetValue(dst, fPolAllowCol.GetValue(src));
            fPolAllowSlave.SetValue(dst, fPolAllowSlave.GetValue(src));
            fPolAllowOtherIdeo.SetValue(dst, fPolAllowOtherIdeo.GetValue(src));
        }

        private static bool PolicyFieldsEqual(object a, object b)
        {
            if (a == null || b == null) return false;
            return (int)fPolMinPawn.GetValue(a) == (int)fPolMinPawn.GetValue(b)
                && (int)fPolMaxNonRole.GetValue(a) == (int)fPolMaxNonRole.GetValue(b)
                && (FloatRange)fPolAvgMood.GetValue(a) == (FloatRange)fPolAvgMood.GetValue(b)
                && (IntRange)fPolTime.GetValue(a) == (IntRange)fPolTime.GetValue(b)
                && (bool)fPolInvertTime.GetValue(a) == (bool)fPolInvertTime.GetValue(b)
                && (int)fPolMinQual.GetValue(a) == (int)fPolMinQual.GetValue(b)
                && (FloatRange)fPolPawnHealth.GetValue(a) == (FloatRange)fPolPawnHealth.GetValue(b)
                && (FloatRange)fPolPawnMood.GetValue(a) == (FloatRange)fPolPawnMood.GetValue(b)
                && (bool)fPolExceptRest.GetValue(a) == (bool)fPolExceptRest.GetValue(b)
                && (bool)fPolRespectArea.GetValue(a) == (bool)fPolRespectArea.GetValue(b)
                && (bool)fPolAllowCol.GetValue(a) == (bool)fPolAllowCol.GetValue(b)
                && (bool)fPolAllowSlave.GetValue(a) == (bool)fPolAllowSlave.GetValue(b)
                && (bool)fPolAllowOtherIdeo.GetValue(a) == (bool)fPolAllowOtherIdeo.GetValue(b);
        }

        private static void PushPolicyBufferIfDirty(PolicyEditBuffer buf)
        {
            if (buf == null || buf.realPolicy == null || buf.workingCopy == null) return;
            if (PolicyFieldsEqual(buf.realPolicy, buf.workingCopy)) return;
            var avgM = (FloatRange)fPolAvgMood.GetValue(buf.workingCopy);
            var timeR = (IntRange)fPolTime.GetValue(buf.workingCopy);
            var hpR = (FloatRange)fPolPawnHealth.GetValue(buf.workingCopy);
            var moodR = (FloatRange)fPolPawnMood.GetValue(buf.workingCopy);
            var ints = new[]
            {
                (int)fPolMinPawn.GetValue(buf.workingCopy),
                (int)fPolMaxNonRole.GetValue(buf.workingCopy),
                timeR.min, timeR.max,
                (int)fPolMinQual.GetValue(buf.workingCopy)
            };
            var floats = new[] { avgM.min, avgM.max, hpR.min, hpR.max, moodR.min, moodR.max };
            var bools = new[]
            {
                (bool)fPolInvertTime.GetValue(buf.workingCopy),
                (bool)fPolExceptRest.GetValue(buf.workingCopy),
                (bool)fPolRespectArea.GetValue(buf.workingCopy),
                (bool)fPolAllowCol.GetValue(buf.workingCopy),
                (bool)fPolAllowSlave.GetValue(buf.workingCopy),
                (bool)fPolAllowOtherIdeo.GetValue(buf.workingCopy)
            };
            SyncUpdatePolicy(buf.policyId, ints, floats, bools);
        }

        private static void PreEditPolicyDraw(object __instance)
        {
            if (!IsUiContext() || __instance == null || fEditSelectedPolicy == null) return;
            var sel = fEditSelectedPolicy.GetValue(__instance);
            if (sel == null || (pPolIsConst != null && (bool)pPolIsConst.GetValue(sel))) return;

            if (policyEditBuffers.TryGetValue(__instance, out var buf))
            {
                if (!ReferenceEquals(sel, buf.workingCopy) && !ReferenceEquals(sel, buf.realPolicy))
                {
                    PushPolicyBufferIfDirty(buf);
                    policyEditBuffers.Remove(__instance);
                    buf = null;
                }
            }
            if (buf == null)
            {
                int id = FindPolicyId(sel);
                if (id < 0) return;
                var clone = CloneEditablePolicy(sel);
                if (clone == null) return;
                buf = new PolicyEditBuffer { policyId = id, realPolicy = sel, workingCopy = clone };
                policyEditBuffers[__instance] = buf;
            }
            // Swap in working copy for UI sliders/checkboxes so live policy isn't mutated unsynced.
            fEditSelectedPolicy.SetValue(__instance, buf.workingCopy);
        }

        private static Exception FinalizerEditPolicyDraw(object __instance, Exception __exception)
        {
            if (!IsUiContext() || __instance == null || !policyEditBuffers.TryGetValue(__instance, out var buf))
                return __exception;

            var selNow = fEditSelectedPolicy.GetValue(__instance);
            if (!ReferenceEquals(selNow, buf.workingCopy))
            {
                // User selected a different policy or deleted this one -> flush previous buffer.
                PushPolicyBufferIfDirty(buf);
                policyEditBuffers.Remove(__instance);
            }
            else if (Event.current != null && Event.current.type == EventType.MouseUp)
            {
                PushPolicyBufferIfDirty(buf);
            }
            return __exception;
        }

        private static void PreWindowClose(Window __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            if (dialogAssignType != null && dialogAssignType.IsInstanceOfType(__instance))
            {
                CommitAssignRoleDialog(__instance);
            }
            else if (dialogEditPolicyType != null && dialogEditPolicyType.IsInstanceOfType(__instance))
            {
                if (policyEditBuffers.TryGetValue(__instance, out var buf))
                {
                    PushPolicyBufferIfDirty(buf);
                    policyEditBuffers.Remove(__instance);
                }
            }
        }

        // ---- Synced Commands ----

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncCancelRitual(Map map, Precept_Ritual ritual)
        {
            if (map == null || ritual == null || Find.IdeoManager == null) return;
            var active = Find.IdeoManager.GetActiveRituals(map).Find(r => r.Ritual == ritual);
            active?.Cancel();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncManualStartRitual(int ritualId, Map map)
        {
            var mpComp = GameComponent_DtryMp.Instance;
            mpComp?.EnsureActiveFaction(Faction.OfPlayerSilentFail);
            if (mGetRitualGroups == null || mGetAllRituals == null || mTryStart5 == null) return;
            if (map == null || map.ParentFaction != Faction.OfPlayerSilentFail) return;

            object targetRitual = null;
            if (mGetRitualGroups.Invoke(null, null) is IEnumerable groups)
            {
                foreach (var g in groups)
                {
                    if (g == null) continue;
                    if (mGetAllRituals.Invoke(g, null) is IEnumerable rits)
                    {
                        foreach (var r in rits)
                        {
                            if (r != null && (int)pRitualId.GetValue(r) == ritualId)
                            {
                                targetRitual = r;
                                break;
                            }
                        }
                    }
                    if (targetRitual != null) break;
                }
            }
            if (targetRitual == null) return;
            var args = new object[] { targetRitual, "", true, false, map };
            mTryStart5.Invoke(null, args);
            string reason = args[1] as string;
            if (!reason.NullOrEmpty())
                Messages.Message(reason, MessageTypeDefOf.RejectInput, true);
        }

        private static object GetOrCreateExtraForActiveFaction(int ritualId)
        {
            var mpComp = GameComponent_DtryMp.Instance;
            mpComp?.EnsureActiveFaction(Faction.OfPlayerSilentFail);
            var autoComp = GetAutoComp();
            if (autoComp == null) return null;
            var extra = mGetExtraData.Invoke(autoComp, new object[] { ritualId });
            return extra;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSetAutoStart(int ritualId, bool autoStart)
        {
            var extra = GetOrCreateExtraForActiveFaction(ritualId);
            if (extra == null) return;
            fAutoStart.SetValue(extra, autoStart);
            GameComponent_DtryMp.Instance?.FlushActiveFaction();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSetRitualPolicy(int ritualId, int policyId)
        {
            var extra = GetOrCreateExtraForActiveFaction(ritualId);
            if (extra == null) return;
            fPolicyId.SetValue(extra, policyId);
            GameComponent_DtryMp.Instance?.FlushActiveFaction();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSetRitualSpot(int ritualId, Thing spot)
        {
            var extra = GetOrCreateExtraForActiveFaction(ritualId);
            if (extra == null) return;
            fRitualSpot.SetValue(extra, spot);
            GameComponent_DtryMp.Instance?.FlushActiveFaction();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSetRitualRoles(int ritualId, string[] roleKeys, int[] roleCounts, Pawn[] flatPawns)
        {
            var extra = GetOrCreateExtraForActiveFaction(ritualId);
            if (extra == null) return;
            var roles = new Dictionary<string, List<Pawn>>();
            if (roleKeys != null && roleCounts != null)
            {
                int cursor = 0;
                int n = Math.Min(roleKeys.Length, roleCounts.Length);
                for (int i = 0; i < n; i++)
                {
                    int cnt = Math.Max(0, roleCounts[i]);
                    var list = new List<Pawn>(cnt);
                    for (int j = 0; j < cnt && flatPawns != null && cursor < flatPawns.Length; j++, cursor++)
                    {
                        if (flatPawns[cursor] != null && !flatPawns[cursor].Destroyed)
                            list.Add(flatPawns[cursor]);
                    }
                    if (!roleKeys[i].NullOrEmpty())
                        roles[roleKeys[i]] = list;
                }
            }
            fRoles.SetValue(extra, roles);
            GameComponent_DtryMp.Instance?.FlushActiveFaction();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncInsertPolicy(string label)
        {
            var polComp = GetPolicyComp();
            if (polComp == null || editablePolicyCtor == null) return;
            var pol = editablePolicyCtor.Invoke(new object[] { label ?? "Policy" });
            mInsertPolicy.Invoke(polComp, new[] { pol });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncRemovePolicy(int policyId)
        {
            var polComp = GetPolicyComp();
            if (polComp == null) return;
            var pol = mGetPolicy.Invoke(polComp, new object[] { policyId });
            if (pol != null) mRemovePolicy.Invoke(polComp, new[] { pol });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncRenamePolicy(int policyId, string newName)
        {
            var polComp = GetPolicyComp();
            if (polComp == null) return;
            var pol = mGetPolicy.Invoke(polComp, new object[] { policyId });
            if (pol != null && !(bool)pPolIsConst.GetValue(pol))
                fPolLabel.SetValue(pol, newName ?? "");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncUpdatePolicy(int policyId, int[] ints, float[] floats, bool[] bools)
        {
            var polComp = GetPolicyComp();
            if (polComp == null || ints == null || ints.Length < 5 || floats == null || floats.Length < 6 || bools == null || bools.Length < 6)
                return;
            var pol = mGetPolicy.Invoke(polComp, new object[] { policyId });
            if (pol == null || (bool)pPolIsConst.GetValue(pol)) return;

            fPolMinPawn.SetValue(pol, ints[0]);
            fPolMaxNonRole.SetValue(pol, ints[1]);
            fPolTime.SetValue(pol, new IntRange(ints[2], ints[3]));
            fPolMinQual.SetValue(pol, ints[4]);
            fPolAvgMood.SetValue(pol, new FloatRange(floats[0], floats[1]));
            fPolPawnHealth.SetValue(pol, new FloatRange(floats[2], floats[3]));
            fPolPawnMood.SetValue(pol, new FloatRange(floats[4], floats[5]));
            fPolInvertTime.SetValue(pol, bools[0]);
            fPolExceptRest.SetValue(pol, bools[1]);
            fPolRespectArea.SetValue(pol, bools[2]);
            fPolAllowCol.SetValue(pol, bools[3]);
            fPolAllowSlave.SetValue(pol, bools[4]);
            fPolAllowOtherIdeo.SetValue(pol, bools[5]);
        }

        // ---- Live WorldComponent <-> Per-Faction Store Helpers ----

        internal static int GetAutoNextTick(object autoComp)
            => gNextRitualTick != null ? gNextRitualTick(autoComp) : (int)fNextRitualTick.GetValue(autoComp);

        internal static IDictionary GetAutoExtraDatas(object autoComp)
            => gExtraDatas != null ? gExtraDatas(autoComp) : fExtraDatas.GetValue(autoComp) as IDictionary;

        internal static void SetAutoState(object autoComp, int nextTick, IDictionary dict)
        {
            if (sNextRitualTick != null) sNextRitualTick(autoComp, nextTick);
            else fNextRitualTick.SetValue(autoComp, nextTick);
            if (dict != null)
            {
                if (sExtraDatas != null) sExtraDatas(autoComp, dict);
                else fExtraDatas.SetValue(autoComp, dict);
            }
        }

        internal static IDictionary CreateEmptyExtraDict()
            => extraDatasDictCtor?.Invoke(null) as IDictionary;

        internal static DtryLiveSlot MaterializeSlot(DtryFactionRecord rec)
        {
            var dict = CreateEmptyExtraDict();
            var slot = new DtryLiveSlot
            {
                nextRitualTick = rec != null ? rec.nextRitualTick : 0,
                extraDatas = dict
            };
            if (dict != null && rec?.entries != null)
            {
                for (int i = 0; i < rec.entries.Count; i++)
                {
                    var e = rec.entries[i];
                    if (e == null) continue;
                    var ex = Activator.CreateInstance(extraDataType);
                    fAutoStart.SetValue(ex, e.autoStart);
                    fPolicyId.SetValue(ex, e.policyID);
                    fNextCheckTick.SetValue(ex, e.nextCheckTick);
                    fRitualSpot.SetValue(ex, e.ritualSpot);
                    var roles = new Dictionary<string, List<Pawn>>();
                    int n = Math.Min(e.roleKeys.Count, e.rolePawns.Count);
                    for (int j = 0; j < n; j++)
                    {
                        var pl = e.rolePawns[j]?.pawns ?? new List<Pawn>();
                        pl.RemoveAll(p => p == null || p.Destroyed);
                        if (!e.roleKeys[j].NullOrEmpty())
                            roles[e.roleKeys[j]] = new List<Pawn>(pl);
                    }
                    fRoles.SetValue(ex, roles);
                    dict[e.ritualId] = ex;
                }
            }
            return slot;
        }

        internal static void SnapshotDictToRecord(int nextTick, IDictionary dict, DtryFactionRecord rec)
        {
            if (rec == null || !Active) return;
            rec.nextRitualTick = nextTick;
            rec.entries.Clear();
            if (dict == null || dict.Count == 0) return;
            var keys = new List<int>(dict.Count);
            foreach (var k in dict.Keys) keys.Add((int)k);
            keys.Sort();
            for (int i = 0; i < keys.Count; i++)
            {
                int rid = keys[i];
                var ex = dict[rid];
                if (ex == null) continue;
                var entry = new DtryExtraRecord
                {
                    ritualId = rid,
                    autoStart = (bool)fAutoStart.GetValue(ex),
                    policyID = (int)fPolicyId.GetValue(ex),
                    nextCheckTick = (int)fNextCheckTick.GetValue(ex),
                    ritualSpot = fRitualSpot.GetValue(ex) as Thing
                };
                if (fRoles.GetValue(ex) is Dictionary<string, List<Pawn>> roles)
                {
                    foreach (var kv in roles.OrderBy(x => x.Key, StringComparer.Ordinal))
                    {
                        var clean = new List<Pawn>();
                        if (kv.Value != null)
                        {
                            for (int j = 0; j < kv.Value.Count; j++)
                            {
                                var p = kv.Value[j];
                                if (p != null && !p.Destroyed)
                                    clean.Add(p);
                            }
                        }
                        entry.roleKeys.Add(kv.Key);
                        entry.rolePawns.Add(new DtryPawnList { pawns = clean });
                    }
                }
                rec.entries.Add(entry);
            }
        }

        internal static void SnapshotLiveAutoComp(DtryFactionRecord rec)
        {
            if (rec == null || !Active) return;
            var autoComp = GetAutoComp();
            if (autoComp == null) return;
            SnapshotDictToRecord(GetAutoNextTick(autoComp), GetAutoExtraDatas(autoComp), rec);
        }

        internal static void LoadLiveAutoComp(DtryFactionRecord rec)
        {
            if (!Active) return;
            var autoComp = GetAutoComp();
            if (autoComp == null) return;
            SetAutoState(autoComp, rec != null ? rec.nextRitualTick : 0, null);
            var dict = GetAutoExtraDatas(autoComp);
            if (dict == null) return;
            dict.Clear();
            if (rec?.entries == null) return;
            for (int i = 0; i < rec.entries.Count; i++)
            {
                var e = rec.entries[i];
                if (e == null) continue;
                var ex = Activator.CreateInstance(extraDataType);
                fAutoStart.SetValue(ex, e.autoStart);
                fPolicyId.SetValue(ex, e.policyID);
                fNextCheckTick.SetValue(ex, e.nextCheckTick);
                fRitualSpot.SetValue(ex, e.ritualSpot);
                var roles = new Dictionary<string, List<Pawn>>();
                int n = Math.Min(e.roleKeys.Count, e.rolePawns.Count);
                for (int j = 0; j < n; j++)
                {
                    var pl = e.rolePawns[j]?.pawns ?? new List<Pawn>();
                    pl.RemoveAll(p => p == null || p.Destroyed);
                    if (!e.roleKeys[j].NullOrEmpty())
                        roles[e.roleKeys[j]] = new List<Pawn>(pl);
                }
                fRoles.SetValue(ex, roles);
                dict[e.ritualId] = ex;
            }
        }

        internal static bool InSwap
        {
            get => inDtrySwap;
            set => inDtrySwap = value;
        }

        private static void PostClearAllMapsAndWorld()
        {
            inTick = false;
            inAutoRitualsDraw = false;
            inAssignRoleCtor = false;
            inDtrySwap = false;
            cachedAutoWorld = null;
            cachedAutoComp = null;
            tickFactionsBuf.Clear();
            extraToRitualId.Clear();
            policyEditBuffers.Clear();
            GameComponent_DtryMp.Instance = null;
        }
    }

    public sealed class DtryPawnList : IExposable
    {
        public List<Pawn> pawns = new List<Pawn>();
        public void ExposeData()
        {
            Scribe_Collections.Look(ref pawns, "pawns", LookMode.Reference);
            pawns ??= new List<Pawn>();
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
                pawns.RemoveAll(p => p == null || p.Destroyed);
        }
    }

    public sealed class DtryExtraRecord : IExposable
    {
        public int ritualId;
        public bool autoStart;
        public int policyID = 1;
        public int nextCheckTick = 5000;
        public Thing ritualSpot;
        public List<string> roleKeys = new List<string>();
        public List<DtryPawnList> rolePawns = new List<DtryPawnList>();

        public void ExposeData()
        {
            Scribe_Values.Look(ref ritualId, "ritualId", 0);
            Scribe_Values.Look(ref autoStart, "autoStart", false);
            Scribe_Values.Look(ref policyID, "policyID", 1);
            Scribe_Values.Look(ref nextCheckTick, "nextCheckTick", 5000);
            Scribe_References.Look(ref ritualSpot, "ritualSpot");
            Scribe_Collections.Look(ref roleKeys, "roleKeys", LookMode.Value);
            Scribe_Collections.Look(ref rolePawns, "rolePawns", LookMode.Deep);
            roleKeys ??= new List<string>();
            rolePawns ??= new List<DtryPawnList>();
        }
    }

    public sealed class DtryFactionRecord : IExposable
    {
        public int nextRitualTick;
        public List<DtryExtraRecord> entries = new List<DtryExtraRecord>();

        public void ExposeData()
        {
            Scribe_Values.Look(ref nextRitualTick, "nextRitualTick", 0);
            Scribe_Collections.Look(ref entries, "entries", LookMode.Deep);
            entries ??= new List<DtryExtraRecord>();
        }
    }

    public class GameComponent_DtryMp : GameComponent
    {
        public static GameComponent_DtryMp Instance;

        private SortedDictionary<int, DtryFactionRecord> records = new SortedDictionary<int, DtryFactionRecord>();
        private readonly Dictionary<int, FullDoTheRitualsYourselves.DtryLiveSlot> liveSlots =
            new Dictionary<int, FullDoTheRitualsYourselves.DtryLiveSlot>();
        private IDictionary spectatorEmptyDict;
        private object boundAutoComp;
        private int activeFactionId = -1;

        public GameComponent_DtryMp(Game game)
        {
            Instance = this;
        }

        private void ResetLiveBinding()
        {
            liveSlots.Clear();
            spectatorEmptyDict = null;
            boundAutoComp = null;
            activeFactionId = -1;
        }

        private DtryFactionRecord GetOrCreate(int factionId)
        {
            if (!records.TryGetValue(factionId, out var r) || r == null)
            {
                r = new DtryFactionRecord();
                records[factionId] = r;
            }
            return r;
        }

        internal void FlushActiveFaction()
        {
            if (!FullDoTheRitualsYourselves.Active || !MP.IsInMultiplayer || activeFactionId < 0) return;
            if (TribalsEraStore.IsSpectatorId(activeFactionId, TribalsEraStore.Spectator())) return;

            if (!FullDoTheRitualsYourselves.CanFastSwap)
            {
                FullDoTheRitualsYourselves.SnapshotLiveAutoComp(GetOrCreate(activeFactionId));
                return;
            }

            var autoComp = FullDoTheRitualsYourselves.GetAutoComp();
            if (autoComp == null || !ReferenceEquals(autoComp, boundAutoComp)) return;
            if (!liveSlots.TryGetValue(activeFactionId, out var slot) || slot == null)
            {
                slot = new FullDoTheRitualsYourselves.DtryLiveSlot();
                liveSlots[activeFactionId] = slot;
            }
            slot.nextRitualTick = FullDoTheRitualsYourselves.GetAutoNextTick(autoComp);
            var liveDict = FullDoTheRitualsYourselves.GetAutoExtraDatas(autoComp);
            if (liveDict != null && !ReferenceEquals(liveDict, spectatorEmptyDict))
                slot.extraDatas = liveDict;
        }

        private void FlushAllLiveSlotsToRecords()
        {
            if (liveSlots.Count == 0) return;
            var spec = TribalsEraStore.Spectator();
            var ids = new List<int>(liveSlots.Count);
            foreach (var fid in liveSlots.Keys)
                ids.Add(fid);
            ids.Sort();
            for (int i = 0; i < ids.Count; i++)
            {
                int fid = ids[i];
                if (fid < 0 || TribalsEraStore.IsSpectatorId(fid, spec)) continue;
                var slot = liveSlots[fid];
                if (slot != null)
                    FullDoTheRitualsYourselves.SnapshotDictToRecord(slot.nextRitualTick, slot.extraDatas, GetOrCreate(fid));
            }
        }

        internal void EnsureActiveFaction(Faction f)
        {
            if (!FullDoTheRitualsYourselves.Active || !MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Inactive) return;
            if (!FullDoTheRitualsYourselves.IsRealPlayer(f)) return;
            var autoComp = FullDoTheRitualsYourselves.GetAutoComp();
            if (activeFactionId != f.loadID || !ReferenceEquals(autoComp, boundAutoComp))
                SwapToFaction(f);
        }

        internal void SwapToFaction(Faction newFaction)
        {
            if (!FullDoTheRitualsYourselves.Active || !MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Inactive) return;
            if (FullDoTheRitualsYourselves.InSwap) return;

            var autoComp = FullDoTheRitualsYourselves.GetAutoComp();
            if (autoComp == null) return;

            int targetId = FullDoTheRitualsYourselves.IsRealPlayer(newFaction) ? newFaction.loadID : -1;
            if (targetId == activeFactionId && ReferenceEquals(autoComp, boundAutoComp))
                return;

            FullDoTheRitualsYourselves.InSwap = true;
            try
            {
                if (!FullDoTheRitualsYourselves.CanFastSwap)
                {
                    if (activeFactionId >= 0 && ReferenceEquals(autoComp, boundAutoComp)
                        && !TribalsEraStore.IsSpectatorId(activeFactionId, TribalsEraStore.Spectator()))
                        FullDoTheRitualsYourselves.SnapshotLiveAutoComp(GetOrCreate(activeFactionId));

                    boundAutoComp = autoComp;
                    if (targetId < 0)
                    {
                        activeFactionId = -1;
                        FullDoTheRitualsYourselves.LoadLiveAutoComp(null);
                        return;
                    }
                    activeFactionId = targetId;
                    FullDoTheRitualsYourselves.LoadLiveAutoComp(GetOrCreate(activeFactionId));
                    return;
                }

                // O(1) reference swap: save outgoing faction's live nextRitualTick + dictionary reference without copying.
                if (activeFactionId >= 0 && ReferenceEquals(autoComp, boundAutoComp)
                    && !TribalsEraStore.IsSpectatorId(activeFactionId, TribalsEraStore.Spectator()))
                {
                    if (!liveSlots.TryGetValue(activeFactionId, out var prevSlot) || prevSlot == null)
                    {
                        prevSlot = new FullDoTheRitualsYourselves.DtryLiveSlot();
                        liveSlots[activeFactionId] = prevSlot;
                    }
                    prevSlot.nextRitualTick = FullDoTheRitualsYourselves.GetAutoNextTick(autoComp);
                    var liveDict = FullDoTheRitualsYourselves.GetAutoExtraDatas(autoComp);
                    if (liveDict != null && !ReferenceEquals(liveDict, spectatorEmptyDict))
                        prevSlot.extraDatas = liveDict;
                }

                boundAutoComp = autoComp;

                if (targetId < 0)
                {
                    activeFactionId = -1;
                    spectatorEmptyDict ??= FullDoTheRitualsYourselves.CreateEmptyExtraDict();
                    if (spectatorEmptyDict != null && spectatorEmptyDict.Count > 0)
                        spectatorEmptyDict.Clear();
                    FullDoTheRitualsYourselves.SetAutoState(autoComp, 0, spectatorEmptyDict);
                    return;
                }

                activeFactionId = targetId;
                if (!liveSlots.TryGetValue(targetId, out var nextSlot) || nextSlot?.extraDatas == null)
                {
                    nextSlot = FullDoTheRitualsYourselves.MaterializeSlot(GetOrCreate(targetId));
                    liveSlots[targetId] = nextSlot;
                }
                FullDoTheRitualsYourselves.SetAutoState(autoComp, nextSlot.nextRitualTick, nextSlot.extraDatas);
            }
            finally
            {
                FullDoTheRitualsYourselves.InSwap = false;
            }
        }

        private void StripSpectator()
        {
            var spec = TribalsEraStore.Spectator();
            var bad = records.Keys.Where(id => TribalsEraStore.IsSpectatorId(id, spec)).ToList();
            for (int i = 0; i < bad.Count; i++) records.Remove(bad[i]);
            var badLive = liveSlots.Keys.Where(id => TribalsEraStore.IsSpectatorId(id, spec)).ToList();
            for (int i = 0; i < badLive.Count; i++) liveSlots.Remove(badLive[i]);
            if (activeFactionId >= 0 && TribalsEraStore.IsSpectatorId(activeFactionId, spec))
            {
                activeFactionId = -1;
                boundAutoComp = null;
            }
        }

        public override void StartedNewGame() { base.StartedNewGame(); Instance = this; ResetLiveBinding(); SwapToFaction(Faction.OfPlayerSilentFail); }
        public override void LoadedGame() { base.LoadedGame(); Instance = this; StripSpectator(); ResetLiveBinding(); SwapToFaction(Faction.OfPlayerSilentFail); }
        public override void FinalizeInit() { base.FinalizeInit(); Instance = this; StripSpectator(); SwapToFaction(Faction.OfPlayerSilentFail); }

        public override void ExposeData()
        {
            base.ExposeData();
            Instance = this;
            if (!FullDoTheRitualsYourselves.Active) return;

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                FlushActiveFaction();
                FlushAllLiveSlotsToRecords();
                StripSpectator();
            }

            List<int> ids = null;
            List<DtryFactionRecord> vals = null;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                var spec = TribalsEraStore.Spectator();
                ids = new List<int>(records.Count);
                vals = new List<DtryFactionRecord>(records.Count);
                foreach (var kv in records)
                {
                    if (TribalsEraStore.IsSpectatorId(kv.Key, spec)) continue;
                    ids.Add(kv.Key);
                    vals.Add(kv.Value);
                }
            }
            Scribe_Collections.Look(ref ids, "dtryFactionIds", LookMode.Value);
            Scribe_Collections.Look(ref vals, "dtryFactionRecords", LookMode.Deep);

            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                var rebuilt = new SortedDictionary<int, DtryFactionRecord>();
                if (ids != null && vals != null)
                {
                    int n = Math.Min(ids.Count, vals.Count);
                    for (int i = 0; i < n; i++)
                    {
                        if (vals[i] != null)
                            rebuilt[ids[i]] = vals[i];
                    }
                }
                records = rebuilt;
                ResetLiveBinding();
            }
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                records ??= new SortedDictionary<int, DtryFactionRecord>();
                ResetLiveBinding();
                StripSpectator();
            }
        }
    }
}
