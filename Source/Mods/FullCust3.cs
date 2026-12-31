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
using Verse;
using Verse.AI.Group;

namespace Multiplayer.Compat
{
    /// <summary>FULL1127 CU3 shared helpers: push a player faction (MP internal PushFaction / PopFaction by reflection) around a body.</summary>
    internal static class FullCust3
    {
        public const string Log3 = "[MPCompat - FULL1127 CU] ";
        static MethodInfo pushM, popM;
        static Action<Map, Faction, bool> pushFn;
        static Func<Map, Faction> popFn;

        /// <summary>Lowest loadID player faction that is not the MP spectator; null outside multiplayer or when none.</summary>
        public static Faction LowestRealPlayerIfSpectator(Faction f) => IsSpectator(f) ? LowestRealPlayer() : f;

        /// <summary>True in MP when multiple player factions exist OR Faction.OfPlayer is currently the MP spectator.</summary>
        public static bool NeedsRealPlayerOverride()
            => MP.IsInMultiplayer && (RightPlayerFaction.PlayerFactionCount() >= 2 || IsSpectator(Faction.OfPlayer));

        static bool spectatorLooked, spectatorErrLogged, inInterfaceErrLogged, snapshotErrLogged, inSimErrLogged;
        static FieldInfo mpGameField, spectatorFactionField;
        static MethodInfo worldCompGetter;

        static Faction Spectator()
        {
            if (!spectatorLooked)
            {
                spectatorLooked = true;
                var mpType = AccessTools.TypeByName("Multiplayer.Client.Multiplayer");
                var wcType = AccessTools.TypeByName("Multiplayer.Client.MultiplayerWorldComp");
                mpGameField = mpType == null ? null : AccessTools.DeclaredField(mpType, "game");
                worldCompGetter = mpType == null ? null : AccessTools.DeclaredPropertyGetter(mpType, "WorldComp");
                spectatorFactionField = wcType == null ? null : AccessTools.DeclaredField(wcType, "spectatorFaction");
            }
            if (mpGameField == null || worldCompGetter == null || spectatorFactionField == null)
                return null;
            try
            {
                if (mpGameField.GetValue(null) == null) return null;
                var wc = worldCompGetter.Invoke(null, null);
                return wc == null ? null : spectatorFactionField.GetValue(wc) as Faction;
            }
            catch (Exception e)
            {
                if (!spectatorErrLogged) { spectatorErrLogged = true; Log.Warning(Log3 + "Spectator lookup failed: " + e.GetType().Name + ": " + e.Message); }
                return null;
            }
        }

        public static bool IsSpectator(Faction f) => f != null && f == Spectator();

        public static Faction LowestRealPlayer()
        {
            if (!MP.IsInMultiplayer) return null;
            Faction spectator = Spectator();
            Faction best = null;
            foreach (var f in Find.FactionManager.AllFactionsListForReading)
                if (f.IsPlayer && f != spectator && (best == null || f.loadID < best.loadID)) best = f;
            return best;
        }

        public static void Push(Map map, Faction f)
        {
            if (!MP.IsInMultiplayer || f == null) return;
            if (pushFn == null && pushM == null)
            {
                var t = AccessTools.TypeByName("Multiplayer.Client.Factions.FactionExtensions");
                pushM = AccessTools.Method(t, "PushFaction", new[] { typeof(Map), typeof(Faction), typeof(bool) });
                popM = AccessTools.Method(t, "PopFaction", new[] { typeof(Map) });
                if (pushM != null)
                {
                    try { pushFn = AccessTools.MethodDelegate<Action<Map, Faction, bool>>(pushM); } catch { }
                }
                if (popM != null)
                {
                    try { popFn = AccessTools.MethodDelegate<Func<Map, Faction>>(popM); } catch { }
                }
            }
            if (pushFn != null) pushFn(map, f, true);
            else pushM.Invoke(null, new object[] { map, f, true });
        }

        public static void Pop(Map map)
        {
            if (!MP.IsInMultiplayer) return;
            if (popFn != null) popFn(map);
            else popM?.Invoke(null, new object[] { map });
        }

        static Type mapCompType;
        static MethodInfo setFactionM, inInterfaceGetter, mpCompM;
        static bool mapsMissLogged, mapsLogged;
        static bool inInterfaceLooked;

        /// <summary>Multiplayer.InInterface (false during a long event, a reload, a tick, executing commands), read by reflection. Outside MP: true.</summary>
        public static bool InInterface()
        {
            if (!MP.IsInMultiplayer) return true;
            if (!inInterfaceLooked)
            {
                inInterfaceLooked = true;
                var t = AccessTools.TypeByName("Multiplayer.Client.Multiplayer");
                inInterfaceGetter = t == null ? null : AccessTools.PropertyGetter(t, "InInterface");
            }
            if (inInterfaceGetter == null) return false;   // cannot tell: act as not in the interface (no ids handed out)
            try { return (bool)inInterfaceGetter.Invoke(null, null); }
            catch (Exception e)
            {
                if (!inInterfaceErrLogged) { inInterfaceErrLogged = true; Log.Warning(Log3 + "InInterface reflection failed: " + e.GetType().Name + ": " + e.Message); }
                return false;
            }
        }

        static void SetMapsFaction(Faction f)
        {
            if (f == null || Find.Maps == null) return;
            EnsureMapRefl();
            if (setFactionM == null || mpCompM == null)
            {
                if (!mapsMissLogged) { mapsMissLogged = true; Log.Error("[MPCompat - Simple Warrants] SetMapsFaction: MP MultiplayerMapComp.SetFaction or Extensions.MpComp not found, map faction not switched"); }
                return;
            }
            int n = 0;
            foreach (var map in Find.Maps)
            {
                var comp = mpCompM.Invoke(null, new object[] { map });
                if (comp != null) { setFactionM.Invoke(comp, new object[] { f }); n++; }
            }
            if (!mapsLogged && n > 0) { mapsLogged = true; Log.Message("[MPCompat - Simple Warrants] SetMapsFaction: switched " + n + " map(s) (row 553)"); }
        }

