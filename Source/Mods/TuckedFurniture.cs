using System;
using System.Collections.Concurrent;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Tucked Furniture by Keno</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3808739466"/>
    [MpCompatFor("Keno.TuckedFurniture")]
    public class TuckedFurniture
    {
        // New-mods check (29 Oct): a building's shrink/offset values feed the mod's PathGrid.CalculatedCostAt postfix (sim),
        // and every gizmo that changes them is a plain lambda or instance method, so a click ran on one PC only.
        // Lambdas 1-26 = shrink / offset / altitude steps, 27 = "untuck when used" (writes the mod settings; synced so both
        // PCs flip together, since those settings also feed path cost). Lambda 0 (show/hide the adjust gizmos) is a local
        // UI flag. Copy fills a static local clipboard and stays local; paste sends the copied values.
        // The mirror button passes method groups (not lambdas), so the six mirror / toggle methods are registered by name;
        // MirrorOffsets is also called from sim code (gravship placement), which still runs it directly.
        // Both PCs must still run the same Tucked Furniture mod settings (zero-path-cost offsets, keep path cost in use).
        // Multiplayer's join check compares the config files, so the PCs start equal (unless a joiner clicks "Connect anyway"); a mid-session change in the settings window
        // (also reachable from the dev-only OpenSettings gizmo, which opens the same Dialog_ModSettings) would split them. So
        // TuckedFurnitureMod.DoSettingsWindowContents shows a note instead of the controls while Multiplayer runs (same idiom as
        // CleaningAreaRelaunched remarks (2)). Locked: MaximumOffsets, ZeroPathCostOffsets, the untuck defaults (sittable / bed),
        // KeepPathCostWhileUntuckedInUse, AllowNonMinifiableBuildings. The per-def untuck override list is written only by synced lambda 27.
        // The window's close still calls WriteSettings: it rewrites the unchanged values, harmless.
        private static Type compType;
        private static FieldInfo copiedSettingsField;
        private static Type clipboardType;
        private static MethodInfo pasteMethod;

        public TuckedFurniture(ModContentPack mod)
        {
            // lab switch row 295 (wave 3, 17 Nov): off = old behaviour
            if (LabOff.Row(295)) return;
            compType = AccessTools.TypeByName("TuckedFurniture.CompTuckedFurniture");
            var adjusterType = AccessTools.TypeByName("TuckedFurniture.FurnitureAdjuster");
            clipboardType = AccessTools.Inner(adjusterType, "FurnitureAdjustmentClipboard");
            copiedSettingsField = AccessTools.Field(adjusterType, "CopiedSettings");
            pasteMethod = AccessTools.Method(compType, "PasteSettings");

            var lambdas = new int[27];
            for (var i = 0; i < lambdas.Length; i++)
                lambdas[i] = i + 1;
            MpCompat.RegisterLambdaMethod(compType, "CompGetGizmosExtra", lambdas);
            MP.RegisterSyncMethod(compType, "ResetToDefault");
            MP.RegisterSyncMethod(compType, "ResetSavedRotationOffsets");
            MP.RegisterSyncMethod(compType, "MirrorEastWestOffset");
            MP.RegisterSyncMethod(compType, "MirrorSouthNorthOffset");
            MP.RegisterSyncMethod(compType, "MirrorOffsets");
            MP.RegisterSyncMethod(compType, "ToggleGraphicMirrors");
            MP.RegisterSyncMethod(compType, "ToggleGraphicEastWest");
            MP.RegisterSyncMethod(compType, "ToggleGraphicSouthNorth");

            MP.RegisterSyncMethod(typeof(TuckedFurniture), nameof(SyncedPaste));
            MpCompat.harmony.Patch(pasteMethod, prefix: new HarmonyMethod(typeof(TuckedFurniture), nameof(PrePasteSettings)));

            var modType = AccessTools.TypeByName("TuckedFurniture.TuckedFurnitureMod");
            var settingsWindow = modType == null ? null : AccessTools.DeclaredMethod(modType, "DoSettingsWindowContents", new[] { typeof(Rect) });
            if (settingsWindow == null)
                Log.Warning("MPCompat :: Tucked Furniture: TuckedFurnitureMod.DoSettingsWindowContents not found, the settings are not locked in Multiplayer");
            else
                MpCompat.harmony.Patch(settingsWindow, prefix: new HarmonyMethod(typeof(TuckedFurniture), nameof(PreDoSettingsWindowContents)));

            // FIELD1w TPS: memoize pure ThingDef check DubsBadHygieneCompatibility.IsBathroomFurniture (~9.2 ms saved).
            var dbhType = AccessTools.TypeByName("TuckedFurniture.DubsBadHygieneCompatibility");
            var mIsBathroom = dbhType == null ? null : AccessTools.DeclaredMethod(dbhType, "IsBathroomFurniture", new[] { typeof(ThingDef) });
            if (mIsBathroom != null)
            {
                MpCompat.harmony.Patch(mIsBathroom,
                    prefix: new HarmonyMethod(typeof(TuckedFurniture), nameof(PreIsBathroomFurniture)) { priority = Priority.First },
                    postfix: new HarmonyMethod(typeof(TuckedFurniture), nameof(PostIsBathroomFurniture)) { priority = Priority.Last });
                var mApply = AccessTools.DeclaredMethod(dbhType, "Apply");
                if (mApply != null)
                    MpCompat.harmony.Patch(mApply, postfix: new HarmonyMethod(typeof(TuckedFurniture), nameof(PostDbhApply)));
                Log.Message("[MPCompat - FIELD1w TPS] TuckedFurniture: DubsBadHygieneCompatibility.IsBathroomFurniture memoized.");
            }
        }

        private static readonly ConcurrentDictionary<ThingDef, bool> bathroomFurnitureCache = new ConcurrentDictionary<ThingDef, bool>();

        private static bool PreIsBathroomFurniture(ThingDef def, ref bool __result, out bool __state)
        {
            if (def == null) { __result = false; __state = false; return false; }
            if (bathroomFurnitureCache.TryGetValue(def, out bool cached))
            {
                __result = cached;
                __state = false;
                return false;
            }
            __state = true;
            return true;
        }

        private static void PostIsBathroomFurniture(ThingDef def, bool __result, bool __state)
        {
            if (__state && def != null)
                bathroomFurnitureCache.TryAdd(def, __result);
        }

        private static void PostDbhApply() => bathroomFurnitureCache.Clear();

        // The mod's settings (path-cost thresholds, max offsets, untuck defaults, non-minifiable) feed the simulation and are per PC.
        // Locked while Multiplayer runs. Does not touch the synced "untuck when used" lambda, which writes the per-def overrides.
        private static bool PreDoSettingsWindowContents(Rect inRect)
        {
            if (!MP.IsInMultiplayer)
                return true;

            Widgets.Label(inRect, "Multiplayer: these settings feed the simulation. Change them in single player, then restart the session with the same config on every PC.");
            return false;
        }

        // Local click: read this PC's clipboard and send its values; the synced call then pastes on every PC.
        private static bool PrePasteSettings(ThingComp __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;

            var boxed = copiedSettingsField.GetValue(null);
            if (boxed == null)
                return false;

            var values = new float[5];
            var mirror = new bool[2];
            var offsets = new float[12];
            var hasOffsets = new bool[4];
            values[0] = (float)Field("HorizontalShrink").GetValue(boxed);
            values[1] = (float)Field("VerticalShrink").GetValue(boxed);
            values[2] = (float)Field("HorizontalOffset").GetValue(boxed);
            values[3] = (float)Field("VerticalOffset").GetValue(boxed);
            values[4] = (float)Field("AltitudeOffset").GetValue(boxed);
            mirror[0] = (bool)Field("MirrorGraphicEastWest").GetValue(boxed);
            mirror[1] = (bool)Field("MirrorGraphicSouthNorth").GetValue(boxed);
            var names = new[] { "NorthOffsets", "EastOffsets", "SouthOffsets", "WestOffsets" };
            for (var i = 0; i < names.Length; i++)
            {
                var rot = Field(names[i]).GetValue(boxed);
                if (rot == null) continue;
                hasOffsets[i] = true;
                offsets[i * 3] = Traverse.Create(rot).Field<float>("Horizontal").Value;
                offsets[i * 3 + 1] = Traverse.Create(rot).Field<float>("Vertical").Value;
                offsets[i * 3 + 2] = Traverse.Create(rot).Field<float>("Altitude").Value;
            }

            SyncedPaste(__instance, values, mirror, offsets, hasOffsets);
            return false;
        }

        private static void SyncedPaste(ThingComp comp, float[] values, bool[] mirror, float[] offsets, bool[] hasOffsets)
        {
            if (comp == null || values?.Length != 5 || mirror?.Length != 2 || offsets?.Length != 12 || hasOffsets?.Length != 4)
                return;

            var clipboard = Activator.CreateInstance(clipboardType);
            Field("HorizontalShrink").SetValue(clipboard, values[0]);
            Field("VerticalShrink").SetValue(clipboard, values[1]);
            Field("HorizontalOffset").SetValue(clipboard, values[2]);
            Field("VerticalOffset").SetValue(clipboard, values[3]);
            Field("AltitudeOffset").SetValue(clipboard, values[4]);
            Field("MirrorGraphicEastWest").SetValue(clipboard, mirror[0]);
            Field("MirrorGraphicSouthNorth").SetValue(clipboard, mirror[1]);
            var names = new[] { "NorthOffsets", "EastOffsets", "SouthOffsets", "WestOffsets" };
            var rotType = Field(names[0]).FieldType;
            for (var i = 0; i < names.Length; i++)
            {
                if (!hasOffsets[i]) continue;
                var rot = Activator.CreateInstance(rotType, offsets[i * 3], offsets[i * 3 + 1], offsets[i * 3 + 2]);
                Field(names[i]).SetValue(clipboard, rot);
            }

            // Paste through the mod's own method (snapping, clamping, path-cost refresh), then give each PC its own
            // clipboard back.
            var previous = copiedSettingsField.GetValue(null);
            copiedSettingsField.SetValue(null, clipboard);
            try
            {
                pasteMethod.Invoke(comp, null);
            }
            finally
            {
                copiedSettingsField.SetValue(null, previous);
            }
        }

        private static FieldInfo Field(string name) => AccessTools.Field(clipboardType, name);
    }
}
