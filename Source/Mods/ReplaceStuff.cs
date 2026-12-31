using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using Verse;
using RimWorld;

namespace Multiplayer.Compat
{
    /// <summary>Replace Stuff by Memegoddess: bridge cancel ignores the selection in Multiplayer (FIXES row 463)</summary>
    /// <remarks>
    /// PlaceBridges.CancelAboveBridges.CancelAbove (run from the Frame.Destroy / Blueprint.DeSpawn patches, in the simulation) destroys
    /// the blueprints and frames above a new bridge with a lambda (&lt;CancelAbove&gt;b__0_0):
    /// if (!t.Destroyed &amp;&amp; !Find.Selector.IsSelected(t)) t.Destroy(Cancel). Selection is per PC, so the blueprint that one PC has
    /// selected survives on that PC only. A transpiler on the lambda replaces the Selector.IsSelected call with a helper that returns
    /// false in Multiplayer, so every PC destroys the same things. Single player keeps the original call.
    /// Status: [unverified] compiled only, not run in game.
    /// </remarks>
    [MpCompatFor("Memegoddess.ReplaceStuff")]
    internal class ReplaceStuff
    {
        private const string LogPrefix = "[MPCompat - Replace Stuff] ";
        private static readonly MethodInfo isSelected = AccessTools.Method(typeof(Selector), nameof(Selector.IsSelected), [typeof(object)]);
        private static AccessTools.FieldRef<Designator, ThingDef> replaceStuffDefField;
        private static FieldInfo bridgesForTerrainField;
        private static FieldInfo allBridgeTerrainsField;
        private static FieldInfo fNewThingIsReplCache, fNewThingThingReplCache;

        public ReplaceStuff(ModContentPack mod)
        {
            if (LabOff.Row(463))
            {
                Log.Message(LogPrefix + "row 463 switched off by the lab, bridge cancel still reads the selection");
            }
            else
            {
                PatchCancelAbove();
            }

            PatchWave2BReplaceStuff();
        }

        private static void PatchWave2BReplaceStuff()
        {
            var me = typeof(ReplaceStuff);

            // 1. Designator_ReplaceStuff SyncWorker for stuffDef
            var desType = AccessTools.TypeByName("Replace_Stuff.Designator_ReplaceStuff");
            if (desType != null && AccessTools.Field(desType, "stuffDef") != null)
            {
                replaceStuffDefField = AccessTools.FieldRefAccess<ThingDef>(desType, "stuffDef");
                MP.RegisterSyncWorker<Designator>(SyncDesignatorReplaceStuff, desType, isImplicit: true, shouldConstruct: true);
            }

            // 2. BridgelikeTerrain.FindBridgeFor deterministic defName ordering in MP
            var bridgeType = AccessTools.TypeByName("Replace_Stuff.PlaceBridges.BridgelikeTerrain");
            if (bridgeType != null)
            {
                bridgesForTerrainField = AccessTools.Field(bridgeType, "bridgesForTerrain");
                allBridgeTerrainsField = AccessTools.Field(bridgeType, "allBridgeTerrains");
                var findBridge = AccessTools.DeclaredMethod(bridgeType, "FindBridgeFor",
                    new[] { typeof(TerrainDef), typeof(TerrainAffordanceDef), typeof(Map) });
                if (bridgesForTerrainField != null && allBridgeTerrainsField != null && findBridge != null)
                    Track2SMF.Patch(findBridge, me, prefix: nameof(PreFindBridgeFor), prefixPriority: Priority.First, label: "ReplaceStuff BridgelikeTerrain.FindBridgeFor");
            }

            // 3. DestroyedBuildings.ExposeData skip Saving-time prune in MP
            var destroyedType = AccessTools.TypeByName("Replace_Stuff.DestroyedRestore.DestroyedBuildings");
            if (destroyedType != null)
                FieldV2SavePruneUtil.PatchSkipSavingPrune(
                    AccessTools.DeclaredMethod(destroyedType, "ExposeData", Type.EmptyTypes),
                    "ReplaceStuff DestroyedBuildings.ExposeData");

            // 4. Clear NewThingReplacement static by-id caches on world/session reset
            var newThingReplType = AccessTools.TypeByName("Replace_Stuff.NewThing.NewThingReplacement");
            if (newThingReplType != null)
            {
                fNewThingIsReplCache = AccessTools.Field(newThingReplType, "_newThingIsReplacementCache");
                fNewThingThingReplCache = AccessTools.Field(newThingReplType, "_newThingThingReplacementCache");
                Track2SMF.RegisterReset(ClearNewThingReplacementCaches);
                var mClearAll = AccessTools.DeclaredMethod(typeof(Verse.Profile.MemoryUtility), nameof(Verse.Profile.MemoryUtility.ClearAllMapsAndWorld));
                if (mClearAll != null)
                    MpCompat.harmony.Patch(mClearAll, postfix: new HarmonyMethod(me, nameof(ClearNewThingReplacementCaches)));
            }
        }