        static void EnsureMapRefl()
        {
            if (mapCompType == null)
            {
                mapCompType = AccessTools.TypeByName("Multiplayer.Client.MultiplayerMapComp");
                setFactionM = mapCompType == null ? null : AccessTools.Method(mapCompType, "SetFaction", new[] { typeof(Faction) });
                // MultiplayerMapComp is not a MapComponent: MP keeps it in Multiplayer.game.mapComps and finds it with the
                // Extensions.MpComp(Map) extension (MP Util/Extensions.cs:49-50). map.GetComponent returns null for it (orchestrator 28 Nov).
                var ext = AccessTools.TypeByName("Multiplayer.Client.Extensions");
                mpCompM = ext == null ? null : AccessTools.Method(ext, "MpComp", new[] { typeof(Map) });
            }
        }

        /// <summary>Push f and switch every map's MP faction data (areaManager, zones) to it, like MP's LongEvents does.</summary>
        public static void PushMaps(Faction f)
        {
            if (!MP.IsInMultiplayer || f == null) return;
            var saved = new List<KeyValuePair<Map, Faction>>();
            savedStack.Push(saved);   // pushed before anything can throw, so PopMaps always pairs
            try
            {
                SnapshotMaps(saved);
                Push(null, f);
            }
            catch { PopMaps(); throw; }
            try { SetMapsFaction(f); }
            catch { PopMaps(); throw; }
        }

        static readonly Stack<List<KeyValuePair<Map, Faction>>> savedStack = new Stack<List<KeyValuePair<Map, Faction>>>();
        static MethodInfo getFactionIdM;

        // each map's current MP faction via MultiplayerMapComp.GetFactionId(map.zoneManager) (MP MultiplayerMapComp.cs:229-232)
        // If any map fails to snapshot, record (map, null) so PopMaps restores it to Faction.OfPlayer instead of leaving it stuck on the pushed faction.
        static void SnapshotMaps(List<KeyValuePair<Map, Faction>> saved)
        {
            if (Find.Maps == null) return;
            EnsureMapRefl();
            if (getFactionIdM == null && mapCompType != null) getFactionIdM = AccessTools.Method(mapCompType, "GetFactionId", new[] { typeof(ZoneManager) });
            if (getFactionIdM == null || mpCompM == null) return;
            foreach (var map in Find.Maps)
            {
                try
                {
                    var comp = mpCompM.Invoke(null, new object[] { map });
                    if (comp == null) continue;
                    int id = (int)getFactionIdM.Invoke(comp, new object[] { map.zoneManager });
                    var fac = Find.FactionManager?.AllFactionsListForReading.Find(x => x.loadID == id);
                    if (fac != null)
                        saved.Add(new KeyValuePair<Map, Faction>(map, fac));
                    else
                    {
                        if (!snapshotErrLogged) { snapshotErrLogged = true; Log.Warning(Log3 + "SnapshotMaps: faction id " + id + " not found for map " + map + ", will fall back to Faction.OfPlayer on PopMaps"); }
                        saved.Add(new KeyValuePair<Map, Faction>(map, null));
                    }
                }
                catch (Exception e)
                {
                    if (!snapshotErrLogged) { snapshotErrLogged = true; Log.Warning(Log3 + "SnapshotMaps failed for map " + map + " (will fall back to Faction.OfPlayer on PopMaps): " + e.GetType().Name + ": " + e.Message); }
                    saved.Add(new KeyValuePair<Map, Faction>(map, null));
                }
            }
        }

        /// <summary>Pop the push and restore every still-existing map to the faction it had at PushMaps.</summary>
        public static void PopMaps()
        {
            if (!MP.IsInMultiplayer) return;
            var saved = savedStack.Count > 0 ? savedStack.Pop() : null;
            try { Pop(null); }
            finally
            {
                if (saved == null || saved.Count == 0) SetMapsFaction(Faction.OfPlayer);
                else
                {
                    var fallback = Faction.OfPlayer;
                    foreach (var kv in saved)
                    {
                        if (kv.Key == null || Find.Maps == null || !Find.Maps.Contains(kv.Key)) continue;
                        var restore = kv.Value ?? fallback;
                        if (restore == null) continue;
                        try
                        {
                            var comp = mpCompM.Invoke(null, new object[] { kv.Key });
                            if (comp != null) setFactionM.Invoke(comp, new object[] { restore });
                        }
                        catch (Exception e) { Log.Warning("[MPCompat - Simple Warrants] PopMaps: " + e.GetType().Name); }
                    }
                }
            }
        }

        /// <summary>Positive sim check: Multiplayer.Ticking or Multiplayer.ExecutingCmds, read by reflection. Outside MP: false.</summary>
        public static bool InSimulation()
        {
            if (!MP.IsInMultiplayer) return false;
            if (!simLooked)
            {
                simLooked = true;
                var t = AccessTools.TypeByName("Multiplayer.Client.Multiplayer");
                tickingGetter = t == null ? null : AccessTools.PropertyGetter(t, "Ticking");
                execGetter = t == null ? null : AccessTools.PropertyGetter(t, "ExecutingCmds");
            }
            try
            {
                if (tickingGetter != null && (bool)tickingGetter.Invoke(null, null)) return true;
                if (execGetter != null && (bool)execGetter.Invoke(null, null)) return true;
            }
            catch (Exception e)
            {
                if (!inSimErrLogged) { inSimErrLogged = true; Log.Warning(Log3 + "InSimulation reflection failed: " + e.GetType().Name + ": " + e.Message); }
            }
            return false;
        }
        static bool simLooked;
        static MethodInfo tickingGetter, execGetter;

