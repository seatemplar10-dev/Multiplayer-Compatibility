using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace Multiplayer.Compat
{
    /// <summary>MIM - WH40k Core: the "Customize apparel colors" window (FIXES row 309)</summary>
    /// <remarks>
    /// The window (MIM40kFactions.Dialog_ApparelColorCustomizer) is opened from a float-menu entry of CompApparelColorCustomizer
    /// (a click, so it exists only on the clicker's PC; that stays). Everything the player does inside it is a preview kept in the
    /// dialog's own dictionaries (apparelColors, undo / redo stacks) and in PortraitsCache.Get(..., apparelColors) renders: local, never
    /// saved. The only writes to saved state are in ApplyColors (the "Apply all" button, then Close):
    ///   Thing.SetColor + Notify_ColorChanged on each changed worn apparel (CompColorable colour, saved),
    ///   pawn.Drawer.renderer.SetAllGraphicsDirty (visual only), pawn.mindState.Notify_OutfitChanged (saved nextApparelOptimizeTick).
    /// Run on the clicker's PC only, the pawn's apparel was another colour there than on the other PCs.
    /// This module (the mod is reached by name only, no reference to its dll):
    /// 1. ApplyColors: a prefix (UI time, in multiplayer, window open) reads the dialog's fields, keeps the original not-enough-dye
    ///    check and message local, collects (apparel thingIDNumber, colour) of every changed worn apparel and calls ONE synced static
    ///    method, SyncApplyColors(pawn, apparelIds, colors, dyeGate, dyeRequired), then returns false. The synced method looks the apparel
    ///    up on the pawn by id, re-checks the dye count, and does SetColor, Notify_ColorChanged, SetAllGraphicsDirty, Notify_OutfitChanged
    ///    on every PC. Apparel are sent as ids (not as Thing arguments) because a worn item is only resolvable through its spawned holder.
    /// 2. Dye: in the loaded build (1.6 folder, MIM40kFactions1.6.dll) ApplyColors only CHECKS the dye count
    ///    (colorChanger.Map.resourceCounter.GetCount(Dye) against totalDyeRequired) and consumes nothing. The one place that destroys dye
    ///    (TryApplyToSelected, non-preview branch: listerThings.ThingsOfDef(Dye).FirstOrDefault().SplitOff(1).Destroy()) has no caller:
    ///    all three call sites in DoWindowContents pass isPreview: true. That branch is blocked in multiplayer (an unsynced destroy would
    ///    desync) with a one-time warning, instead of being re-routed, because nothing can reach it from the UI.
    ///    The dye check is repeated inside the synced method (counts are simulation state, so all PCs decide the same); if it fails
    ///    nothing is applied and one line is logged.
    /// Left local on purpose: the preview (Preview buttons, Randomize, Reset, Undo / Redo, drag-copy, Reset all, Randomize all) edits
    /// only the dialog's dictionary and the portrait cache; Cancel (Close) writes nothing, so there is nothing to revert; PostClose
    /// (SetAllGraphicsDirty) is a cache reset. Rand.Value in the randomize buttons only fills the local dictionary.
    /// Supported build: MIM - WH40k Core, MIM40kFactions1.6.dll 616,960 bytes. Every member is looked up before anything is patched;
    /// if one is missing nothing is patched (the window then behaves as without the module) and the constructor throws.
    /// Status: [unverified] compiled only, not run in game.
    /// </remarks>
    [MpCompatFor("emitbreaker.MIM.WH40k.Core")]
    internal class MimApparelColorCustomizer
    {
        private const string LogPrefix = "[MPCompat - MIM Apparel Color Customizer] ";

        // dialog members, looked up by name
        private static FieldInfo pawnField, colorChangerField, apparelColorsField, originalColorsField, totalDyeRequiredField;

        // False until every lookup, registration and patch worked: the prefixes then leave the window as it is without the module.
        private static bool active;
        private static bool warnedDeadBranch;

        public MimApparelColorCustomizer(ModContentPack mod)
        {
            // lab switch row 309 (wave 3, 17 Nov): off = old behaviour
            if (LabOff.Row(309)) return;
            var dialogType = AccessTools.TypeByName("MIM40kFactions.Dialog_ApparelColorCustomizer");
            var applyColors = dialogType == null ? null : AccessTools.DeclaredMethod(dialogType, "ApplyColors", Type.EmptyTypes);
            var tryApply = dialogType == null ? null : AccessTools.DeclaredMethod(dialogType, "TryApplyToSelected", [typeof(Color), typeof(bool)]);
            if (dialogType != null)
            {
                pawnField = AccessTools.DeclaredField(dialogType, "pawn");
                colorChangerField = AccessTools.DeclaredField(dialogType, "colorChanger");
                apparelColorsField = AccessTools.DeclaredField(dialogType, "apparelColors");
                originalColorsField = AccessTools.DeclaredField(dialogType, "originalColors");
                totalDyeRequiredField = AccessTools.DeclaredField(dialogType, "totalDyeRequired");
            }

            // History 1.7 build (Dec 2026): ApplyColors renamed to ApplyPaints; supports ThingWithComps equipment paint,
            // accessory colors, markings (MarkingSelection), and pawn body paint (CompPawnBodyPaint).
            var applyPaints = dialogType == null ? null : AccessTools.DeclaredMethod(dialogType, "ApplyPaints", Type.EmptyTypes);
            if (dialogType != null && applyColors == null && applyPaints != null && pawnField != null && colorChangerField != null
                && pawnField.FieldType == typeof(Pawn) && typeof(Thing).IsAssignableFrom(colorChangerField.FieldType))
            {
                InitApplyPaintsBranch(dialogType, applyPaints);
                return;
            }

            // Newer build (Nov 2026): ApplyColors only writes Apparel.DesiredColor and orders a dye job (no TryApplyToSelected, no
            // totalDyeRequired). One extra branch; the older build keeps the code path below.
            if (dialogType != null && applyColors != null && tryApply == null && totalDyeRequiredField == null && pawnField != null
                && colorChangerField != null && apparelColorsField != null && typeof(IDictionary).IsAssignableFrom(apparelColorsField.FieldType)
                && pawnField.FieldType == typeof(Pawn) && typeof(Thing).IsAssignableFrom(colorChangerField.FieldType))
            {
                needsDyeMethod = AccessTools.DeclaredMethod(dialogType, "NeedsDye");
                canEditMethod = AccessTools.DeclaredMethod(dialogType, "CanEditApparel", [typeof(Apparel)]);
                commitLiveEditMethod = AccessTools.DeclaredMethod(dialogType, "CommitLiveEdit", Type.EmptyTypes);
                var utilType = AccessTools.TypeByName("MIM40kFactions.ApparelDyeingUtility");
                canUseStationMethod = utilType == null ? null : AccessTools.DeclaredMethod(utilType, "CanUseStation", [typeof(Pawn), typeof(Thing)]);
                makeDyeJobMethod = utilType == null ? null : AccessTools.DeclaredMethod(utilType, "TryMakeDyeJob");
                applyColorMethod = utilType == null ? null : AccessTools.DeclaredMethod(utilType, "ApplyColor", [typeof(Apparel), typeof(Color)]);
                if (needsDyeMethod == null || canEditMethod == null || commitLiveEditMethod == null || canUseStationMethod == null
                    || makeDyeJobMethod == null || applyColorMethod == null
                    || needsDyeMethod.GetParameters().Length != 2 || makeDyeJobMethod.GetParameters().Length != 3)
                {
                    Log.Error($"{LogPrefix}this MIM - WH40k Core build has Dialog_ApparelColorCustomizer.ApplyColors but not NeedsDye / CanEditApparel / " +
                              "CommitLiveEdit / ApparelDyeingUtility.CanUseStation, TryMakeDyeJob, ApplyColor: nothing patched.");
                    throw new InvalidOperationException($"{LogPrefix}unsupported MIM - WH40k Core build");
                }

                MP.RegisterSyncMethod(typeof(MimApparelColorCustomizer), nameof(SyncApplyDesiredColors));
                MpCompat.harmony.Patch(applyColors, prefix: new HarmonyMethod(typeof(MimApparelColorCustomizer), nameof(PreApplyColorsDesired)));
                active = true;
                Log.Message($"{LogPrefix}DesiredColor build: 1 sync method registered, 1 patch installed, active={active}.");
                return;
            }

            if (dialogType == null || applyColors == null || tryApply == null || pawnField == null || colorChangerField == null
                || apparelColorsField == null || originalColorsField == null || totalDyeRequiredField == null
                || !typeof(IDictionary).IsAssignableFrom(apparelColorsField.FieldType)
                || !typeof(IDictionary).IsAssignableFrom(originalColorsField.FieldType)
                || pawnField.FieldType != typeof(Pawn) || !typeof(Thing).IsAssignableFrom(colorChangerField.FieldType)
                || totalDyeRequiredField.FieldType != typeof(int))
            {
                Log.Error($"{LogPrefix}this MIM - WH40k Core build does not have Dialog_ApparelColorCustomizer.ApplyColors / TryApplyToSelected " +
                          "and the fields pawn, colorChanger, apparelColors, originalColors, totalDyeRequired with the expected types: " +
                          "nothing patched, the colour window behaves as without the module.");
                throw new InvalidOperationException($"{LogPrefix}unsupported MIM - WH40k Core build");
            }

            MP.RegisterSyncMethod(typeof(MimApparelColorCustomizer), nameof(SyncApplyColors));
            MpCompat.harmony.Patch(applyColors, prefix: new HarmonyMethod(typeof(MimApparelColorCustomizer), nameof(PreApplyColors)));
            MpCompat.harmony.Patch(tryApply, prefix: new HarmonyMethod(typeof(MimApparelColorCustomizer), nameof(PreTryApplyToSelected)));
            active = true;
            Log.Message($"{LogPrefix}1 sync method registered, 2 patches installed, active={active}.");
        }

        private static MethodInfo needsDyeMethod, canEditMethod, commitLiveEditMethod, canUseStationMethod, makeDyeJobMethod, applyColorMethod;

        // History 1.7 ApplyPaints branch members
        private static FieldInfo trackedItemsField, itemPaintsField, appliedField;
        private static MethodInfo canEditItemMethod, isBodyMethod, currentPaintMethod, needsDye4Method, sameMarkingsMethod;
        private static FieldInfo ipPrimaryF, ipSecondaryF, ipAccPrimaryF, ipAccSecondaryF, ipMarkingsF;
        private static Type equipPaintType, bodyPaintType, markingSelectionType;
        private static PropertyInfo epMarkingsProp, epDesiredColorTwoProp, bpMarkingsProp;
        private static MethodInfo epSetColorTwoM, epSetAccColorsM, epSetDesiredAccColorsM, epClearDesiredAccColorsM;
        private static MethodInfo bpSetColorsM, bpSetDesiredColorsM, tryMakeBodyPaintJobM, setAppliedMarkingsM;
        private static MethodInfo applyColorThingWithCompsM, paintableItemsM;

        public sealed class MimPaintItemPayload : IExposable
        {
            public int thingId;
            public bool isBody;
            public bool markingsChanged;
            public bool primaryChanged;
            public bool secondaryChanged;
            public bool accessoryChanged;
            public Color primary;
            public Color secondary;
            public bool hasAccPrimary;
            public Color accPrimary;
            public bool hasAccSecondary;
            public Color accSecondary;
            public List<IExposable> markings = new List<IExposable>();

            public void ExposeData()
            {
                Scribe_Values.Look(ref thingId, "id", 0);
                Scribe_Values.Look(ref isBody, "body", false);
                Scribe_Values.Look(ref markingsChanged, "mc", false);
                Scribe_Values.Look(ref primaryChanged, "pc", false);
                Scribe_Values.Look(ref secondaryChanged, "sc", false);
                Scribe_Values.Look(ref accessoryChanged, "ac", false);
                Scribe_Values.Look(ref primary, "p", Color.white);
                Scribe_Values.Look(ref secondary, "s", Color.white);
                Scribe_Values.Look(ref hasAccPrimary, "hap", false);
                Scribe_Values.Look(ref accPrimary, "ap", Color.white);
                Scribe_Values.Look(ref hasAccSecondary, "has", false);
                Scribe_Values.Look(ref accSecondary, "as2", Color.white);
                Scribe_Collections.Look(ref markings, "m", LookMode.Deep);
                if (Scribe.mode == LoadSaveMode.PostLoadInit && markings == null)
                    markings = new List<IExposable>();
            }
        }

        public sealed class MimPaintBatchPayload : IExposable
        {
            public List<MimPaintItemPayload> items = new List<MimPaintItemPayload>();

            public void ExposeData()
            {
                Scribe_Collections.Look(ref items, "items", LookMode.Deep);
                if (Scribe.mode == LoadSaveMode.PostLoadInit && items == null)
                    items = new List<MimPaintItemPayload>();
            }
        }

        private static void InitApplyPaintsBranch(Type dialogType, MethodInfo applyPaints)
        {
            trackedItemsField = AccessTools.DeclaredField(dialogType, "trackedItems");
            itemPaintsField = AccessTools.DeclaredField(dialogType, "itemPaints");
            appliedField = AccessTools.DeclaredField(dialogType, "applied");
            commitLiveEditMethod = AccessTools.DeclaredMethod(dialogType, "CommitLiveEdit", Type.EmptyTypes);
            canEditItemMethod = AccessTools.DeclaredMethod(dialogType, "CanEditItem", [typeof(ThingWithComps)]);
            isBodyMethod = AccessTools.DeclaredMethod(dialogType, "IsBody", [typeof(ThingWithComps)]);
            currentPaintMethod = AccessTools.DeclaredMethod(dialogType, "CurrentPaint", [typeof(ThingWithComps)]);
            needsDye4Method = AccessTools.DeclaredMethod(dialogType, "NeedsDye");

            var itemPaintType = AccessTools.Inner(dialogType, "ItemPaint");
            if (itemPaintType != null)
            {
                ipPrimaryF = AccessTools.Field(itemPaintType, "Primary");
                ipSecondaryF = AccessTools.Field(itemPaintType, "Secondary");
                ipAccPrimaryF = AccessTools.Field(itemPaintType, "AccessoryPrimary");
                ipAccSecondaryF = AccessTools.Field(itemPaintType, "AccessorySecondary");
                ipMarkingsF = AccessTools.Field(itemPaintType, "Markings");
                sameMarkingsMethod = AccessTools.DeclaredMethod(itemPaintType, "SameMarkings", [itemPaintType]);
            }

            equipPaintType = AccessTools.TypeByName("MIM40kFactions.CompEquipmentPaint");
            bodyPaintType = AccessTools.TypeByName("MIM40kFactions.Marking.CompPawnBodyPaint");
            markingSelectionType = AccessTools.TypeByName("MIM40kFactions.Marking.MarkingSelection");
            var markingStoreType = AccessTools.TypeByName("MIM40kFactions.Marking.MarkingStore");
            var utilType = AccessTools.TypeByName("MIM40kFactions.ApparelDyeingUtility");
            var bodyUtilType = AccessTools.TypeByName("MIM40kFactions.Marking.PawnBodyPaintUtility");

            epMarkingsProp = equipPaintType == null ? null : AccessTools.Property(equipPaintType, "Markings");
            epDesiredColorTwoProp = equipPaintType == null ? null : AccessTools.Property(equipPaintType, "DesiredColorTwo");
            epSetColorTwoM = equipPaintType == null ? null : AccessTools.DeclaredMethod(equipPaintType, "SetColorTwo", [typeof(Color)]);
            epSetAccColorsM = equipPaintType == null ? null : AccessTools.DeclaredMethod(equipPaintType, "SetAccessoryColors", [typeof(Color?), typeof(Color?)]);
            epSetDesiredAccColorsM = equipPaintType == null ? null : AccessTools.DeclaredMethod(equipPaintType, "SetDesiredAccessoryColors", [typeof(Color?), typeof(Color?)]);
            epClearDesiredAccColorsM = equipPaintType == null ? null : AccessTools.DeclaredMethod(equipPaintType, "ClearDesiredAccessoryColors", Type.EmptyTypes);

            bpMarkingsProp = bodyPaintType == null ? null : AccessTools.Property(bodyPaintType, "Markings");
            bpSetColorsM = bodyPaintType == null ? null : AccessTools.DeclaredMethod(bodyPaintType, "SetColors", [typeof(Color), typeof(Color)]);
            bpSetDesiredColorsM = bodyPaintType == null ? null : AccessTools.DeclaredMethod(bodyPaintType, "SetDesiredColors", [typeof(Color?), typeof(Color?)]);
            if (markingStoreType != null && markingSelectionType != null)
            {
                var enumType = typeof(IEnumerable<>).MakeGenericType(markingSelectionType);
                setAppliedMarkingsM = AccessTools.DeclaredMethod(markingStoreType, "SetApplied", [enumType]);
            }

            canUseStationMethod = utilType == null ? null : AccessTools.DeclaredMethod(utilType, "CanUseStation", [typeof(Pawn), typeof(Thing)]);
            makeDyeJobMethod = utilType == null ? null : AccessTools.DeclaredMethod(utilType, "TryMakeDyeJob");
            applyColorThingWithCompsM = utilType == null ? null : AccessTools.DeclaredMethod(utilType, "ApplyColor", [typeof(ThingWithComps), typeof(Color)]);
            paintableItemsM = utilType == null ? null : AccessTools.DeclaredMethod(utilType, "PaintableItems");
            tryMakeBodyPaintJobM = bodyUtilType == null ? null : AccessTools.DeclaredMethod(bodyUtilType, "TryMakePaintJob");

            if (trackedItemsField == null || itemPaintsField == null || appliedField == null || commitLiveEditMethod == null
                || canEditItemMethod == null || isBodyMethod == null || currentPaintMethod == null
                || needsDye4Method == null || needsDye4Method.GetParameters().Length != 4
                || ipPrimaryF == null || ipSecondaryF == null || ipAccPrimaryF == null || ipAccSecondaryF == null || ipMarkingsF == null
                || sameMarkingsMethod == null || equipPaintType == null || bodyPaintType == null || markingSelectionType == null
                || setAppliedMarkingsM == null || canUseStationMethod == null || makeDyeJobMethod == null
                || applyColorThingWithCompsM == null || tryMakeBodyPaintJobM == null)
            {
                Log.Error($"{LogPrefix}ApplyPaints build missing expected members; nothing patched.");
                return;
            }

            var syncM = AccessTools.Method(typeof(MimApparelColorCustomizer), nameof(SyncApplyPaints));
            MP.RegisterSyncMethod(syncM).ExposeParameter(1);
            MpCompat.harmony.Patch(applyPaints, prefix: new HarmonyMethod(typeof(MimApparelColorCustomizer), nameof(PreApplyPaints)));
            var postClose = AccessTools.DeclaredMethod(dialogType, "PostClose", Type.EmptyTypes);
            if (postClose != null)
                MpCompat.harmony.Patch(postClose, prefix: new HarmonyMethod(typeof(MimApparelColorCustomizer), nameof(PrePostCloseApplyPaints)));

            // Owner-only window gate for 1.7 JobDriver_OpenApparelColorCustomizer (prevents modal pause dialog opening on all PCs)
            int openerPatched = 0;
            var jdType = AccessTools.TypeByName("MIM40kFactions.JobDriver_OpenApparelColorCustomizer");
            if (jdType != null)
            {
                var candidates = new List<MethodInfo>(AccessTools.GetDeclaredMethods(jdType));
                foreach (var nt in jdType.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
                    candidates.AddRange(AccessTools.GetDeclaredMethods(nt));
                foreach (var m in candidates)
                {
                    if (m.IsAbstract || m.ContainsGenericParameters || m.ReturnType != typeof(void)) continue;
                    try
                    {
                        var ins = PatchProcessor.GetCurrentInstructions(m);
                        for (int i = 0; i < ins.Count; i++)
                        {
                            if (ins[i].opcode == System.Reflection.Emit.OpCodes.Newobj
                                && ins[i].operand is ConstructorInfo ctor
                                && ctor.DeclaringType == dialogType)
                            {
                                MpCompat.harmony.Patch(m, prefix: new HarmonyMethod(typeof(MimApparelColorCustomizer), nameof(PreOpenPaintWindow)));
                                openerPatched++;
                                break;
                            }
                        }
                    }
                    catch { }
                }
            }
            if (openerPatched == 0)
                Log.Warning($"{LogPrefix}JobDriver_OpenApparelColorCustomizer dialog opener not found; owner-only gate skipped.");

            active = true;
            Log.Message($"{LogPrefix}ApplyPaints 1.7 build: 1 sync method registered, {2 + openerPatched} patches installed (ownerGate={openerPatched}), active={active}.");
        }

        private static bool PreOpenPaintWindow(object __instance)
        {
            if (!MP.IsInMultiplayer) return true;
            Pawn p = (__instance as JobDriver)?.pawn;
            if (p == null && __instance != null)
            {
                var fThis = AccessTools.Field(__instance.GetType(), "<>4__this");
                p = (fThis?.GetValue(__instance) as JobDriver)?.pawn;
            }
            return p != null && p.Faction == MP.RealPlayerFaction;
        }

        private static void PrePostCloseApplyPaints(Window __instance)
        {
            // In MP, PostClose() writes CompColorable.DesiredColor when !applied (local desync on Cancel).
            // Our ApplyPaints prefix never mutates local DesiredColor before syncing, so skip the local write on close.
            if (active && MP.IsInMultiplayer && appliedField != null)
                appliedField.SetValue(__instance, true);
        }

        private static bool PreApplyPaints(Window __instance)
        {
            if (!active || !MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;
            try
            {
                commitLiveEditMethod.Invoke(__instance, null);
                var pawn = pawnField.GetValue(__instance) as Pawn;
                if (pawn == null || pawn.Destroyed)
                    return false;

                var tracked = trackedItemsField.GetValue(__instance) as IList;
                var paints = itemPaintsField.GetValue(__instance) as IDictionary;
                if (tracked == null || paints == null)
                    return false;

                var batch = new MimPaintBatchPayload();
                for (int i = 0; i < tracked.Count; i++)
                {
                    if (tracked[i] is not ThingWithComps item)
                        continue;
                    if (!(bool)canEditItemMethod.Invoke(__instance, new object[] { item }))
                        continue;
                    if (!paints.Contains(item))
                        continue;

                    object ip = paints[item];
                    object cur = currentPaintMethod.Invoke(__instance, new object[] { item });
                    bool isBody = (bool)isBodyMethod.Invoke(__instance, new object[] { item });
                    bool markingsChanged = !(bool)sameMarkingsMethod.Invoke(ip, new object[] { cur });

                    var dyeArgs = new object[] { item, false, false, false };
                    needsDye4Method.Invoke(__instance, dyeArgs);

                    var entry = new MimPaintItemPayload
                    {
                        thingId = item.thingIDNumber,
                        isBody = isBody,
                        markingsChanged = markingsChanged,
                        primaryChanged = (bool)dyeArgs[1],
                        secondaryChanged = (bool)dyeArgs[2],
                        accessoryChanged = (bool)dyeArgs[3],
                        primary = (Color)ipPrimaryF.GetValue(ip),
                        secondary = (Color)ipSecondaryF.GetValue(ip),
                    };
                    var acc1 = (Color?)ipAccPrimaryF.GetValue(ip);
                    var acc2 = (Color?)ipAccSecondaryF.GetValue(ip);
                    entry.hasAccPrimary = acc1.HasValue;
                    entry.accPrimary = acc1 ?? default;
                    entry.hasAccSecondary = acc2.HasValue;
                    entry.accSecondary = acc2 ?? default;

                    if (markingsChanged && ipMarkingsF.GetValue(ip) is Array arr)
                    {
                        for (int m = 0; m < arr.Length; m++)
                        {
                            if (arr.GetValue(m) is IExposable exp)
                                entry.markings.Add(exp);
                        }
                    }
                    batch.items.Add(entry);
                }

                appliedField.SetValue(__instance, true);
                SyncApplyPaints(pawn, batch, colorChangerField.GetValue(__instance) as Thing, DebugSettings.godMode);
            }
            catch (Exception e)
            {
                Log.Error($"{LogPrefix}could not send ApplyPaints command, nothing applied: {e}");
            }
            return false;
        }

        private static ThingWithComps FindPaintableItemById(Pawn pawn, int thingId, bool isBody)
        {
            if (isBody)
            {
                if (pawn.thingIDNumber == thingId) return pawn;
                var mapPawns = pawn.Map?.mapPawns?.AllPawnsSpawned;
                if (mapPawns != null)
                {
                    for (int i = 0; i < mapPawns.Count; i++)
                        if (mapPawns[i].thingIDNumber == thingId)
                            return mapPawns[i];
                }
                return null;
            }

            if (pawn.apparel != null)
            {
                var worn = pawn.apparel.WornApparel;
                for (int i = 0; i < worn.Count; i++)
                    if (worn[i].thingIDNumber == thingId) return worn[i];
            }
            if (pawn.equipment != null)
            {
                var eq = pawn.equipment.AllEquipmentListForReading;
                for (int i = 0; i < eq.Count; i++)
                    if (eq[i].thingIDNumber == thingId) return eq[i];
            }
            if (pawn.inventory?.innerContainer != null)
            {
                var inv = pawn.inventory.innerContainer;
                for (int i = 0; i < inv.Count; i++)
                    if (inv[i] is ThingWithComps twc && twc.thingIDNumber == thingId) return twc;
            }
            return null;
        }

        private static Array ToTypedMarkingArray(List<IExposable> list)
        {
            int count = list?.Count ?? 0;
            var typed = Array.CreateInstance(markingSelectionType, count);
            for (int i = 0; i < count; i++)
            {
                if (markingSelectionType.IsInstanceOfType(list[i]))
                    typed.SetValue(list[i], i);
            }
            return typed;
        }

        private static void SyncApplyPaints(Pawn pawn, MimPaintBatchPayload batch, Thing station, bool godMode)
        {
            if (pawn == null || pawn.Destroyed || batch?.items == null)
                return;

            int dyeQueued = 0;
            var bodyTargets = new List<Pawn>();

            for (int i = 0; i < batch.items.Count; i++)
            {
                var entry = batch.items[i];
                if (entry == null) continue;
                var item = FindPaintableItemById(pawn, entry.thingId, entry.isBody);
                if (item == null || item.Destroyed) continue;

                if (entry.isBody && item is Pawn bodyPawn)
                {
                    ThingComp bpComp = null;
                    for (int c = 0; c < bodyPawn.AllComps.Count; c++)
                        if (bodyPaintType.IsInstanceOfType(bodyPawn.AllComps[c])) { bpComp = bodyPawn.AllComps[c]; break; }
                    if (bpComp == null) continue;

                    if (entry.markingsChanged)
                    {
                        var store = bpMarkingsProp.GetValue(bpComp);
                        if (store != null)
                            setAppliedMarkingsM.Invoke(store, new object[] { ToTypedMarkingArray(entry.markings) });
                    }

                    bool needsAny = entry.primaryChanged || entry.secondaryChanged;
                    if (!needsAny)
                    {
                        bpSetDesiredColorsM.Invoke(bpComp, new object[] { null, null });
                    }
                    else if (godMode)
                    {
                        bpSetColorsM.Invoke(bpComp, new object[] { entry.primary, entry.secondary });
                    }
                    else
                    {
                        bpSetDesiredColorsM.Invoke(bpComp, new object[] {
                            entry.primaryChanged ? (Color?)entry.primary : null,
                            entry.secondaryChanged ? (Color?)entry.secondary : null
                        });
                        bodyTargets.Add(bodyPawn);
                    }
                    continue;
                }

                var compColor = item.GetComp<CompColorable>();
                ThingComp epComp = null;
                for (int c = 0; c < item.AllComps.Count; c++)
                    if (equipPaintType.IsInstanceOfType(item.AllComps[c])) { epComp = item.AllComps[c]; break; }

                if (entry.markingsChanged && epComp != null)
                {
                    var store = epMarkingsProp.GetValue(epComp);
                    if (store != null)
                        setAppliedMarkingsM.Invoke(store, new object[] { ToTypedMarkingArray(entry.markings) });
                }

                bool needsDye = entry.primaryChanged || entry.secondaryChanged || entry.accessoryChanged;
                Color? acc1 = entry.hasAccPrimary ? (Color?)entry.accPrimary : null;
                Color? acc2 = entry.hasAccSecondary ? (Color?)entry.accSecondary : null;

                if (!needsDye)
                {
                    if (compColor != null) compColor.DesiredColor = null;
                    if (epComp != null)
                    {
                        epDesiredColorTwoProp?.SetValue(epComp, null);
                        epClearDesiredAccColorsM?.Invoke(epComp, null);
                    }
                }
                else if (godMode)
                {
                    if (entry.primaryChanged && compColor != null)
                        applyColorThingWithCompsM.Invoke(null, new object[] { item, entry.primary });
                    else if (compColor != null)
                        compColor.DesiredColor = null;

                    if (epComp != null)
                    {
                        if (entry.secondaryChanged) epSetColorTwoM?.Invoke(epComp, new object[] { entry.secondary });
                        else epDesiredColorTwoProp?.SetValue(epComp, null);

                        if (entry.accessoryChanged) epSetAccColorsM?.Invoke(epComp, new object[] { acc1, acc2 });
                        else epClearDesiredAccColorsM?.Invoke(epComp, null);
                    }
                }
                else
                {
                    if (compColor != null)
                        compColor.DesiredColor = entry.primaryChanged ? (Color?)entry.primary : null;
                    if (epComp != null)
                    {
                        epDesiredColorTwoProp?.SetValue(epComp, entry.secondaryChanged ? (Color?)entry.secondary : null);
                        if (entry.accessoryChanged) epSetDesiredAccColorsM?.Invoke(epComp, new object[] { acc1, acc2 });
                        else epClearDesiredAccColorsM?.Invoke(epComp, null);
                    }
                    dyeQueued++;
                }
            }

            pawn.mindState?.Notify_OutfitChanged();
            bool queueNext = false;
            if (dyeQueued > 0)
            {
                var report = (AcceptanceReport)canUseStationMethod.Invoke(null, new object[] { pawn, station });
                if (!report.Accepted)
                {
                    if (MP.IsExecutingSyncCommandIssuedBySelf)
                        Messages.Message("EMWH_ApparelColorCustomizer_DyeWaitsForStation".Translate(pawn.Named("PAWN"), report.Reason.TrimEnd('.').Named("REASON")),
                            pawn, MessageTypeDefOf.CautionInput, false);
                }
                else
                {
                    var args = new object[] { pawn, station, 0 };
                    var job = makeDyeJobMethod.Invoke(null, args) as Job;
                    int awaiting = (int)args[2];
                    int queuedCount = job != null ? job.GetTargetQueue(TargetIndex.B).Count : 0;
                    if (job != null)
                    {
                        pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc, false);
                        queueNext = true;
                    }
                    if (queuedCount < awaiting && MP.IsExecutingSyncCommandIssuedBySelf)
                        Messages.Message("EMWH_ApparelColorCustomizer_DyePartial".Translate(pawn.Named("PAWN")), pawn, MessageTypeDefOf.CautionInput, false);
                }
            }

            for (int b = 0; b < bodyTargets.Count; b++)
            {
                var bp = bodyTargets[b];
                var bArgs = new object[] { pawn, bp, null };
                var bJob = tryMakeBodyPaintJobM.Invoke(null, bArgs) as Job;
                if (bJob == null)
                {
                    if (MP.IsExecutingSyncCommandIssuedBySelf)
                    {
                        string reason = (bArgs[2] as string ?? string.Empty).TrimEnd('.');
                        Messages.Message("EMWH_ApparelColorCustomizer_BodyPaintWaits".Translate(bp.Named("TARGET"), reason.Named("REASON")),
                            bp, MessageTypeDefOf.CautionInput, false);
                    }
                }
                else
                {
                    pawn.jobs.TryTakeOrderedJob(bJob, JobTag.Misc, queueNext);
                    queueNext = true;
                }
            }
        }

        // Newer build, UI time ("Apply all"): the mod's ApplyColors would write Apparel.DesiredColor and take a dye job on this PC only.
        // Collect what it would write (through the dialog's own NeedsDye / CanEditApparel), send one command, skip the original.
        private static bool PreApplyColorsDesired(Window __instance)
        {
            if (!active || !MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;
            try
            {
                commitLiveEditMethod.Invoke(__instance, null);
                var pawn = pawnField.GetValue(__instance) as Pawn;
                if (pawn == null || pawn.Destroyed || pawn.apparel == null)
                    return false;

                var editable = new List<int>();
                var needIds = new List<int>();
                var colors = new List<Color>();
                foreach (var apparel in pawn.apparel.WornApparel)
                {
                    if (!(bool)canEditMethod.Invoke(__instance, new object[] { apparel }))
                        continue;
                    editable.Add(apparel.thingIDNumber);
                    var args = new object[] { apparel, Color.white };
                    if ((bool)needsDyeMethod.Invoke(__instance, args))
                    {
                        needIds.Add(apparel.thingIDNumber);
                        colors.Add((Color)args[1]);
                    }
                }

                SyncApplyDesiredColors(pawn, editable.ToArray(), needIds.ToArray(), colors.ToArray(), colorChangerField.GetValue(__instance) as Thing, DebugSettings.godMode);
            }
            catch (Exception e)
            {
                // never fall back to the local writes: that is the desync this module removes
                Log.Error($"{LogPrefix}could not send the colour change, nothing applied: {e}");
            }
            return false;
        }

        // Runs on every PC: the mod's ApplyColors body with the same decisions, apparel found on the pawn by thingIDNumber.
        private static void SyncApplyDesiredColors(Pawn pawn, int[] editableIds, int[] needIds, Color[] colors, Thing station, bool godMode)
        {
            if (pawn?.apparel == null || editableIds == null || needIds == null || colors == null || needIds.Length != colors.Length)
            {
                Log.Warning($"{LogPrefix}SyncApplyDesiredColors: bad arguments (pawn {pawn?.ThingID ?? "null"}), nothing applied.");
                return;
            }

            var queued = 0;
            foreach (var apparel in pawn.apparel.WornApparel)
            {
                if (System.Array.IndexOf(editableIds, apparel.thingIDNumber) < 0)
                    continue;
                var index = System.Array.IndexOf(needIds, apparel.thingIDNumber);
                if (index < 0)
                {
                    apparel.DesiredColor = null;
                    continue;
                }

                if (godMode)
                {
                    applyColorMethod.Invoke(null, new object[] { apparel, colors[index] });
                    continue;
                }

                apparel.DesiredColor = colors[index];
                queued++;
            }

            pawn.mindState?.Notify_OutfitChanged();
            var jobOrdered = false;
            if (queued > 0)
            {
                var report = (AcceptanceReport)canUseStationMethod.Invoke(null, new object[] { pawn, station });
                if (!report.Accepted)
                {
                    if (MP.IsExecutingSyncCommandIssuedBySelf)
                        Messages.Message("EMWH_ApparelColorCustomizer_DyeWaitsForStation".Translate(pawn.Named("PAWN"), report.Reason.TrimEnd('.').Named("REASON")),
                            pawn, MessageTypeDefOf.CautionInput, false);
                }
                else
                {
                    var args = new object[] { pawn, station, 0 };
                    var job = makeDyeJobMethod.Invoke(null, args) as Job;
                    if (job != null)
                        jobOrdered = pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc, false);
                }
            }

            Log.Message($"{LogPrefix}pawn {pawn.ThingID}: {needIds.Length} colour(s) set, {queued} queued for dye, job ordered={jobOrdered}, tick={Find.TickManager.TicksGame}.");
        }

        // UI time with the window open (the "Apply all" button): collect, check the dye like the mod does, send one command.
        private static bool PreApplyColors(Window __instance)
        {
            if (!active || !MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return true;
            try
            {
                var pawn = pawnField.GetValue(__instance) as Pawn;
                if (pawn == null)
                    return true;

                // the mod's own check, local (a message on this PC only); the same check runs again inside the synced method
                var changer = colorChangerField.GetValue(__instance) as Thing;
                var dyeRequired = (int)totalDyeRequiredField.GetValue(__instance);
                Thing dyeGate = null;
                if (!DebugSettings.godMode && changer != null && changer.Spawned)
                {
                    dyeGate = changer;
                    if (changer.Map.resourceCounter.GetCount(ThingDefOf.Dye) < dyeRequired)
                    {
                        Messages.Message("EMWH_ApparelColorCustomizer_NotEnoughDye".Translate(), MessageTypeDefOf.RejectInput);
                        return false;
                    }
                }

                var current = (IDictionary)apparelColorsField.GetValue(__instance);
                var original = (IDictionary)originalColorsField.GetValue(__instance);
                var ids = new List<int>();
                var colors = new List<Color>();
                foreach (DictionaryEntry entry in current)
                {
                    if (entry.Key is not Thing apparel || !original.Contains(entry.Key))
                        continue;
                    var color = (Color)entry.Value;
                    if (!color.IndistinguishableFrom((Color)original[entry.Key]))
                    {
                        ids.Add(apparel.thingIDNumber);
                        colors.Add(color);
                    }
                }

                // sent even when nothing changed: the mod still calls Notify_OutfitChanged then (it writes a saved tick)
                SyncApplyColors(pawn, ids.ToArray(), colors.ToArray(), dyeGate, dyeGate == null ? 0 : dyeRequired);
            }
            catch (Exception e)
            {
                // never fall back to the local writes: that is the desync this module removes
                Log.Error($"{LogPrefix}could not send the colour change, nothing applied: {e}");
            }
            return false;
        }

        // The branch that destroys a dye (SplitOff(1).Destroy()) has no caller in the loaded build (see the remarks); if another mod ever
        // calls it, an unsynced destroy is worse than no change.
        private static bool PreTryApplyToSelected(bool isPreview)
        {
            if (!active || isPreview || !MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            if (!warnedDeadBranch)
            {
                warnedDeadBranch = true;
                Log.Warning($"{LogPrefix}Dialog_ApparelColorCustomizer.TryApplyToSelected(isPreview: false) was called; it destroys a dye from window code " +
                            "and is blocked in multiplayer (use Apply all). Nothing was changed.");
            }
            return false;
        }

        // Runs on every PC with the same arguments. The apparel are found on the pawn by thingIDNumber.
        private static void SyncApplyColors(Pawn pawn, int[] apparelIds, Color[] colors, Thing dyeGate, int dyeRequired)
        {
            if (pawn?.apparel == null || apparelIds == null || colors == null || apparelIds.Length != colors.Length)
            {
                Log.Warning($"{LogPrefix}SyncApplyColors: bad arguments (pawn {pawn?.ThingID ?? "null"}), nothing applied.");
                return;
            }

            if (dyeGate is { Spawned: true } && dyeRequired > 0)
            {
                var dye = dyeGate.Map.resourceCounter.GetCount(ThingDefOf.Dye);
                if (dye < dyeRequired)
                {
                    Log.Message($"{LogPrefix}pawn {pawn.ThingID}: not enough dye ({dye} < {dyeRequired}), nothing applied.");
                    return;
                }
            }

            var applied = 0;
            var worn = pawn.apparel.WornApparel;
            for (var i = 0; i < apparelIds.Length; i++)
            {
                Apparel target = null;
                foreach (var apparel in worn)
                {
                    if (apparel.thingIDNumber == apparelIds[i])
                    {
                        target = apparel;
                        break;
                    }
                }

                if (target == null || target.Destroyed)
                {
                    Log.Message($"{LogPrefix}pawn {pawn.ThingID}: apparel id {apparelIds[i]} is no longer worn, skipped.");
                    continue;
                }

                // No "already that colour" skip: DrawColor is not always the comp colour (composite apparel), and the mod does not skip either.
                CompColorableUtility.SetColor(target, colors[i], true);
                target.Notify_ColorChanged();
                applied++;
            }

            pawn.Drawer.renderer.SetAllGraphicsDirty();
            pawn.mindState.Notify_OutfitChanged();
            Log.Message($"{LogPrefix}pawn {pawn.ThingID}: {applied}/{apparelIds.Length} apparel recoloured, tick={Find.TickManager.TicksGame}" +
                        (dyeGate is { Spawned: true } ? $", dye on map={dyeGate.Map.resourceCounter.GetCount(ThingDefOf.Dye)}" : "") + ".");
        }
    }
}