        private static void ClearNewThingReplacementCaches()
        {
            (fNewThingIsReplCache?.GetValue(null) as System.Collections.IDictionary)?.Clear();
            (fNewThingThingReplCache?.GetValue(null) as System.Collections.IDictionary)?.Clear();
        }

        private static void SyncDesignatorReplaceStuff(SyncWorker sync, ref Designator designator)
        {
            if (sync.isWriting)
                sync.Write(replaceStuffDefField(designator));
            else
                replaceStuffDefField(designator) = sync.Read<ThingDef>();
        }

        private static bool PreFindBridgeFor(TerrainDef tDef, TerrainAffordanceDef needed, Map map, ref TerrainDef __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = null;
            if (bridgesForTerrainField?.GetValue(null) is not Dictionary<(TerrainDef, TerrainAffordanceDef), HashSet<TerrainDef>> mapDict
                || allBridgeTerrainsField?.GetValue(null) is not List<TerrainDef> all)
                return true;

            TerrainDef partial = null;
            TerrainDef fallback = null;
            if (mapDict.TryGetValue((tDef, needed), out var allowed))
            {
                var ordered = all.Where(x => x != null && x.IsResearchFinished)
                    .OrderBy(x => x.defName, StringComparer.Ordinal);
                foreach (var item in ordered)
                {
                    if (!allowed.Contains(item)) continue;
                    fallback ??= item;
                    var cost = item.CostList?.FirstOrDefault();
                    if (cost == null || cost.thingDef == null)
                    {
                        __result = item;
                        return false;
                    }
                    int count = map.resourceCounter.GetCount(cost.thingDef);
                    if (count > cost.count * 10)
                    {
                        __result = item;
                        return false;
                    }
                    if (count > 0)
                        partial = item;
                }
            }
            __result = partial ?? fallback;
            return false;
        }

        private static void PatchCancelAbove()
        {
            var type = AccessTools.TypeByName("Replace_Stuff.PlaceBridges.CancelAboveBridges");
            var closure = type == null ? null : AccessTools.Inner(type, "<>c");
            var lambda = closure == null ? null : AccessTools.Method(closure, "<CancelAbove>b__0_0");
            if (lambda == null || isSelected == null)
            {
                Log.Error(LogPrefix + "row 463: CancelAboveBridges.<CancelAbove>b__0_0 not found, the bridge cancel can desync");
                return;
            }
            MpCompat.harmony.Patch(lambda, transpiler: new HarmonyMethod(typeof(ReplaceStuff), nameof(IgnoreSelection)));
            Log.Message(LogPrefix + "row 463: bridge cancel ignores the selection in Multiplayer");
        }

        internal static IEnumerable<CodeInstruction> IgnoreSelection(IEnumerable<CodeInstruction> instr)
        {
            var helper = AccessTools.Method(typeof(ReplaceStuff), nameof(IsSelectedSynced));
            var found = false;
            foreach (var ci in instr)
            {
                if (ci.Calls(isSelected))
                {
                    ci.opcode = System.Reflection.Emit.OpCodes.Call;
                    ci.operand = helper;
                    found = true;
                }
                yield return ci;
            }
            if (!found) Log.Error(LogPrefix + "row 463: Selector.IsSelected call not found in the lambda, the bridge cancel can desync");
        }

        internal static bool IsSelectedSynced(Selector selector, object obj) => !MP.IsInMultiplayer && selector.IsSelected(obj);
    }
}