        /// <summary>The existing RightPlayerFaction.Resolve(pawnFaction) as a reflection-free call for the transpilers.</summary>
        public static readonly MethodInfo ResolveM = AccessTools.Method(typeof(RightPlayerFaction), nameof(RightPlayerFaction.Resolve));
        public static readonly MethodInfo OfPlayerGetter = AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
        public static readonly MethodInfo ThingFactionGetter = AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Faction));
    }

    /// <summary>RimToll (forti.rimtoll), extra rows. ReleaseWorker's pair read is done by FullRimToll in FullQ12Helpers.cs.
    /// 1) ReleaseWorker second read (faction.HostileTo(OfPlayer)) becomes Resolve(worker pawn's faction).
    /// 2) ProcessPendingOpens (tick): HostileTo(OfPlayer) uses the lord's map owner; Open() runs with that faction pushed (letters, goodwill).
    /// 3) The UI answers (DemandToll, RefusePassage, AcceptRecruit [recruit.SetFaction(OfPlayer)], AccusePass, LetPass) were run on one PC only:
    ///    UI clicks (MP.InInterface) are sent as one synced static call (string name, two ints) and run with the toll case's map owner faction pushed;
    ///    sim-tick calls (e.g. GameComponentTick deadline timeout LetPass) run locally under that map owner faction without recursing.</summary>
    internal static class FullRimTollCu3
    {
        static Type stateType;
        static Type tTollDesig;
        static FieldInfo fTollDesigPost, fTollDesigLayer, fTollDesigCode, fTollDesigAdd;
        static FieldInfo pendingOpensF;
        static MethodInfo openM, boothForM, getCaseM;
        static PropertyInfo instanceP;
        static FieldInfo workerPawnF, caseMapF, levyF, levyMapF;
        static Type boothType, barrierType;
        static FieldInfo boothActiveF, boothToggledFrameF;
        static PropertyInfo boothTwinsP;
        static MethodInfo boothSpreadM, notifyBoothSuspendedM, barrierAssignM;
        static readonly string[] ui = { "DemandToll", "RefusePassage", "AcceptRecruit", "AccusePass", "LetPass", "ArrestWanted" };
        public static int SecondReadSwapped = -1;

        public static void Init()
        {
            stateType = AccessTools.TypeByName("RimToll.GameComponent_TollState");
            pendingOpensF = AccessTools.Field(stateType, "pendingOpens");
            openM = AccessTools.Method(stateType, "Open");
            boothForM = AccessTools.Method("RimToll.TollUtility:BoothFor");
            getCaseM = AccessTools.Method(stateType, "GetCase", new[] { typeof(int) });
            instanceP = AccessTools.Property(stateType, "Instance");
            workerPawnF = AccessTools.Field(AccessTools.TypeByName("RimToll.TollWorker"), "pawn");
            var caseType = AccessTools.TypeByName("RimToll.TollCase");
            caseMapF = caseType == null ? null : AccessTools.Field(caseType, "map");
            levyF = AccessTools.Field(stateType, "levy");
            var levyType = AccessTools.TypeByName("RimToll.TollLevy");
            levyMapF = levyType == null ? null : AccessTools.Field(levyType, "map");
            var h = MpCompat.harmony;

            h.Patch(AccessTools.Method(stateType, "ReleaseWorker"), transpiler: new HarmonyMethod(typeof(FullRimTollCu3), nameof(ReleaseTranspiler)));
            h.Patch(AccessTools.Method(stateType, "ProcessPendingOpens"), prefix: new HarmonyMethod(typeof(FullRimTollCu3), nameof(PendingOpensPrefix)) { priority = Priority.First });
            foreach (var n in ui)
            {
                var mUi = AccessTools.Method(stateType, n);
                if (mUi != null)
                    h.Patch(mUi,
                        prefix: new HarmonyMethod(typeof(FullRimTollCu3), nameof(UiPrefix)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(typeof(FullRimTollCu3), nameof(UiFinalizer)));
            }
            MP.RegisterSyncMethod(typeof(FullRimTollCu3), nameof(SyncedUi));

            // V4 P0-4: RimToll.UI.Designator_TollTerritory has no parameterless ctor -> MP17 throws MissingMethodException on paint/erase.
            tTollDesig = AccessTools.TypeByName("RimToll.UI.Designator_TollTerritory");
            if (tTollDesig != null)
            {
                fTollDesigPost = AccessTools.Field(tTollDesig, "post");
                fTollDesigLayer = AccessTools.Field(tTollDesig, "layer");
                fTollDesigCode = AccessTools.Field(tTollDesig, "code");
                fTollDesigAdd = AccessTools.Field(tTollDesig, "add");
                if (fTollDesigPost != null && fTollDesigLayer != null && fTollDesigCode != null && fTollDesigAdd != null)
                {
                    MP.RegisterSyncWorker<Designator>(SyncDesignatorTollTerritory, tTollDesig, shouldConstruct: false);
                    Log.Message(FullCust3.Log3 + "RimToll: registered SyncWorker for Designator_TollTerritory (V4 P0-4).");
                }
            }

            // Wave 2B: AnswerLevy (levy.map owner), Dialog_TollPass.HandleStampInput Rand isolation,
            // Building_TollBooth toggle + markerHidden, Building_TollLogBarrier keepAside + Assign, ExposeData PruneExits guard.
            var answerLevyM = AccessTools.Method(stateType, "AnswerLevy", new[] { typeof(int) });
            if (answerLevyM != null)
            {
                MP.RegisterSyncMethod(typeof(FullRimTollCu3), nameof(SyncedAnswerLevy));
                h.Patch(answerLevyM,
                    prefix: new HarmonyMethod(typeof(FullRimTollCu3), nameof(LevyUiPrefix)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(FullRimTollCu3), nameof(UiFinalizer)));
            }

            Track2SMF.PatchPushPopRandMp(
                AccessTools.DeclaredMethod("RimToll.UI.Dialog_TollPass:HandleStampInput"),
                "RimToll Dialog_TollPass.HandleStampInput");

            boothType = AccessTools.TypeByName("RimToll.Buildings.Building_TollBooth");
            if (boothType != null)
            {
                boothActiveF          = AccessTools.Field(boothType, "active");
                boothToggledFrameF    = AccessTools.Field(boothType, "toggledFrame");
                boothTwinsP           = AccessTools.Property(boothType, "Twins");
                boothSpreadM          = AccessTools.DeclaredMethod(boothType, "Spread", Type.EmptyTypes);
                notifyBoothSuspendedM = AccessTools.DeclaredMethod(stateType, "Notify_BoothSuspended");
                var boothToggleLambda = AccessTools.DeclaredMethod(boothType, "<GetGizmos>b__109_2");
                if (boothToggleLambda != null && boothActiveF != null)
                {
                    MP.RegisterSyncMethod(typeof(FullRimTollCu3), nameof(SyncedToggleTollBooth));
                    h.Patch(boothToggleLambda, prefix: new HarmonyMethod(typeof(FullRimTollCu3), nameof(PreBoothToggle)) { priority = Priority.First });
                }
                MpCompat.RegisterLambdaMethod(boothType, "GetGizmos", 4);
            }

            barrierType = AccessTools.TypeByName("RimToll.Buildings.Building_TollLogBarrier");
            if (barrierType != null)
            {
                MpCompat.RegisterLambdaMethod(barrierType, "GetGizmos", 2);
                barrierAssignM = AccessTools.DeclaredMethod(barrierType, "Assign", new[] { typeof(Pawn), typeof(bool) });
                if (barrierAssignM != null)
                {
                    MP.RegisterSyncMethod(typeof(FullRimTollCu3), nameof(SyncedAssignBarrier));
                    h.Patch(barrierAssignM, prefix: new HarmonyMethod(typeof(FullRimTollCu3), nameof(PreBarrierAssign)) { priority = Priority.First });
                }
            }

            FieldV2SavePruneUtil.PatchSkipSavingPrune(
                AccessTools.DeclaredMethod(stateType, "ExposeData", Type.EmptyTypes),
                "RimToll GameComponent_TollState.ExposeData");

            Log.Message(FullCust3.Log3 + "RimToll: ReleaseWorker second read, ProcessPendingOpens faction push, 6 UI answers + AnswerLevy, Dialog_TollPass Rand, booth/barrier gizmos, and ExposeData guard registered");
        }

        // ReleaseWorker: the OfPlayer read that is not after Thing.get_Faction (the first pair is done by FullQ12) -> Resolve(w.pawn.Faction).
        static IEnumerable<CodeInstruction> ReleaseTranspiler(IEnumerable<CodeInstruction> instr)
        {
            var list = instr.ToList();
            int n = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (!list[i].Calls(FullCust3.OfPlayerGetter) || (i > 0 && list[i - 1].Calls(FullCust3.ThingFactionGetter))) continue;
                var labels = list[i].labels;
                var load = new CodeInstruction(OpCodes.Ldarg_1) { labels = new List<Label>(labels) };
                labels.Clear();
                list[i] = new CodeInstruction(OpCodes.Call, FullCust3.ResolveM);
                list.InsertRange(i, new[]
                {
                    load,
                    new CodeInstruction(OpCodes.Ldfld, workerPawnF),
                    new CodeInstruction(OpCodes.Callvirt, FullCust3.ThingFactionGetter),
                });
                i += 3;
                n++;
            }
            SecondReadSwapped = n;
            return list;
        }

        static bool PendingOpensPrefix(object __instance)
        {
            if (!FullCust3.NeedsRealPlayerOverride()) return true;
            var pending = (IList)pendingOpensF.GetValue(__instance);
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                var lord = (Lord)pending[i];
                pending.RemoveAt(i);
                if (lord == null || lord.Map == null || lord.ownedPawns.Count == 0 || lord.faction == null || lord.faction.IsPlayer) continue;
                var player = FullCust3.LowestRealPlayerIfSpectator(PlayerFactionForTick.ForMap(lord.Map)) ?? Faction.OfPlayer;
                if (FullCust3.IsSpectator(player)) continue;
                if (lord.faction.HostileTo(player) || lord.LordJob?.GetType().Name == "LordJob_TollVisit") continue;
                var booth = (Building)boothForM.Invoke(null, new object[] { lord });
                if (booth == null) continue;
                bool pushed = player != Faction.OfPlayer;
                if (pushed) FullCust3.Push(lord.Map, player);
                try { openM.Invoke(__instance, new object[] { lord, booth }); }
                finally { if (pushed) FullCust3.Pop(lord.Map); }
            }
            return false;
        }

        static Map PushCaseOwner(object inst, int id)
        {
            if (inst == null || !FullCust3.NeedsRealPlayerOverride() || getCaseM == null || caseMapF == null) return null;
            var tollCase = getCaseM.Invoke(inst, new object[] { id });
            var map = tollCase == null ? null : caseMapF.GetValue(tollCase) as Map;
            if (map == null) return null;
            var owner = FullCust3.LowestRealPlayerIfSpectator(PlayerFactionForTick.ForMap(map));
            if (owner == null || FullCust3.IsSpectator(owner) || owner == Faction.OfPlayer) return null;
            FullCust3.Push(map, owner);
            return map;
        }

        static bool UiPrefix(object __instance, MethodBase __originalMethod, object[] __args, out Map __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            if (MP.InInterface)
            {
                SyncedUi(__originalMethod.Name, (int)__args[0], __args.Length > 1 ? (int)__args[1] : 0);
                return false;
            }
            // Sim-tick call (e.g. GameComponentTick deadline timeout LetPass): run locally under the case map owner without recursing.
            __state = PushCaseOwner(__instance, (int)__args[0]);
            return true;
        }

        static Exception UiFinalizer(Map __state, Exception __exception)
        {
            if (__state != null) FullCust3.Pop(__state);
            return __exception;
        }

        [SyncMethod]
        static void SyncedUi(string name, int id, int level)
        {
            var inst = instanceP.GetValue(null);
            if (inst == null) return;
            var m = AccessTools.Method(stateType, name);
            if (m == null) return;
            var pushedMap = PushCaseOwner(inst, id);
            try { m.Invoke(inst, name == "DemandToll" ? new object[] { id, level } : new object[] { id }); }
            finally { if (pushedMap != null) FullCust3.Pop(pushedMap); }
        }

        static Map PushLevyOwner(object inst)
        {
            if (inst == null || !FullCust3.NeedsRealPlayerOverride() || levyF == null || levyMapF == null) return null;
            var levy = levyF.GetValue(inst);
            var map = levy == null ? null : levyMapF.GetValue(levy) as Map;
            if (map == null) return null;
            var owner = FullCust3.LowestRealPlayerIfSpectator(PlayerFactionForTick.ForMap(map));
            if (owner == null || FullCust3.IsSpectator(owner) || owner == Faction.OfPlayer) return null;
            FullCust3.Push(map, owner);
            return map;
        }

        static bool LevyUiPrefix(object __instance, int choice, out Map __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            if (MP.InInterface)
            {
                SyncedAnswerLevy(choice);
                return false;
            }
            __state = PushLevyOwner(__instance);
            return true;
        }

        static void SyncedAnswerLevy(int choice)
        {
            var inst = instanceP?.GetValue(null);
            if (inst == null) return;
            var m = AccessTools.Method(stateType, "AnswerLevy", new[] { typeof(int) });
            if (m == null) return;
            var pushedMap = PushLevyOwner(inst);
            try { m.Invoke(inst, new object[] { choice }); }
            finally { if (pushedMap != null) FullCust3.Pop(pushedMap); }
        }

        static bool PreBoothToggle(Building __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || __instance == null) return true;
            int curFrame = RealTime.frameCount;
            if (boothToggledFrameF != null && (int)boothToggledFrameF.GetValue(__instance) == curFrame)
                return false;
            if (boothTwinsP?.GetValue(__instance) is IList twins && boothToggledFrameF != null)
            {
                for (int i = 0; i < twins.Count; i++)
                    if (twins[i] != null) boothToggledFrameF.SetValue(twins[i], curFrame);
            }
            SyncedToggleTollBooth(__instance);
            return false;
        }

        static void SyncedToggleTollBooth(Building booth)
        {
            if (booth == null || booth.Destroyed || boothActiveF == null) return;
            bool next = !(bool)boothActiveF.GetValue(booth);
            boothActiveF.SetValue(booth, next);
            if (!next)
            {
                var inst = instanceP?.GetValue(null);
                if (inst != null) notifyBoothSuspendedM?.Invoke(inst, new object[] { booth });
            }
            boothSpreadM?.Invoke(booth, null);
        }

        static bool PreBarrierAssign(Building __instance, Pawn p, bool ordered)
        {
            if (!ordered || !MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null || p == null)
                return true;
            SyncedAssignBarrier(__instance, p);
            return false;
        }

        static void SyncedAssignBarrier(Building barrier, Pawn pawn)
        {
            if (barrier == null || barrier.Destroyed || pawn == null || pawn.Dead) return;
            barrierAssignM?.Invoke(barrier, new object[] { pawn, true });
        }

        static void SyncDesignatorTollTerritory(SyncWorker sync, ref Designator desig)
        {
            if (sync.isWriting)
            {
                sync.Write(fTollDesigPost.GetValue(desig) as Thing);
                sync.Write((int)fTollDesigLayer.GetValue(desig));
                sync.Write((int)fTollDesigCode.GetValue(desig));
                sync.Write((bool)fTollDesigAdd.GetValue(desig));
            }
            else
            {
                var post = sync.Read<Thing>();
                int layer = sync.Read<int>();
                int code = sync.Read<int>();
                bool add = sync.Read<bool>();
                if (post != null && !post.Destroyed && tTollDesig != null)
                    desig = (Designator)Activator.CreateInstance(tTollDesig, post, layer, code, add);
            }
        }
    }
}

