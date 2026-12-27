using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Humanoid Alien Races by erdelf</summary>
    /// <see href="https://github.com/RimWorld-CCL-Reborn/AlienRaces"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=839005762"/>
    [MpCompatFor("erdelf.HumanoidAlienRaces")]
    public class AlienRace
    {
        private static Type alienCompType;
        private static MethodInfo overwriteColorChannelMethod;
        private static FieldInfo originPawnField;
        private static FieldInfo addonVariantsField;
        private static FieldInfo addonColorsField;
        private static FieldInfo colorChannelsField;
        private static FieldInfo colorChannelLinksField;
        private static Type colorChannelLinkDataType;
        private static Type colorChannelLinkTargetDataType;
        private static FieldInfo linkOriginalChannelField;
        private static FieldInfo linkTargetsOneField;
        private static FieldInfo linkTargetsTwoField;
        private static FieldInfo linkTargetChannelField;
        private static FieldInfo linkTargetCategoryIndexField;
        private static MethodInfo updateColorsMethod;
        private static FieldInfo fixGenderPostSpawnField;
        private static Type thingDefAlienRaceType;
        private static FieldInfo alienRaceField;
        private static FieldInfo generalSettingsField;
        private static FieldInfo maleGenderProbField;
        private static Type alienInfoType;
        private static FieldInfo infoMaleGenderProbField;

        public AlienRace(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(LatePatch);
        }

        private static void LatePatch()
        {
            PatchOutfitStand();

            alienCompType = AccessTools.TypeByName("AlienRace.AlienPartGenerator+AlienComp");
            if (alienCompType == null) return;

            // HAR 1.2 to 1.6 declare OverwriteColorChannel(string, Color?, Color?); 1.0 and 1.1 have no such method, and no build has a (string, Color, Color) overload.
            // Invoke() boxes a Color for a Color? parameter, so ApplyAlienCompData passes plain Colors.
            overwriteColorChannelMethod = AccessTools.Method(alienCompType, "OverwriteColorChannel", new[] { typeof(string), typeof(Color?), typeof(Color?) });
            if (overwriteColorChannelMethod == null)
            {
                Log.Error("[MPCompat] Humanoid Alien Races: AlienComp.OverwriteColorChannel(string, Color?, Color?) not found, alien colours in the styling dialog stay unsynced");
                return;
            }

            originPawnField             = AccessTools.Field(AccessTools.TypeByName("Multiplayer.Client.Patches.StylingDialog_DummyPawn"), "origPawn");
            addonVariantsField          = AccessTools.Field(alienCompType, "addonVariants");
            addonColorsField            = AccessTools.Field(alienCompType, "addonColors");
            colorChannelsField          = AccessTools.Field(alienCompType, "colorChannels");
            colorChannelLinksField      = AccessTools.Field(alienCompType, "colorChannelLinks");

            colorChannelLinkDataType       = AccessTools.TypeByName("AlienRace.AlienPartGenerator+AlienComp+ColorChannelLinkData");
            colorChannelLinkTargetDataType = AccessTools.TypeByName("AlienRace.AlienPartGenerator+AlienComp+ColorChannelLinkData+ColorChannelLinkTargetData");
            linkOriginalChannelField       = AccessTools.Field(colorChannelLinkDataType, "originalChannel");
            linkTargetsOneField            = AccessTools.Field(colorChannelLinkDataType, "targetsChannelOne");
            linkTargetsTwoField            = AccessTools.Field(colorChannelLinkDataType, "targetsChannelTwo");
            linkTargetChannelField         = AccessTools.Field(colorChannelLinkTargetDataType, "targetChannel");
            linkTargetCategoryIndexField   = AccessTools.Field(colorChannelLinkTargetDataType, "categoryIndex");

            MpCompat.harmony.Patch(
                AccessTools.Constructor(typeof(Dialog_StylingStation), [typeof(Pawn), typeof(Thing)]),
                prefix: new HarmonyMethod(typeof(AlienRace), nameof(StylingStationCtorPrefix)));

            var onAccept = AccessTools.Method(AccessTools.TypeByName("Multiplayer.Client.Patches.StylingDialog_HandleAccept"), "OnAccept");
            MpCompat.harmony.Patch(onAccept,
                prefix: new HarmonyMethod(typeof(AlienRace), nameof(OnAcceptPrefix)),
                postfix: new HarmonyMethod(typeof(AlienRace), nameof(OnAcceptPostfix)));

            // Resolve fixGenderPostSpawn fields so SpawnSetupPostfix resolves gender & name deterministically on all peers
            // (including headless/off-screen peers) instead of inside camera-gated AlienRenderTreePatches.TrySetupGraphIfNeededPrefix.
            fixGenderPostSpawnField = AccessTools.DeclaredField(alienCompType, "fixGenderPostSpawn");
            thingDefAlienRaceType = AccessTools.TypeByName("AlienRace.ThingDef_AlienRace");
            alienRaceField = thingDefAlienRaceType == null ? null : AccessTools.DeclaredField(thingDefAlienRaceType, "alienRace");
            generalSettingsField = alienRaceField == null ? null : AccessTools.DeclaredField(alienRaceField.FieldType, "generalSettings");
            maleGenderProbField = generalSettingsField == null ? null : AccessTools.DeclaredField(generalSettingsField.FieldType, "maleGenderProbability");
            alienInfoType = AccessTools.TypeByName("AlienRace.Info");
            infoMaleGenderProbField = alienInfoType == null ? null : AccessTools.DeclaredField(alienInfoType, "maleGenderProbability");

            // FIXES row 111 (HAR 1.6 decompile, 14 Nov 2026). AlienComp.UpdateColors fills the favorite, ideo and mech colour channels
            // (saved in colorChannels, and Faction.mechColor through AllegianceColor). It is only called from the render tree setup,
            // so a PC that never draws the pawn (the headless arbiter) saves them empty. UpdateColors uses no Rand and only
            // reads the pawn's ideo, faction and favourite colour, and it does nothing until the pawn is spawned or its tree is
            // resolved. So every PC calls it once when the pawn spawns (faction is set by then). Push/pop with a seed from the
            // pawn's thingIDNumber anyway, so no draw can ever reach the synced Rand stream. Only in a multiplayer game.
            updateColorsMethod = AccessTools.DeclaredMethod(alienCompType, "UpdateColors");
            if (updateColorsMethod == null)
                Log.Error("[MPCompat] Humanoid Alien Races: AlienComp.UpdateColors not found, favorite/ideo/mech colours stay per PC");
            if ((updateColorsMethod != null && !LabOff.Row(111)) || fixGenderPostSpawnField != null)
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.SpawnSetup)),
                    postfix: new HarmonyMethod(typeof(AlienRace), nameof(SpawnSetupPostfix)));

            MP.RegisterSyncWorker<AlienCompData>(SyncAlienCompData);
            MP.RegisterSyncMethod(typeof(AlienRace), nameof(SyncAlienData));

        }

        // FIXES row 59: the outfit stand gizmos (race, body type, head type) set these properties from a float menu on the
        // clicking PC only. The setters draw Rand (gender, fallback body/head), rewrite the stand's storage filter and drop
        // held items. Syncing the setters runs them inside the synced command on every PC, with MP's seeded Rand.
        // Calls from spawn (ticking) and from loading are not in the interface, so they still run directly.
        private static void PatchOutfitStand()
        {
            var type = AccessTools.TypeByName("AlienRace.Comp_OutfitStandHAR");
            if (type == null) return;

            foreach (var name in new[] { "Race", "BodyType", "HeadType" })
            {
                var setter = AccessTools.DeclaredPropertySetter(type, name);
                if (setter == null)
                    Log.Error($"[MPCompat] Humanoid Alien Races: Comp_OutfitStandHAR.{name} setter not found, the outfit stand gizmo stays unsynced");
                else
                    MP.RegisterSyncMethod(setter);
            }
        }

        static void SpawnSetupPostfix(Pawn __instance)
        {
            if (!MP.IsInMultiplayer || __instance?.AllComps == null || !__instance.Spawned) return;

            var comp = __instance.AllComps.FirstOrDefault(c => c.GetType() == alienCompType);
            if (comp == null) return;

            if (fixGenderPostSpawnField != null && __instance.story != null
                && thingDefAlienRaceType != null && thingDefAlienRaceType.IsInstanceOfType(__instance.def)
                && (bool)fixGenderPostSpawnField.GetValue(comp))
            {
                Rand.PushState(Gen.HashCombineInt(__instance.thingIDNumber, 1114113));
                try
                {
                    float? maleProb = null;
                    if (alienInfoType != null && infoMaleGenderProbField != null && __instance.kindDef?.modExtensions != null)
                    {
                        for (int i = 0; i < __instance.kindDef.modExtensions.Count; i++)
                        {
                            var ext = __instance.kindDef.modExtensions[i];
                            if (ext != null && alienInfoType.IsInstanceOfType(ext))
                            {
                                maleProb = (float)infoMaleGenderProbField.GetValue(ext);
                                break;
                            }
                        }
                    }
                    if (!maleProb.HasValue && alienRaceField != null && generalSettingsField != null && maleGenderProbField != null)
                    {
                        var alienRaceObj = alienRaceField.GetValue(__instance.def);
                        var genSettingsObj = alienRaceObj == null ? null : generalSettingsField.GetValue(alienRaceObj);
                        if (genSettingsObj != null)
                            maleProb = (float)maleGenderProbField.GetValue(genSettingsObj);
                    }
                    if (maleProb.HasValue)
                    {
                        Gender gender = !(Rand.Value >= maleProb.Value) ? Gender.Male : Gender.Female;
                        if (__instance.gender != gender)
                        {
                            __instance.gender = gender;
                            __instance.Name = PawnBioAndNameGenerator.GeneratePawnName(__instance);
                        }
                    }
                    fixGenderPostSpawnField.SetValue(comp, false);
                }
                catch (Exception e)
                {
                    Log.Warning($"[MPCompat] Humanoid Alien Races: fixGenderPostSpawn failed for {__instance}: {e.InnerException ?? e}");
                }
                finally
                {
                    Rand.PopState();
                }
            }

            if (updateColorsMethod != null && !LabOff.Row(111))
            {
                Rand.PushState(Gen.HashCombineInt(__instance.thingIDNumber, 1114112));
                try { updateColorsMethod.Invoke(comp, null); }
                catch (Exception e) { Log.Warning($"[MPCompat] Humanoid Alien Races: UpdateColors failed for {__instance}: {e.InnerException ?? e}"); }
                finally { Rand.PopState(); }
            }
        }

        static void StylingStationCtorPrefix(Pawn pawn)
        {
            if (pawn.AllComps != null && pawn.AllComps.Any(c => c.GetType() == alienCompType)) return;
            pawn.InitializeComps();

            var dummyComp = pawn.AllComps?.FirstOrDefault(c => c.GetType() == alienCompType);
            if (dummyComp == null) return;

            if (originPawnField?.GetValue(pawn) is Pawn originPawn)
            {
                var origComp = originPawn.AllComps?.FirstOrDefault(c => c.GetType() == alienCompType);
                if (origComp != null)
                    // Directly copy fields — CopyAlienData returns early if renderTree unresolved on dummy pawn
                    DirectCopyAlienComp(origComp, dummyComp);
            }
        }

        static void DirectCopyAlienComp(object src, object dst)
        {
            // Set colorChannels field directly to bypass lazy-init random generation
            var srcChannels = (IDictionary)colorChannelsField.GetValue(src);
            if (srcChannels != null)
            {
                var dstChannels = (IDictionary)Activator.CreateInstance(colorChannelsField.FieldType);
                foreach (DictionaryEntry entry in srcChannels)
                {
                    var t = entry.Value;
                    var f = (Color)t.GetType().GetField("first").GetValue(t);
                    var s = (Color)t.GetType().GetField("second").GetValue(t);
                    dstChannels[entry.Key] = Activator.CreateInstance(t.GetType(), f, s);
                }
                colorChannelsField.SetValue(dst, dstChannels);
            }

            // Copy addonVariants
            var variants = addonVariantsField.GetValue(src) as IEnumerable<int>;
            addonVariantsField.SetValue(dst, variants?.ToList() ?? new List<int>());

            // Copy addonColors
            var srcColors = addonColorsField.GetValue(src) as IEnumerable;
            if (srcColors != null)
            {
                var dstColors = (IList)Activator.CreateInstance(addonColorsField.FieldType);
                foreach (var item in srcColors)
                {
                    var f = (Color?)item.GetType().GetField("first").GetValue(item);
                    var s = (Color?)item.GetType().GetField("second").GetValue(item);
                    dstColors.Add(CreateNullableColorTuple(f, s));
                }
                addonColorsField.SetValue(dst, dstColors);
            }
        }

        // Captured before dialog closes
        private static (Pawn origPawn, AlienCompData data)? pendingAlienSync;

        static void OnAcceptPrefix()
        {
            pendingAlienSync = null;
            var dialog = Find.WindowStack.WindowOfType<Dialog_StylingStation>();
            if (dialog?.pawn == null) return;

            var dummyComp = dialog.pawn.AllComps?.FirstOrDefault(c => c.GetType() == alienCompType);
            if (dummyComp == null) return;

            if (originPawnField?.GetValue(dialog.pawn) is not Pawn origPawn) return;

            pendingAlienSync = (origPawn, SnapshotAlienComp(dummyComp));
        }

        static void OnAcceptPostfix()
        {
            if (pendingAlienSync is var (origPawn, data))
                SyncAlienData(origPawn, data);
            pendingAlienSync = null;
        }

        static void SyncAlienData(Pawn pawn, AlienCompData data)
        {
            ApplyAlienCompData(pawn, data);
        }

        static void ApplyAlienCompData(Pawn pawn, AlienCompData data)
        {
            var comp = pawn.AllComps?.FirstOrDefault(c => c.GetType() == alienCompType);
            if (comp == null) return;

            foreach (var kv in data.colorChannels)
                overwriteColorChannelMethod.Invoke(comp, [kv.Key, kv.Value.Item1, kv.Value.Item2]);

            addonVariantsField.SetValue(comp, data.addonVariants);

            var addonColorsList = (IList)Activator.CreateInstance(addonColorsField.FieldType);
            foreach (var (f, s) in data.addonColors)
                addonColorsList.Add(CreateNullableColorTuple(f, s));
            addonColorsField.SetValue(comp, addonColorsList);

            var links = (IDictionary)Activator.CreateInstance(colorChannelLinksField.FieldType);
            foreach (var kv in data.colorChannelLinks)
            {
                var linkData = Activator.CreateInstance(colorChannelLinkDataType);
                linkOriginalChannelField.SetValue(linkData, kv.Key);
                // targetsChannelOne/Two are HashSet<ColorChannelLinkTargetData>, which is not a non-generic ICollection: keep them as object
                var t1 = linkTargetsOneField.GetValue(linkData);
                var t2 = linkTargetsTwoField.GetValue(linkData);
                foreach (var (ch, idx) in kv.Value.targetsOne) AddToCollection(t1, ch, idx);
                foreach (var (ch, idx) in kv.Value.targetsTwo) AddToCollection(t2, ch, idx);
                links[kv.Key] = linkData;
            }
            colorChannelLinksField.SetValue(comp, links);

            pawn.Drawer?.renderer?.SetAllGraphicsDirty();
        }

        static void AddToCollection(object col, string channel, int categoryIndex)
        {
            var item = Activator.CreateInstance(colorChannelLinkTargetDataType);
            linkTargetChannelField.SetValue(item, channel);
            linkTargetCategoryIndexField.SetValue(item, categoryIndex);
            col.GetType().GetMethod("Add").Invoke(col, [item]);
        }

        static object CreateNullableColorTuple(Color? first, Color? second)
        {
            var tupleType = addonColorsField.FieldType.GetGenericArguments()[0];
            return Activator.CreateInstance(tupleType, first, second);
        }

        static AlienCompData SnapshotAlienComp(object comp)
        {
            var data = new AlienCompData();

            var channels = (IDictionary)colorChannelsField.GetValue(comp);
            if (channels != null)
                foreach (DictionaryEntry entry in channels)
                {
                    var t = entry.Value;
                    var f = (Color)t.GetType().GetField("first").GetValue(t);
                    var s = (Color)t.GetType().GetField("second").GetValue(t);
                    data.colorChannels[(string)entry.Key] = (f, s);
                }

            data.addonVariants = (addonVariantsField.GetValue(comp) as IEnumerable<int>)?.ToList() ?? new List<int>();

            var addonColors = addonColorsField.GetValue(comp) as IEnumerable;
            if (addonColors != null)
                foreach (var item in addonColors)
                {
                    var f = (Color?)item.GetType().GetField("first").GetValue(item);
                    var s = (Color?)item.GetType().GetField("second").GetValue(item);
                    data.addonColors.Add((f, s));
                }

            var links = (IDictionary)colorChannelLinksField.GetValue(comp);
            if (links != null)
                foreach (DictionaryEntry entry in links)
                {
                    var ld = new AlienCompData.LinkData();
                    foreach (var t in (IEnumerable)linkTargetsOneField.GetValue(entry.Value))
                        ld.targetsOne.Add(((string)linkTargetChannelField.GetValue(t), (int)linkTargetCategoryIndexField.GetValue(t)));
                    foreach (var t in (IEnumerable)linkTargetsTwoField.GetValue(entry.Value))
                        ld.targetsTwo.Add(((string)linkTargetChannelField.GetValue(t), (int)linkTargetCategoryIndexField.GetValue(t)));
                    data.colorChannelLinks[(string)entry.Key] = ld;
                }

            return data;
        }

        static void SyncAlienCompData(SyncWorker sync, ref AlienCompData data)
        {
            if (sync.isWriting)
            {
                // colorChannels
                sync.Write(data.colorChannels.Count);
                foreach (var kv in data.colorChannels)
                {
                    sync.Write(kv.Key);
                    sync.Write(kv.Value.Item1);
                    sync.Write(kv.Value.Item2);
                }
                // addonVariants
                sync.Write(data.addonVariants.Count);
                foreach (var v in data.addonVariants)
                    sync.Write(v);
                // addonColors
                sync.Write(data.addonColors.Count);
                foreach (var (f, s) in data.addonColors)
                {
                    sync.Write(f.HasValue);
                    if (f.HasValue) sync.Write(f.Value);
                    sync.Write(s.HasValue);
                    if (s.HasValue) sync.Write(s.Value);
                }
                // colorChannelLinks
                sync.Write(data.colorChannelLinks.Count);
                foreach (var kv in data.colorChannelLinks)
                {
                    sync.Write(kv.Key);
                    WriteTargets(sync, kv.Value.targetsOne);
                    WriteTargets(sync, kv.Value.targetsTwo);
                }
            }
            else
            {
                data = new AlienCompData();
                // colorChannels
                int count = sync.Read<int>();
                for (int i = 0; i < count; i++)
                {
                    var key = sync.Read<string>();
                    var f   = sync.Read<Color>();
                    var s   = sync.Read<Color>();
                    data.colorChannels[key] = (f, s);
                }
                // addonVariants
                count = sync.Read<int>();
                for (int i = 0; i < count; i++)
                    data.addonVariants.Add(sync.Read<int>());
                // addonColors
                count = sync.Read<int>();
                for (int i = 0; i < count; i++)
                {
                    Color? f = sync.Read<bool>() ? sync.Read<Color>() : (Color?)null;
                    Color? s = sync.Read<bool>() ? sync.Read<Color>() : (Color?)null;
                    data.addonColors.Add((f, s));
                }
                // colorChannelLinks
                count = sync.Read<int>();
                for (int i = 0; i < count; i++)
                {
                    var key = sync.Read<string>();
                    var ld  = new AlienCompData.LinkData();
                    ld.targetsOne = ReadTargets(sync);
                    ld.targetsTwo = ReadTargets(sync);
                    data.colorChannelLinks[key] = ld;
                }
            }
        }

        static void WriteTargets(SyncWorker sync, List<(string channel, int categoryIndex)> targets)
        {
            sync.Write(targets.Count);
            foreach (var (ch, idx) in targets)
            {
                sync.Write(ch);
                sync.Write(idx);
            }
        }

        static List<(string channel, int categoryIndex)> ReadTargets(SyncWorker sync)
        {
            var list = new List<(string, int)>();
            int count = sync.Read<int>();
            for (int i = 0; i < count; i++)
                list.Add((sync.Read<string>(), sync.Read<int>()));
            return list;
        }

        public class AlienCompData
        {
            public Dictionary<string, (Color, Color)> colorChannels = new();
            public List<int> addonVariants = new();
            public List<(Color? first, Color? second)> addonColors = new();
            public Dictionary<string, LinkData> colorChannelLinks = new();

            public class LinkData
            {
                public List<(string channel, int categoryIndex)> targetsOne = new();
                public List<(string channel, int categoryIndex)> targetsTwo = new();
            }
        }
    }
}
