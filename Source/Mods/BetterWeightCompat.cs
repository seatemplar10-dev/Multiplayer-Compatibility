using System;
using System.Collections.Generic;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>BetterWeight by ArchieV (B19: startup null-guards, MP settings lock, UI-hover Mass restore)</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=2221387317"/>
    [MpCompatFor("archiev.betterweight")]
    internal class BetterWeightCompat
    {
        private const string LogPrefix = "[MPCompat - BetterWeight] ";
        private const string LockedBanner = "BetterWeight settings are locked during Multiplayer to prevent mass desyncs. Edit them from the Main Menu.";
        private static long lastRejectTicks = -2000;

        private struct MassSnapshot
        {
            public StatModifier mod;
            public float value;
        }

        public BetterWeightCompat(ModContentPack mod)
        {
            try
            {
                var bwType = AccessTools.TypeByName("ArchieVBetterWeight.BetterWeight");
                if (bwType == null)
                {
                    Log.Warning(LogPrefix + "ArchieVBetterWeight.BetterWeight not found; guards skipped.");
                    return;
                }

                var me = typeof(BetterWeightCompat);
                var h = MpCompat.harmony;
                int patched = 0;

                // 1) Null-guard SetMassValueTo and PatchMass (prevents startup NRE on buildings with null statBases or null stat entries).
                var setMass = AccessTools.DeclaredMethod(bwType, "SetMassValueTo", new[] { typeof(ThingDef), typeof(float) });
                if (setMass != null)
                {
                    h.Patch(setMass, prefix: new HarmonyMethod(me, nameof(PreSetMassValueTo)));
                    patched++;
                }

                var patchMass = AccessTools.DeclaredMethod(bwType, "PatchMass", new[] { typeof(ThingDef) });
                if (patchMass != null)
                {
                    h.Patch(patchMass, prefix: new HarmonyMethod(me, nameof(PrePatchMass)));
                    patched++;
                }

                // 2) Lock mid-session BetterWeight settings mutations in Multiplayer.
                var writeSettings = AccessTools.DeclaredMethod(bwType, "WriteSettings");
                if (writeSettings != null)
                {
                    h.Patch(writeSettings, prefix: new HarmonyMethod(me, nameof(PreWriteSettings)));
                    patched++;
                }

                var calcAll = AccessTools.DeclaredMethod(bwType, "CalculateAllMasses", new[] { typeof(bool) });
                if (calcAll != null)
                {
                    h.Patch(calcAll, prefix: new HarmonyMethod(me, nameof(PreCalculateAllMasses)));
                    patched++;
                }

                var doSettings = AccessTools.DeclaredMethod(bwType, "DoSettingsWindowContents", new[] { typeof(Rect) });
                if (doSettings != null)
                {
                    h.Patch(doSettings, prefix: new HarmonyMethod(me, nameof(PreDoSettingsWindowContents)));
                    patched++;
                }

                // 3) UI-hover Mass desync guard: bracket StatWorker.GetValueUnfinalized with Priority.First snapshot + Priority.Last restore
                //    of the Mass StatModifier ONLY (NEVER patch or skip BetterWeight's own bool prefix).
                var getUnfinalized = AccessTools.DeclaredMethod(typeof(StatWorker), nameof(StatWorker.GetValueUnfinalized), new[] { typeof(StatRequest), typeof(bool) });
                if (getUnfinalized != null)
                {
                    h.Patch(getUnfinalized,
                        prefix: new HarmonyMethod(me, nameof(PreGetValueUnfinalized)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(me, nameof(FinGetValueUnfinalized)) { priority = Priority.Last });
                    patched++;
                }

                Log.Message(LogPrefix + $"Installed {patched}/6 guards (SetMassValueTo/PatchMass null-guard, MP settings lock, StatWorker Mass snapshot/restore).");
            }
            catch (Exception e)
            {
                Log.Error(LogPrefix + "init failed: " + e);
            }
        }

        private static bool PreSetMassValueTo(ThingDef def, float value, ref bool __result)
        {
            if (def == null)
            {
                __result = false;
                return false;
            }
            if (def.statBases == null)
            {
                def.statBases = new List<StatModifier>();
                __result = false;
                return false;
            }
            for (int i = 0; i < def.statBases.Count; i++)
            {
                var statBasis = def.statBases[i];
                if (statBasis?.stat == null) continue;
                if (statBasis.stat == StatDefOf.Mass || statBasis.stat.label == "mass")
                {
                    statBasis.value = value;
                    __result = true;
                    return false;
                }
            }
            __result = false;
            return false;
        }

        private static bool PrePatchMass(ThingDef def)
        {
            if (def == null) return false;
            if (def.statBases == null)
                def.statBases = new List<StatModifier>();
            return true;
        }

        private static bool PreWriteSettings()
        {
            if (!MP.IsInMultiplayer) return true;
            if (Environment.TickCount64 - lastRejectTicks >= 1500)
            {
                lastRejectTicks = Environment.TickCount64;
                Messages.Message(LockedBanner, MessageTypeDefOf.RejectInput, historical: false);
            }
            return false;
        }

        private static bool PreCalculateAllMasses(bool firstLoad)
        {
            if (!firstLoad && MP.IsInMultiplayer)
                return false;
            return true;
        }

        private static bool PreDoSettingsWindowContents(Rect inRect)
        {
            if (!MP.IsInMultiplayer) return true;
            var prevFont = Text.Font;
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(inRect.x, inRect.y + 8f, inRect.width, 80f), LockedBanner);
            Text.Font = prevFont;
            return false;
        }

        // BetterWeight's StatWorker_GetValueUnfinalized_Patch.Prefix mutates req.BuildableDef.statBases' Mass entry in-place
        // on stuffed buildings without restoring it. Snapshot the Mass StatModifier before BetterWeight runs and restore in Finalizer.
        private static void PreGetValueUnfinalized(StatRequest req, out MassSnapshot __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer) return;
            if (req.StuffDef == null || req.Thing == null) return;
            var def = req.Thing.def;
            if (def == null || def.category != ThingCategory.Building || !def.MadeFromStuff) return;
            var statBases = req.BuildableDef?.statBases;
            if (statBases == null) return;

            for (int i = 0; i < statBases.Count; i++)
            {
                var sb = statBases[i];
                if (sb?.stat == null) continue;
                if (sb.stat == StatDefOf.Mass || sb.stat.label == "mass")
                {
                    __state.mod = sb;
                    __state.value = sb.value;
                    return;
                }
            }
        }

        private static void FinGetValueUnfinalized(MassSnapshot __state)
        {
            if (__state.mod != null)
                __state.mod.value = __state.value;
        }
    }
}