namespace Multiplayer.Compat
{
    /// <summary>Visit Settlements (ninagoblin.visitsettlements): TriggerRaidEvent(Map) reads Faction.OfPlayer in a closure (HostileTo filter) from a world component tick,
    /// where it is the spectator. The visited settlement map has no player owner, so the visiting player is the owner of the colonists spawned on it:
    /// the lowest-loadID non-spectator player faction with a spawned pawn there is pushed around the call (map passed), popped in a finalizer.
    /// DropFoodPodsForSettlements (same class, per-map loop, pod filter) is not covered.</summary>
    internal static class FullVisitRaidCu3
    {
        public static void Init()
        {
            var m = AccessTools.Method("VS_WorldComponent_SettlementEvents:TriggerRaidEvent");
            if (m == null) { Log.Error(FullCust3.Log3 + "Visit Settlements: TriggerRaidEvent not found"); return; }
            MpCompat.harmony.Patch(m,
                prefix: new HarmonyMethod(typeof(FullVisitRaidCu3), nameof(Pre)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(FullVisitRaidCu3), nameof(Fin)));
            Log.Message(FullCust3.Log3 + "Visit Settlements: TriggerRaidEvent visiting-player faction push registered");
        }

        /// <summary>Visiting player faction of a map: lowest loadID among player-faction pawns spawned there, or null.</summary>
        internal static Faction VisitorFaction(Map map)
        {
            if (map == null) return null;
            Faction best = null;
            foreach (var p in map.mapPawns.AllPawnsSpawned)
            {
                var f = p?.Faction;
                if (f == null || !f.IsPlayer || f.def == null || !f.def.isPlayer || FullCust3.IsSpectator(f)) continue;
                if (best == null || f.loadID < best.loadID) best = f;
            }
            return best;
        }

