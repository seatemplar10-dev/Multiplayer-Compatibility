using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Real Ruins by mr.teterew (Woolstrand), Steam 1552146295</summary>
    /// <remarks>
    /// FIXES row 304 (29 Oct 2026, caravan Camp desync, host Player.log 21:55:42 "Skipping ruins gerenation due to low
    /// blueprints count", James reported the desync 2 s later).
    /// Real Ruins swaps the vanilla ruins GenStep in MapCommonBase for <c>GenStep_ScatterRealRuins</c>. That step, the medium and
    /// large ruins steps, the two incidents and the quest all read blueprint files from the per-PC folder
    /// <c>&lt;SaveData&gt;\RealRuins</c> (<c>SnapshotStoreManager.GetSnapshotsFolderPath</c>). The folder is different on every PC (the mod
    /// downloads into it at startup, writes "local-*.bp" files on save, and the cached count is only recomputed when it changes), so:
    /// <list type="bullet">
    /// <item><c>GenStep_ScatterRealRuins.Generate</c> returns early while <c>StoredSnapshotsCount() &lt; 10</c>. One PC with a full folder
    /// scatters ruins, one with an empty folder does not -> two different camp maps.</item>
    /// <item>With 10 or more files every PC would pick its own random file (<c>DoGetRandomFilenameFromRootFolder</c>: Directory.GetFiles
    /// order, Rand.Range over its own file count) -> different ruins even if both folders are full.</item>
    /// <item><c>CanFireMediumEvent</c> (more than 30 files) / <c>CanFireLargeEvent</c> (more than 250) gate the two incidents; the quest
    /// <c>RealRuins_AbandonedBase</c> picks its blueprint with <c>BlueprintFinder</c> at generation time.</item>
    /// </list>
    /// In MP this module keeps every one of those paths off, on every PC, whatever is in the folder:
    /// <list type="bullet">
    /// <item><c>StoredSnapshotsCount</c> is 0, the two <c>CanFire*Event</c> are false, <c>RandomSnapshotFilename</c> is null,
    /// <c>BlueprintFinder.FindRandomBlueprintWithParameters</c> finds nothing, and the three <c>BlueprintLoader</c> entry points find
    /// nothing (so a stored absolute path in a save, from a ruined-base world object, loads nothing either).</item>
    /// <item><c>GenStep_ScatterRealRuins.Generate</c> is replaced: it keeps the vanilla-ruins head of the original (when the setting
    /// <c>preserveStandardRuins</c> is on) and then stops, which is what the original does on a host with an empty folder. This does
    /// not rely on the small <c>StoredSnapshotsCount</c> method staying un-inlined into <c>Generate</c>.</item>
    /// <item><c>GenStep_ScatterPOIRuins.Generate</c> (world "points of interest" built from blueprint files at world creation) is skipped,
    /// as with no blueprint it would throw on the first <c>blueprint.width</c>.</item>
    /// <item><c>QuestNode_FindBlueprint.TestRunInt</c> fails, so the quest is not offered.</item>
    /// </list>
    /// Single player is untouched. Each GenStep seeds its own Rand (SeedPart), so skipping one does not move the others.
    /// Real Ruins may be loaded from the mod root and from the 1.6 folder; every loaded assembly that has the type is patched.
    /// </remarks>
    [MpCompatFor("Woolstrand.RealRuins")]
    internal class RealRuinsPerPcFiles
    {
        private const string ns = "RealRuins.";
        private static bool announcedMapGen;

        public RealRuinsPerPcFiles(ModContentPack mod)
        {
            if (LabOff.Row(304)) { RedirectFactionSelectorRng(mod); return; } // row 304 off keeps row 60 on
            var assemblies = mod.assemblies.loadedAssemblies
                .Where(a => a.GetType(ns + "SnapshotStoreManager", false) != null)
                .ToList();
            if (assemblies.Count == 0)
                throw new TypeLoadException("Real Ruins: RealRuins.SnapshotStoreManager not found in the mod's assemblies");

            // The core gate. Missing = the module is useless, so this one throws.
            if (Gate(assemblies, "SnapshotStoreManager", "StoredSnapshotsCount", nameof(PreCount)) == 0)
                throw new MissingMethodException(ns + "SnapshotStoreManager", "StoredSnapshotsCount");

            // The other per-PC file readers. A missing one is logged and left off, the rest still apply.
            Gate(assemblies, "SnapshotStoreManager", "CanFireMediumEvent", nameof(PreFalse));
            Gate(assemblies, "SnapshotStoreManager", "CanFireLargeEvent", nameof(PreFalse));
            Gate(assemblies, "SnapshotStoreManager", "RandomSnapshotFilename", nameof(PreNullString));
            Gate(assemblies, "BlueprintFinder", "FindRandomBlueprintWithParameters", nameof(PreFindBlueprint));
            Gate(assemblies, "BlueprintLoader", "CanLoadBlueprintAtPath", nameof(PreFalse));
            Gate(assemblies, "BlueprintLoader", "LoadWholeBlueprintAtPath", nameof(PreNullObject));
            Gate(assemblies, "BlueprintLoader", "LoadRandomBlueprintPartAtPath", nameof(PreNullObject));
            Gate(assemblies, "GenStep_ScatterRealRuins", "Generate", nameof(PreScatterRealRuins));
            // FIELD1w (S4-11): RealRuins 1.7 patches GenStep_ScatterRuinsSimple.ScatterAt based on unsynced per-PC
            // preserveStandardRuins setting. Force it to always allow vanilla ScatterRuinsSimple deterministically in MP.
            PatchVanillaRuinsScatterGate(assemblies);
            // Older build: GenStep_ScatterPOIRuins declares Generate. Newer build: it inherits GenStep_RealRuinsSite.Generate (Large / Medium
            // ruins share it), so that one is patched and the prefix skips only instances of the POI class.
            if (GatePoi(assemblies) == 0)
                Gate(assemblies, "GenStep_ScatterPOIRuins", "Generate", nameof(PreSkipGenStep));
            Gate(assemblies, "QuestNode_FindBlueprint", "TestRunInt", nameof(PreQuestTestRun));

            RedirectFactionSelectorRng(mod);
        }

        /// <summary>
        /// FIXES row 60. <c>FactionSelector.GetRandomFaction</c> (global namespace, 1.6 assembly) picks the raid faction for
        /// <c>RuinedBaseComp.TriggerRaid</c>, called from the world object CompTick, with <c>rng.NextDouble()</c> on a static
        /// unseeded <see cref="System.Random"/>: a different faction on every PC. In MP the field read now yields
        /// <see cref="PatchingUtilities.RandRedirector"/>, so the draw comes from the synced Verse.Rand. Single player keeps its rng.
        /// </summary>
        private static void RedirectFactionSelectorRng(ModContentPack mod)
        {
            var patched = 0;
            foreach (var asm in mod.assemblies.loadedAssemblies)
            {
                var type = asm.GetType("FactionSelector", false);
                var method = type == null ? null : AccessTools.DeclaredMethod(type, "GetRandomFaction");
                if (method == null) continue;

                try
                {
                    MpCompat.harmony.Patch(method, transpiler: new HarmonyMethod(typeof(RealRuinsPerPcFiles), nameof(FactionSelectorRngTranspiler)));
                    patched++;
                }
                catch (Exception e)
                {
                    Log.Error($"MPCompat :: Real Ruins: could not patch FactionSelector.GetRandomFaction in {asm.GetName().Name}: {e}");
                }
            }

            if (patched == 0)
                Log.Warning("MPCompat :: Real Ruins: FactionSelector.GetRandomFaction not found, its System.Random stays unsynced");
        }

        private static IEnumerable<CodeInstruction> FactionSelectorRngTranspiler(IEnumerable<CodeInstruction> instr, MethodBase original)
        {
            var replaced = 0;
            foreach (var ci in instr)
            {
                yield return ci;

                if (ci.opcode == OpCodes.Ldsfld && ci.operand is FieldInfo field &&
                    field.FieldType == typeof(System.Random) && field.DeclaringType == original.DeclaringType)
                {
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(RealRuinsPerPcFiles), nameof(SyncedRngInMp)));
                    replaced++;
                }
            }

            if (replaced != 1)
                Log.Error($"MPCompat :: Real Ruins: expected 1 System.Random field read in {original.FullDescription()}, patched {replaced}");
        }

        private static System.Random SyncedRngInMp(System.Random original)
            => MP.IsInMultiplayer ? PatchingUtilities.RandRedirector.Instance : original;

        private static int Gate(List<Assembly> assemblies, string typeName, string methodName, string prefixName)
        {
            var count = 0;
            foreach (var asm in assemblies)
            {
                var type = asm.GetType(ns + typeName, false);
                var method = type == null ? null : AccessTools.DeclaredMethod(type, methodName);
                if (method == null) continue;

                try
                {
                    MpCompat.harmony.Patch(method, prefix: new HarmonyMethod(typeof(RealRuinsPerPcFiles), prefixName));
                    count++;
                }
                catch (Exception e)
                {
                    // e.g. an older Real Ruins assembly in the mod root with other parameter names: skip that copy only
                    Log.Warning($"MPCompat :: Real Ruins: could not patch {asm.GetName().Name}.{typeName}:{methodName} ({e.GetType().Name}: {e.Message})");
                }
            }

            if (count == 0)
                Log.Warning($"MPCompat :: Real Ruins: {ns}{typeName}:{methodName} not found in any loaded assembly, this gate is off");
            return count;
        }

        private static bool PreCount(ref int __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = 0;
            return false;
        }

        // CanFireMediumEvent, CanFireLargeEvent, BlueprintLoader.CanLoadBlueprintAtPath
        private static bool PreFalse(ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = false;
            return false;
        }

        private static bool PreNullString(ref string __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = null;
            return false;
        }

        // BlueprintLoader.LoadWholeBlueprintAtPath, LoadRandomBlueprintPartAtPath: return type is the internal Blueprint class
        private static bool PreNullObject(ref object __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = null;
            return false;
        }

        // static Blueprint FindRandomBlueprintWithParameters(out string filename, int minArea, float minDensity, int minCost, int maxAttemptsCount, bool removeNonQualified)
        private static bool PreFindBlueprint(ref string filename, ref object __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            filename = null;
            __result = null;
            return false;
        }

        // FIELD1w (S4-11): In RealRuins 1.7, vanilla GenStep_ScatterRuinsSimple runs via its own GenStep (gated by
        // RealRuins+GenStep_ScatterRuinsSimple_ScatterAt_Patch on unsynced per-PC preserveStandardRuins). We force that
        // patch to return true in MP (so vanilla ruins always scatter deterministically across peers) and do NOT invoke
        // a duplicate GenStep_ScatterRuinsSimple here.
        private static void PatchVanillaRuinsScatterGate(List<Assembly> assemblies)
        {
            foreach (var asm in assemblies)
            {
                var outer = asm.GetType(ns + "RealRuins", false);
                var nested = outer?.GetNestedType("GenStep_ScatterRuinsSimple_ScatterAt_Patch", BindingFlags.Public | BindingFlags.NonPublic);
                var pre = nested == null ? null : AccessTools.DeclaredMethod(nested, "Prefix");
                if (pre == null) continue;
                try
                {
                    MpCompat.harmony.Patch(pre, prefix: new HarmonyMethod(typeof(RealRuinsPerPcFiles), nameof(PreAllowVanillaRuinsScatter)) { priority = Priority.First });
                    Log.Message($"MPCompat :: Real Ruins: deterministic vanilla ScatterRuinsSimple gate active in {asm.GetName().Name} (S4-11).");
                }
                catch (Exception e)
                {
                    Log.Warning($"MPCompat :: Real Ruins: could not patch GenStep_ScatterRuinsSimple_ScatterAt_Patch in {asm.GetName().Name}: {e.Message}");
                }
            }
        }

        private static bool PreAllowVanillaRuinsScatter(ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = true;
            return false;
        }

        private static bool PreScatterRealRuins(GenStep __instance, Map map, GenStepParams parms)
        {
            if (!MP.IsInMultiplayer) return true;

            if (!announcedMapGen)
            {
                announcedMapGen = true;
                Log.Message("MPCompat :: Real Ruins: ruin scattering is off in multiplayer (its blueprint folder is different on every PC); vanilla ScatterRuinsSimple runs deterministically.");
            }
            return false;
        }

        private static bool PreSkipGenStep() => !MP.IsInMultiplayer;

        private static int GatePoi(List<Assembly> assemblies)
        {
            var count = 0;
            foreach (var asm in assemblies)
            {
                var poi = asm.GetType(ns + "GenStep_ScatterPOIRuins", false);
                var site = asm.GetType(ns + "GenStep_RealRuinsSite", false);
                if (poi == null || site == null || AccessTools.DeclaredMethod(poi, "Generate") != null)
                    continue;
                var method = AccessTools.DeclaredMethod(site, "Generate", [typeof(Map), typeof(GenStepParams)]);
                if (method == null)
                    continue;
                try
                {
                    MpCompat.harmony.Patch(method, prefix: new HarmonyMethod(typeof(RealRuinsPerPcFiles), nameof(PreSkipPoiSite)));
                    count++;
                    Log.Message($"MPCompat :: Real Ruins: GenStep_ScatterPOIRuins gate registered on inherited {site.Name}.Generate in {asm.GetName().Name}.");
                }
                catch (Exception e)
                {
                    Log.Warning($"MPCompat :: Real Ruins: could not patch {asm.GetName().Name}.{site.Name}:Generate ({e.GetType().Name}: {e.Message})");
                }
            }

            return count;
        }

        private static bool PreSkipPoiSite(GenStep __instance)
            => !MP.IsInMultiplayer || __instance.GetType().Name != "GenStep_ScatterPOIRuins";

        private static bool PreQuestTestRun(ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = false;
            return false;
        }
    }
}
