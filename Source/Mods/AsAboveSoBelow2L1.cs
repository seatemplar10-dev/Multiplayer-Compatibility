using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>As Above So Below 2 by Astryl. Column gizmo toggles, per-faction ABBandComponents cache, deterministic combat/stair/leaver/arrival MP fixes.</summary>
    [MpCompatFor("astryl.AsAboveSoBelow2")]
    internal class AsAboveSoBelow2L1
    {
        static Type colType, netsType, netType;
        static MethodInfo toggle, byId;
        static AccessTools.FieldRef<object, string> netId;

        // MPC-1: Per-faction ABBandComponents cache
        private sealed class MapBandStore
        {
            public int mapVersion;
            public readonly Dictionary<int, object> byFaction = new Dictionary<int, object>();
        }

        private static ConditionalWeakTable<Map, MapBandStore> bandStores = new ConditionalWeakTable<Map, MapBandStore>();
        private static Type abBandDataType, abMapDataType;
        private static Func<Map, bool> abBanded;
        private static Func<Map, int> abBandCount;
        private static Action abInvalidate;
        private static FastInvokeHandler abBandBuild;
        private static FieldInfo fBandVersion, fBandRebuilds, fBandBuiltVersion, fMapDataBands;

        // MPC-1: ABCombatPosition static loop* reset fields
        private static FieldInfo fLoopPawn, fLoopTarget, fLoopFrame, fLoopTick, fLoopCount;

        // MPC-1: ABBandArrivals.Category cached boxed enum values
        private static object abCategoryRaider, abCategoryFriendly;

        public AsAboveSoBelow2L1(ModContentPack mod)
        {
            colType = AccessTools.TypeByName("AsAboveSoBelow.Building_ABColumn");
            netsType = AccessTools.TypeByName("AsAboveSoBelow.ABColumnNetworks");
            netType = AccessTools.TypeByName("AsAboveSoBelow.ABNetwork");
            toggle = AccessTools.Method(colType, "Toggle", new[] { netType });
            byId = AccessTools.Method(netsType, "ById");
            netId = AccessTools.FieldRefAccess<string>(netType, "id");
            if (toggle == null || byId == null) throw new Exception("AsAboveSoBelow2: Toggle or ById not found");

            // ABNetwork is not serialisable: sync (column Thing, network id string) and redirect the private Toggle(ABNetwork) to it.
            MP.RegisterSyncMethod(typeof(AsAboveSoBelow2L1), nameof(SyncedToggle));
            MpCompat.harmony.Patch(toggle, prefix: new HarmonyMethod(typeof(AsAboveSoBelow2L1), nameof(PreToggle)));
            Log.Message("[MPCompat - FULL1127 L1] AsAboveSoBelow2: Building_ABColumn.Toggle registered");

            InstallBandComponentsIsolation();
            InstallCombatPositionDeterminism();
            InstallStairAnimDeterminism();
            InstallLeaverExitFix();
            InstallBandArrivalsFix();

            var clearAll = AccessTools.DeclaredMethod("Verse.Profile.MemoryUtility:ClearAllMapsAndWorld");
            if (clearAll != null)
                MpCompat.harmony.Patch(clearAll, postfix: new HarmonyMethod(typeof(AsAboveSoBelow2L1), nameof(PostClearAllMapsAndWorld)));
        }

        private static void InstallBandComponentsIsolation()
        {
            var bandCompType = AccessTools.TypeByName("AsAboveSoBelow.ABBandComponents");
            var bandsType = AccessTools.TypeByName("AsAboveSoBelow.ABBands");
            abBandDataType = AccessTools.TypeByName("AsAboveSoBelow.ABBandComponents+BandData");
            abMapDataType = AccessTools.TypeByName("AsAboveSoBelow.ABBandComponents+MapData");

            var mBandFor = bandCompType == null ? null : AccessTools.DeclaredMethod(bandCompType, "BandFor", new[] { typeof(Map), typeof(int) });
            var mBuild = bandCompType == null || abBandDataType == null ? null : AccessTools.DeclaredMethod(bandCompType, "Build", new[] { typeof(Map), typeof(int), abBandDataType });
            var mInvalidate = bandCompType == null ? null : AccessTools.DeclaredMethod(bandCompType, "Invalidate", Type.EmptyTypes);
            var mBanded = bandsType == null ? null : AccessTools.DeclaredMethod(bandsType, "Banded", new[] { typeof(Map) });
            var mBandCount = bandsType == null ? null : AccessTools.DeclaredMethod(bandsType, "BandCount", new[] { typeof(Map) });

            fBandVersion = bandCompType == null ? null : AccessTools.DeclaredField(bandCompType, "version");
            fBandRebuilds = bandCompType == null ? null : AccessTools.DeclaredField(bandCompType, "rebuilds");
            fBandBuiltVersion = abBandDataType == null ? null : AccessTools.DeclaredField(abBandDataType, "builtVersion");
            fMapDataBands = abMapDataType == null ? null : AccessTools.DeclaredField(abMapDataType, "bands");

            if (mBandFor == null || mBuild == null || mInvalidate == null || mBanded == null || mBandCount == null
                || fBandVersion == null || fBandRebuilds == null || fBandBuiltVersion == null || fMapDataBands == null)
            {
                Log.Warning("[MPCompat - FIELD1p] AsAboveSoBelow2: ABBandComponents members not found; per-faction band cache skipped");
                return;
            }

            abBanded = (Func<Map, bool>)Delegate.CreateDelegate(typeof(Func<Map, bool>), mBanded);
            abBandCount = (Func<Map, int>)Delegate.CreateDelegate(typeof(Func<Map, int>), mBandCount);
            abInvalidate = (Action)Delegate.CreateDelegate(typeof(Action), mInvalidate);
            abBandBuild = MethodInvoker.GetHandler(mBuild);

            MpCompat.harmony.Patch(mBandFor, prefix: new HarmonyMethod(typeof(AsAboveSoBelow2L1), nameof(PreBandFor)));

            var mSetFaction = AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.SetFaction), new[] { typeof(Faction), typeof(Pawn) });
            if (mSetFaction != null)
                MpCompat.harmony.Patch(mSetFaction, postfix: new HarmonyMethod(typeof(AsAboveSoBelow2L1), nameof(PostThingSetFaction)));

            Log.Message("[MPCompat - FIELD1p] AsAboveSoBelow2: per-faction ABBandComponents.BandFor + Thing.SetFaction door invalidation patched");
        }

        private static bool PreBandFor(Map map, int band, ref object __result)
        {
            if (!MP.IsInMultiplayer) return true;
            if (map == null || !abBanded(map) || band < 0)
            {
                __result = null;
                return false;
            }

            int fid = Faction.OfPlayerSilentFail?.loadID ?? -1;
            var store = bandStores.GetOrCreateValue(map);
            if (!store.byFaction.TryGetValue(fid, out var mapData) || mapData == null)
            {
                mapData = Activator.CreateInstance(abMapDataType, nonPublic: true);
                store.byFaction[fid] = mapData;
            }

            int bandCount = abBandCount(map);
            var bands = (Array)fMapDataBands.GetValue(mapData);
            if (bands == null || bands.Length != bandCount)
            {
                bands = Array.CreateInstance(abBandDataType, bandCount);
                fMapDataBands.SetValue(mapData, bands);
            }

            if (band >= bands.Length)
            {
                __result = null;
                return false;
            }

            var bd = bands.GetValue(band);
            if (bd == null)
            {
                bd = Activator.CreateInstance(abBandDataType, nonPublic: true);
                bands.SetValue(bd, band);
            }

            int curVersion = unchecked((int)fBandVersion.GetValue(null) + store.mapVersion);
            int builtVersion = (int)fBandBuiltVersion.GetValue(bd);
            if (builtVersion != curVersion)
            {
                abBandBuild(null, map, band, bd);
                fBandBuiltVersion.SetValue(bd, curVersion);
                if (!MP.InInterface)
                    fBandRebuilds.SetValue(null, (int)fBandRebuilds.GetValue(null) + 1);
            }

            __result = bd;
            return false;
        }

        private static void PostThingSetFaction(Thing __instance)
        {
            if (MP.IsInMultiplayer && __instance is Building_Door && __instance.Spawned)
            {
                if (__instance.Map != null && bandStores.TryGetValue(__instance.Map, out var store))
                    store.mapVersion++;
                abInvalidate?.Invoke();
            }
        }

        private static void InstallCombatPositionDeterminism()
        {
            var combatPosType = AccessTools.TypeByName("AsAboveSoBelow.ABCombatPosition");
            var mStandStill = combatPosType == null ? null : AccessTools.DeclaredMethod(combatPosType, "StandStillLoopTrips");
            if (combatPosType == null || mStandStill == null)
            {
                Log.Warning("[MPCompat - FIELD1p] AsAboveSoBelow2: ABCombatPosition.StandStillLoopTrips not found");
                return;
            }

            fLoopPawn = AccessTools.DeclaredField(combatPosType, "loopPawn")
                        ?? AccessTools.DeclaredField(combatPosType, "loopPawnId");
            fLoopTarget = AccessTools.DeclaredField(combatPosType, "loopTarget")
                          ?? AccessTools.DeclaredField(combatPosType, "loopTargetId");
            fLoopFrame = AccessTools.DeclaredField(combatPosType, "loopFrame");
            fLoopTick = AccessTools.DeclaredField(combatPosType, "loopTick");
            fLoopCount = AccessTools.DeclaredField(combatPosType, "loopCount");

            MpCompat.harmony.Patch(mStandStill, transpiler: new HarmonyMethod(typeof(AsAboveSoBelow2L1), nameof(TranspileStandStillLoopTrips)));
            Log.Message("[MPCompat - FIELD1p] AsAboveSoBelow2: ABCombatPosition.StandStillLoopTrips frameCount transpiled");
        }

        private static int GetDeterministicFrameCount()
            => MP.IsInMultiplayer ? 0 : Time.frameCount;

        private static IEnumerable<CodeInstruction> TranspileStandStillLoopTrips(IEnumerable<CodeInstruction> instructions)
        {
            var replacement = AccessTools.Method(typeof(AsAboveSoBelow2L1), nameof(GetDeterministicFrameCount));
            int replaced = 0;
            foreach (var ci in instructions)
            {
                if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt)
                    && ci.operand is MethodInfo mi
                    && mi.Name == "get_frameCount"
                    && mi.DeclaringType?.FullName == "UnityEngine.Time")
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = replacement;
                    replaced++;
                }
                yield return ci;
            }
            if (replaced == 0)
                Log.Warning("[MPCompat - FIELD1p] AsAboveSoBelow2: no UnityEngine.Time.get_frameCount found in StandStillLoopTrips");
        }

        private static void InstallStairAnimDeterminism()
        {
            var animType = AccessTools.TypeByName("AsAboveSoBelow.ABStairAnim");
            var mBegin = animType == null ? null : AccessTools.DeclaredMethod(
                animType, "Begin",
                new[] { typeof(Pawn), typeof(Building_Door), typeof(Building_Door), typeof(int), typeof(int), typeof(int).MakeByRefType() });
            if (mBegin == null)
            {
                Log.Warning("[MPCompat - FIELD1p] AsAboveSoBelow2: ABStairAnim.Begin not found");
                return;
            }

            MpCompat.harmony.Patch(mBegin, prefix: new HarmonyMethod(typeof(AsAboveSoBelow2L1), nameof(PreStairAnimBegin)));
            Log.Message("[MPCompat - FIELD1p] AsAboveSoBelow2: ABStairAnim.Begin disabled in MP (forces instant CarryNow)");
        }

        private static bool PreStairAnimBegin(ref int entryTicks, ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            entryTicks = 0;
            __result = false;
            return false;
        }

        private static void InstallLeaverExitFix()
        {
            var leaverType = AccessTools.TypeByName("AsAboveSoBelow.ABBandLeaverExit");
            if (leaverType == null)
            {
                Log.Message("[MPCompat - FIELD1p] AsAboveSoBelow2: ABBandLeaverExit retired upstream, skipped");
                return;
            }
            var mTryExit = AccessTools.DeclaredMethod(leaverType, "TryExit");
            if (mTryExit == null)
            {
                Log.Warning("[MPCompat - FIELD1p] AsAboveSoBelow2: ABBandLeaverExit.TryExit not found");
                return;
            }

            MpCompat.harmony.Patch(mTryExit, prefix: new HarmonyMethod(typeof(AsAboveSoBelow2L1), nameof(PreLeaverTryExit)));
            Log.Message("[MPCompat - FIELD1p] AsAboveSoBelow2: ABBandLeaverExit.TryExit patched to protect all player pawns");
        }

        private static bool PreLeaverTryExit(Pawn p)
        {
            if (!MP.IsInMultiplayer) return true;
            if (p?.Faction != null && p.Faction.IsPlayer)
                return false;
            return true;
        }

        private static void InstallBandArrivalsFix()
        {
            var arrivalsType = AccessTools.TypeByName("AsAboveSoBelow.ABBandArrivals");
            if (arrivalsType == null)
            {
                Log.Message("[MPCompat - FIELD1p] AsAboveSoBelow2: ABBandArrivals retired upstream, skipped");
                return;
            }
            var categoryType = AccessTools.TypeByName("AsAboveSoBelow.ABBandArrivals+Category");
            var mClassify = AccessTools.DeclaredMethod(arrivalsType, "ClassifyFaction", new[] { typeof(Faction) });
            if (mClassify == null || categoryType == null)
            {
                Log.Warning("[MPCompat - FIELD1p] AsAboveSoBelow2: ABBandArrivals.ClassifyFaction or Category not found");
                return;
            }

            abCategoryRaider = Enum.IsDefined(categoryType, "Raider") ? Enum.Parse(categoryType, "Raider") : Enum.ToObject(categoryType, 0);
            abCategoryFriendly = Enum.IsDefined(categoryType, "Friendly") ? Enum.Parse(categoryType, "Friendly") : Enum.ToObject(categoryType, 1);

            MpCompat.harmony.Patch(mClassify, prefix: new HarmonyMethod(typeof(AsAboveSoBelow2L1), nameof(PreClassifyFaction)));
            Log.Message("[MPCompat - FIELD1p] AsAboveSoBelow2: ABBandArrivals.ClassifyFaction patched for Spectator/multifaction MP");
        }

        private static bool PreClassifyFaction(Faction f, ref object __result)
        {
            if (!MP.IsInMultiplayer) return true;
            if (f == null || f.IsPlayer)
            {
                __result = abCategoryFriendly;
                return false;
            }

            var cur = Faction.OfPlayerSilentFail;
            if (cur == null || TribalsEraStore.IsSpectator(cur))
            {
                var mgr = Find.World?.factionManager;
                if (mgr != null)
                {
                    var all = mgr.AllFactionsListForReading;
                    var players = new List<Faction>();
                    for (int i = 0; i < all.Count; i++)
                    {
                        var pf = all[i];
                        if (pf != null && pf.IsPlayer && !TribalsEraStore.IsSpectator(pf))
                            players.Add(pf);
                    }
                    players.Sort((a, b) => a.loadID.CompareTo(b.loadID));
                    for (int i = 0; i < players.Count; i++)
                    {
                        if (f.HostileTo(players[i]))
                        {
                            __result = abCategoryRaider;
                            return false;
                        }
                    }
                }
                __result = abCategoryFriendly;
                return false;
            }

            return true;
        }

        private static void PostClearAllMapsAndWorld()
        {
            bandStores = new ConditionalWeakTable<Map, MapBandStore>();
            if (fLoopPawn != null)
                fLoopPawn.SetValue(null, fLoopPawn.FieldType == typeof(int) ? (object)0 : null);
            if (fLoopTarget != null)
                fLoopTarget.SetValue(null, fLoopTarget.FieldType == typeof(int) ? (object)0 : null);
            fLoopFrame?.SetValue(null, -1);
            fLoopTick?.SetValue(null, -1);
            fLoopCount?.SetValue(null, 0);
        }

        static bool PreToggle(Thing __instance, object n)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            SyncedToggle(__instance, netId(n));
            return false;
        }

        static void SyncedToggle(Thing column, string id)
        {
            var net = byId.Invoke(null, new object[] { id });
            if (column == null || net == null) return;
            toggle.Invoke(column, new[] { net });
        }
    }
}