        static void Pre(Map map, out bool __state)
        {
            __state = false;
            if (!FullCust3.NeedsRealPlayerOverride()) return;
            var f = VisitorFaction(map) ?? FullCust10.TileOwner(map) ?? FullCust3.LowestRealPlayerIfSpectator(Faction.OfPlayer);
            if (f == null || f == Faction.OfPlayer || FullCust3.IsSpectator(f)) return;
            FullCust3.Push(map, f);
            __state = true;
        }

        static void Fin(Map map, bool __state)
        {
            if (__state) FullCust3.Pop(map);
        }
    }
}

namespace Multiplayer.Compat
{
    /// <summary>Worksites Expanded / MiningOutpost (godsfathermixtape.worksitesexpanded).
    /// 1) WorkSiteDefenseTracker methods that read Faction.OfPlayer (IssueOffer, ApplyTruce, RestoreRelation, DetermineAttacker, SettleAttackerRelation,
    ///    OnDefenseSuccess) run from the game component tick under the spectator. The owner is the player faction at the site: lowest loadID of a player pawn
    ///    spawned on the site map, else of a player caravan on the tile, else lowest loadID non-spectator player faction (deterministic). Pushed with a finalizer pop.
    /// 2) WorksiteImpressionTracker.MakeOffer: pushes the leader pawn's faction.
    /// 3) UI float-menu actions (RecruitImpressed, SetEscort, ClearEscort) become synced methods. Ask-for-healing lambda and Dialog_Parley buttons are NOT synced.</summary>
    internal static class FullMiningOutpostCu3
    {
        static FieldInfo worldTileF;
        static MethodInfo siteOnTileM;
        static FieldInfo leaderF;
        static bool ownerOfErrLogged;

        public static void Init()
        {
            var tr = AccessTools.TypeByName("MiningOutpost.WorkSiteDefenseTracker");
            var defT = AccessTools.TypeByName("MiningOutpost.WorkSiteDefense");
            worldTileF = AccessTools.Field(defT, "worldTile");
            siteOnTileM = AccessTools.Method(tr, "GetSiteOnTile");
            var h = MpCompat.harmony;
            int n = 0;
            foreach (var name in new[] { "IssueOffer", "ApplyTruce", "RestoreRelation", "DetermineAttacker", "SettleAttackerRelation", "OnDefenseSuccess", "TurnHostile" })
            {
                var m = AccessTools.Method(tr, name);
                if (m == null) { Log.Error(FullCust3.Log3 + "MiningOutpost: " + name + " not found"); continue; }
                h.Patch(m, prefix: new HarmonyMethod(typeof(FullMiningOutpostCu3), nameof(PreDef)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(FullMiningOutpostCu3), nameof(Fin)));
                n++;
            }
            var imp = AccessTools.TypeByName("MiningOutpost.WorksiteImpressionTracker");
            var mo = AccessTools.Method(imp, "MakeOffer");
            if (mo == null) Log.Error(FullCust3.Log3 + "MiningOutpost: MakeOffer not found");
            else
            {
                leaderF = AccessTools.Field(AccessTools.TypeByName("MiningOutpost.WorksiteImpressionRecord"), "leader");
                h.Patch(mo, prefix: new HarmonyMethod(typeof(FullMiningOutpostCu3), nameof(PreOffer)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(FullMiningOutpostCu3), nameof(Fin)));
                n++;
            }
            int s = 0;
            foreach (var (t, name) in new[] { ("MiningOutpost.WorksiteRecruitUtility", "RecruitImpressed"), ("MiningOutpost.WorksiteEscortTracker", "SetEscort"), ("MiningOutpost.WorksiteEscortTracker", "ClearEscort") })
            {
                var m = AccessTools.Method(t + ":" + name);
                if (m == null) { Log.Error(FullCust3.Log3 + "MiningOutpost: " + name + " not found"); continue; }
                MP.RegisterSyncMethod(m);
                s++;
            }
            Log.Message(FullCust3.Log3 + "MiningOutpost: " + n + " OfPlayer owners pushed, " + s + " UI actions synced registered");
        }

        internal static Faction OwnerOf(object def)
        {
            Faction best = null;
            Map map = null;
            int tile = -1;
            bool hasTile = false;
            try
            {
                tile = Convert.ToInt32(worldTileF.GetValue(def));
                hasTile = true;
                var site = siteOnTileM?.Invoke(null, new object[] { tile }) as MapParent;
                map = site?.Map;
            }
            catch (Exception e)
            {
                if (!ownerOfErrLogged) { ownerOfErrLogged = true; Log.Warning(FullCust3.Log3 + "MiningOutpost OwnerOf site lookup failed: " + e.GetType().Name + ": " + e.Message); }
            }
            if (map != null) best = FullVisitRaidCu3.VisitorFaction(map);
            if (best == null && map == null)
            {
                foreach (var c in Find.WorldObjects.Caravans)
                {
                    if (c == null || (hasTile && c.Tile.tileId != tile)) continue;
                    var f = c.Faction;
                    if (f == null || !f.IsPlayer || !f.def.isPlayer || FullCust3.IsSpectator(f)) continue;
                    if (best == null || f.loadID < best.loadID) best = f;
                }
            }
            return best ?? FullCust3.LowestRealPlayer();
        }

        static void PreDef(object[] __args, out bool __state)
        {
            __state = false;
            if (!FullCust3.NeedsRealPlayerOverride()) return;
            object def = null;
            foreach (var a in __args) if (a != null && a.GetType() == worldTileF.DeclaringType) { def = a; break; }
            if (def == null) return;
            var f = OwnerOf(def);
            if (f == null || f == Faction.OfPlayer || FullCust3.IsSpectator(f)) return;
            FullCust3.Push(null, f);
            __state = true;
        }

        static void PreOffer(object r, out bool __state)
        {
            __state = false;
            if (!FullCust3.NeedsRealPlayerOverride()) return;
            var leaderFac = (leaderF.GetValue(r) as Pawn)?.Faction;
            var f = leaderFac != null && leaderFac.IsPlayer && !FullCust3.IsSpectator(leaderFac)
                ? leaderFac
                : FullCust3.LowestRealPlayerIfSpectator(Faction.OfPlayer);
            if (f == null || f == Faction.OfPlayer || FullCust3.IsSpectator(f)) return;
            FullCust3.Push(null, f);
            __state = true;
        }

        static void Fin(bool __state)
        {
            if (__state) FullCust3.Pop(null);
        }
    }
}

namespace Multiplayer.Compat
{
    /// <summary>Panhandling (acutus.begging), one bundle.
    /// 1) PanhandlingWorldComponent.BeginBegging (called from Dialog_Panhandling) is sent as one synced static call; the alms requests and the breakdown (mod classes)
    ///    travel as parallel lists of primitives / defs / things and are rebuilt on every PC, then the original method runs.
    /// 2) ResolveSession (world tick) runs with session.caravan.Faction pushed (goodwill, hostility, letter, drafting).
    /// 3) StartAssaultEncounterNow (can run in a queued long event) runs with that faction pushed, and CameraJumper.TryJumpAndSelect inside it only jumps on the PC
    ///    whose own faction owns the caravan. Rand inside the long event is NOT touched (row 543).</summary>
    internal static class FullPanhandlingCu3
    {
        static Type almsT, breakdownT, compT, sessionT;
        static FieldInfo[] af;
        static FieldInfo bdBase, bdNeg, sCaravan;
        static MethodInfo beginM;
        [ThreadStatic] static Faction assaultOwner;

        public static void Init()
        {
            compT = AccessTools.TypeByName("Panhandling.PanhandlingWorldComponent");
            almsT = AccessTools.TypeByName("Panhandling.PanhandlingAlmsRequest");
            breakdownT = AccessTools.TypeByName("Panhandling.PanhandlingQualityBreakdown");
            sessionT = AccessTools.TypeByName("Panhandling.PanhandlingSession");
            beginM = AccessTools.Method(compT, "BeginBegging");
            var resolveM = AccessTools.Method(compT, "ResolveSession");
            var assaultM = AccessTools.Method(compT, "StartAssaultEncounterNow");
            var jumpM = AccessTools.Method(typeof(CameraJumper), nameof(CameraJumper.TryJumpAndSelect));
            string[] names = { "sourceThing", "def", "stuff", "quality", "hitPoints", "count", "marketValuePerUnit", "massPerUnit" };
            af = names.Select(n => AccessTools.Field(almsT, n)).ToArray();
            bdBase = AccessTools.Field(breakdownT, "baseQuality");
            bdNeg = AccessTools.Field(breakdownT, "negotiator");
            sCaravan = AccessTools.Field(sessionT, "caravan");
            if (beginM == null || resolveM == null || assaultM == null || jumpM == null || af.Any(x => x == null) || bdBase == null || bdNeg == null || sCaravan == null)
            {
                Log.Error(FullCust3.Log3 + "Panhandling: member missing, nothing patched");
                return;
            }
            var h = MpCompat.harmony;
            h.Patch(beginM, prefix: new HarmonyMethod(typeof(FullPanhandlingCu3), nameof(BeginPrefix)) { priority = Priority.First });
            h.Patch(resolveM, prefix: new HarmonyMethod(typeof(FullPanhandlingCu3), nameof(PushPre)) { priority = Priority.First }, finalizer: new HarmonyMethod(typeof(FullPanhandlingCu3), nameof(PopFin)));
            h.Patch(assaultM, prefix: new HarmonyMethod(typeof(FullPanhandlingCu3), nameof(AssaultPre)) { priority = Priority.First }, finalizer: new HarmonyMethod(typeof(FullPanhandlingCu3), nameof(AssaultFin)));
            h.Patch(jumpM, prefix: new HarmonyMethod(typeof(FullPanhandlingCu3), nameof(JumpPre)) { priority = Priority.First });
            MP.RegisterSyncMethod(typeof(FullPanhandlingCu3), nameof(SyncedBegin));
            Log.Message(FullCust3.Log3 + "Panhandling: BeginBegging synced, ResolveSession/StartAssaultEncounterNow faction push, camera jump guard registered");
        }

        static bool BeginPrefix(Caravan caravan, Settlement settlement, IEnumerable<Pawn> crew, IEnumerable alms, object breakdown)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var src = new List<Thing>(); var defs = new List<ThingDef>(); var stuffs = new List<string>();
            var ints = new List<int>(); var floats = new List<float>();
            float quality = (float)AccessTools.PropertyGetter(breakdownT, "TotalQuality").Invoke(breakdown, null);
            floats.Add(quality);
            foreach (var a in alms)
            {
                var st = (Thing)af[0].GetValue(a);
                int si = -1;
                if (st != null) { si = src.Count; src.Add(st); }
                defs.Add((ThingDef)af[1].GetValue(a));
                stuffs.Add(((ThingDef)af[2].GetValue(a))?.defName ?? "");
                var qv = (QualityCategory?)af[3].GetValue(a);
                ints.Add(qv.HasValue ? (int)qv.Value : -1); ints.Add((int)af[4].GetValue(a)); ints.Add((int)af[5].GetValue(a)); ints.Add(si);
                floats.Add((float)af[6].GetValue(a)); floats.Add((float)af[7].GetValue(a));
            }
            SyncedBegin(caravan, settlement, crew.ToList(), (Pawn)bdNeg.GetValue(breakdown), src, defs, stuffs, ints, floats);
            return false;
        }

        // 9 parameters on purpose: HarmonyLib MethodInvoker.GetHandler (used by MP's SyncMethod) throws ArgumentException "opcode" at 13 parameters (D2 cu3).
        // Per alms request: defs[i], stuffs[i] (defName or ""), ints[4i..4i+3] = quality(-1 none), hitPoints, count, index into src (-1 none), floats[1+2i], floats[2+2i] = value, mass; floats[0] = base quality.
        [SyncMethod]
        static void SyncedBegin(Caravan caravan, Settlement settlement, List<Pawn> crew, Pawn negotiator, List<Thing> src, List<ThingDef> defs, List<string> stuffs,
            List<int> ints, List<float> floats)
        {
            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(almsT));
            for (int i = 0; i < defs.Count; i++)
            {
                var a = Activator.CreateInstance(almsT);
                int si = ints[4 * i + 3];
                af[0].SetValue(a, si < 0 ? null : src[si]); af[1].SetValue(a, defs[i]);
                af[2].SetValue(a, stuffs[i].Length == 0 ? null : DefDatabase<ThingDef>.GetNamedSilentFail(stuffs[i]));
                int qi = ints[4 * i];
                af[3].SetValue(a, qi < 0 ? (QualityCategory?)null : (QualityCategory)qi);
                af[4].SetValue(a, ints[4 * i + 1]); af[5].SetValue(a, ints[4 * i + 2]); af[6].SetValue(a, floats[1 + 2 * i]); af[7].SetValue(a, floats[2 + 2 * i]);
                list.Add(a);
            }
            var bd = Activator.CreateInstance(breakdownT);
            bdBase.SetValue(bd, floats[0]);
            bdNeg.SetValue(bd, negotiator);
            var inst = AccessTools.PropertyGetter(compT, "Instance").Invoke(null, null);
            beginM.Invoke(inst, new object[] { caravan, settlement, crew, list, bd });
        }

        static Faction SessionOwner(object session)
        {
            var f = (sCaravan.GetValue(session) as Caravan)?.Faction;
            return f != null && f.IsPlayer && !FullCust3.IsSpectator(f) ? f : null;
        }

        static void PushPre(object session, out bool __state)
        {
            __state = false;
            if (!FullCust3.NeedsRealPlayerOverride()) return;
            var f = SessionOwner(session) ?? FullCust3.LowestRealPlayerIfSpectator(Faction.OfPlayer);
            if (f == null || f == Faction.OfPlayer || FullCust3.IsSpectator(f)) return;
            FullCust3.Push(null, f);
            __state = true;
        }

        static void PopFin(bool __state)
        {
            if (__state) FullCust3.Pop(null);
        }

        [ThreadStatic] static bool randPushed;

        // cu9 (M6 Rand): the long event runs outside the tick, so Rand there is not the synced state. Seed it from saved ids so both PCs draw the same values.
        static void AssaultPre(object session, List<Pawn> assaulted, out bool __state)
        {
            PushPre(session, out __state);
            assaultOwner = MP.IsInMultiplayer ? SessionOwner(session) : null;
            randPushed = false;
            if (!MP.IsInMultiplayer) return;
            int seed = (sCaravan.GetValue(session) as Caravan)?.ID ?? 0;
            if (assaulted != null) foreach (var p in assaulted) if (p != null) seed = seed * 31 + p.thingIDNumber;
            Rand.PushState(seed);
            randPushed = true;
        }

        static void AssaultFin(bool __state)
        {
            if (randPushed) { randPushed = false; Rand.PopState(); }
            assaultOwner = null;
            PopFin(__state);
        }

        static bool JumpPre()
        {
            var owner = assaultOwner;
            if (owner == null || !MP.IsInMultiplayer) return true;
            return owner == MP.RealPlayerFaction;
        }
    }
}

namespace Multiplayer.Compat
{
    /// <summary>Panhandling (acutus.begging): see FullPanhandlingCu3.</summary>
    [MpCompatFor("acutus.begging")]
    class FullPanhandling
    {
        public FullPanhandling(ModContentPack mod) => FullPanhandlingCu3.Init();
    }
}

namespace Multiplayer.Compat
{
    /// <summary>Semi Random Research (cruesoe.semirandompfork.continued): ResearchTracker is one WorldComponent with one shared offer list, and GetResearchableProjects
    /// (rolled from the world tick, under the spectator) reads Faction.OfPlayer.def.techLevel twice (plus a lambda capture). Each read becomes TechFaction():
    /// Faction.OfPlayer when it is a real player, else the lowest-loadID non-spectator player faction (same on every PC, no Rand). The shared offer list means one
    /// faction's tech level decides for all; UI buttons of MainTabWindow_NextResearch are NOT synced.</summary>
    [MpCompatFor("cruesoe.semirandompfork.continued")]
    class FullSemiRandomResearch
    {
        static int swapped = -1;

        public FullSemiRandomResearch(ModContentPack mod)
        {
            var m = AccessTools.Method("CM_Semi_Random_Research.ResearchTracker:GetResearchableProjects");
            if (m == null) { Log.Error(FullCust3.Log3 + "Semi Random Research: GetResearchableProjects not found"); return; }
            MpCompat.harmony.Patch(m, transpiler: new HarmonyMethod(typeof(FullSemiRandomResearch), nameof(Tr)));
            Log.Message(FullCust3.Log3 + "Semi Random Research: GetResearchableProjects tech level faction registered (" + swapped + " reads)");
        }

        public static Faction TechFaction()
        {
            var f = Faction.OfPlayer;
            if (!FullCust3.NeedsRealPlayerOverride()) return f;
            return FullCust3.LowestRealPlayerIfSpectator(f) ?? f;
        }

        static IEnumerable<CodeInstruction> Tr(IEnumerable<CodeInstruction> instr)
        {
            var list = instr.ToList();
            var me = AccessTools.Method(typeof(FullSemiRandomResearch), nameof(TechFaction));
            int n = 0;
            foreach (var ci in list)
                if (ci.Calls(FullCust3.OfPlayerGetter)) { ci.opcode = OpCodes.Call; ci.operand = me; n++; }
            swapped = n;
            return list;
        }
    }
}
