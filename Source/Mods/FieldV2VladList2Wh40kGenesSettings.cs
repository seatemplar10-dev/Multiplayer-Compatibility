using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace Multiplayer.Compat
{
    // =========================================================================
    // Vlad List 2 — WH40k (60–64, 66–67), Genes/Abilities/Mechs (70, 72–77),
    //               Colony (82, 84–86), and Settings/Flags Section D (90–98, 100)
    // =========================================================================

    // =========================================================================
    // Rows 60, 61, 62, 63, 64. MIM - WH40k Core (emitbreaker.mim.wh40k.core)
    //   Row 60: MapComponent_ColonyCharacteristics (8 gizmo methods) + ColonyHirelings.Hire
    //   Row 61: CompWalkerTurretGun (ClearForcedTargets, UnloadPawn, fireAtWill toggle)
    //   Row 62: Building_TormentRack (SetVictim + tormentAllowed/untilDeath toggles)
    //   Row 63: Zone_VehiclePark (autoReturn, repair, resupply, armamentSwap toggles)
    //   Row 64: HarnessedAnimals.Unharness
    // =========================================================================
    [MpCompatFor("emitbreaker.mim.wh40k.core")]
    internal class VladL2_MimWh40kGizmos
    {
        private const string Tag = "[MPCompat - VladL2 MIM Gizmos] ";

        // Row 61
        private static Type tWalkerTurret;
        private static AccessTools.FieldRef<CompTurretGun, bool> fTurretFireAtWill;

        // Row 62
        private static Type tTormentRack;
        private static FieldInfo fTormentAllowed, fUntilDeath;

        // Row 63
        private static Type tVehiclePark;
        private static FieldInfo fVpAutoReturn, fVpRepair, fVpResupply, fVpArmamentSwap;

        // Row 64
        private static FieldInfo fHarnessHolder;
        private static PropertyInfo pCompHarnessed;
        private static MethodInfo mUnharness, mBlockReason;

        public VladL2_MimWh40kGizmos(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_MimWh40kGizmos);
                int patched = 0;

                // Row 60: MapComponent_ColonyCharacteristics + ColonyHirelings.Hire
                var tColony = AccessTools.TypeByName("MIM40kFactions.Colony.MapComponent_ColonyCharacteristics");
                if (tColony != null)
                {
                    var names = new[]
                    {
                        "ChooseType", "ChooseGod", "ChoosePatronDuty", "AddPatronBoon",
                        "UseBoon", "Appoint", "Dismiss", "CallMilitia"
                    };
                    for (int i = 0; i < names.Length; i++)
                    {
                        var m = AccessTools.DeclaredMethod(tColony, names[i]);
                        if (m != null) { MP.RegisterSyncMethod(m); patched++; }
                    }
                }
                var tHire = AccessTools.TypeByName("MIM40kFactions.Colony.ColonyHirelings");
                var mHire = tHire == null ? null : AccessTools.DeclaredMethod(tHire, "Hire");
                if (mHire != null) { MP.RegisterSyncMethod(mHire).CancelIfAnyArgNull(); patched++; }

                // Row 61: CompWalkerTurretGun
                tWalkerTurret = AccessTools.TypeByName("MIM40kFactions.Interment.CompWalkerTurretGun");
                if (tWalkerTurret != null)
                {
                    var mClear = AccessTools.DeclaredMethod(tWalkerTurret, "ClearForcedTargets");
                    var mUnload = AccessTools.DeclaredMethod(tWalkerTurret, "UnloadPawn");
                    if (mClear != null) { MP.RegisterSyncMethod(mClear).CancelIfAnyArgNull(); patched++; }
                    if (mUnload != null) { MP.RegisterSyncMethod(mUnload); patched++; }

                    var fFire = AccessTools.Field(typeof(CompTurretGun), "fireAtWill");
                    var mWalkerGiz = AccessTools.DeclaredMethod(tWalkerTurret, "CompGetGizmosExtra");
                    if (fFire != null && mWalkerGiz != null)
                    {
                        fTurretFireAtWill = AccessTools.FieldRefAccess<CompTurretGun, bool>(fFire);
                        MP.RegisterSyncMethod(me, nameof(SyncWalkerFireAtWill)).CancelIfAnyArgNull();
                        h.Patch(mWalkerGiz, postfix: new HarmonyMethod(me, nameof(PostWalkerGizmos)));
                        patched++;
                    }
                }

                // Row 62: Building_TormentRack
                tTormentRack = AccessTools.TypeByName("MIM40kFactions.Torment.Building_TormentRack");
                if (tTormentRack != null)
                {
                    var mSetVictim = AccessTools.DeclaredMethod(tTormentRack, "SetVictim", new[] { typeof(Pawn) });
                    // Do NOT CancelIfAnyArgNull: Release passes null!
                    if (mSetVictim != null) { MP.RegisterSyncMethod(mSetVictim); patched++; }

                    fTormentAllowed = AccessTools.Field(tTormentRack, "tormentAllowed");
                    fUntilDeath = AccessTools.Field(tTormentRack, "untilDeath");
                    var mRackGiz = AccessTools.DeclaredMethod(tTormentRack, "GetGizmos");
                    if (mRackGiz != null && fTormentAllowed != null && fUntilDeath != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncTormentFlag)).CancelIfAnyArgNull();
                        h.Patch(mRackGiz, postfix: new HarmonyMethod(me, nameof(PostTormentRackGizmos)));
                        patched++;
                    }
                }

                // Row 63: Zone_VehiclePark
                tVehiclePark = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.Zone_VehiclePark");
                if (tVehiclePark != null)
                {
                    fVpAutoReturn = AccessTools.Field(tVehiclePark, "autoReturn");
                    fVpRepair = AccessTools.Field(tVehiclePark, "repair");
                    fVpResupply = AccessTools.Field(tVehiclePark, "resupply");
                    fVpArmamentSwap = AccessTools.Field(tVehiclePark, "armamentSwap");
                    var mParkGiz = AccessTools.DeclaredMethod(tVehiclePark, "GetGizmos");
                    if (mParkGiz != null && fVpAutoReturn != null && fVpRepair != null && fVpResupply != null && fVpArmamentSwap != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncVehicleParkFlag)).CancelIfAnyArgNull();
                        h.Patch(mParkGiz, postfix: new HarmonyMethod(me, nameof(PostVehicleParkGizmos)));
                        patched++;
                    }
                }

                // Row 64: HarnessedAnimals.Unharness
                var tHarness = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.HarnessedAnimals");
                var tOcc = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.CompVehicleOccupants");
                if (tHarness != null && tOcc != null)
                {
                    fHarnessHolder = AccessTools.Field(tHarness, "holder");
                    pCompHarnessed = AccessTools.Property(tOcc, "Harnessed");
                    mUnharness = AccessTools.DeclaredMethod(tHarness, "Unharness");
                    mBlockReason = AccessTools.DeclaredMethod(tHarness, "BlockReason");
                    if (fHarnessHolder != null && pCompHarnessed != null && mUnharness != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncUnharness)).CancelIfAnyArgNull();
                        h.Patch(mUnharness, prefix: new HarmonyMethod(me, nameof(PreUnharness)) { priority = Priority.First });
                        patched++;
                    }
                }

                Log.Message($"{Tag}Patched {patched} MIM WH40k gizmo/command hooks (Rows 60–64).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        // Row 61
        private static IEnumerable<Gizmo> PostWalkerGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            if (__result == null) yield break;
            if (!MP.IsInMultiplayer || !(__instance is CompTurretGun turret))
            {
                foreach (var g in __result) yield return g;
                yield break;
            }
            foreach (var g in __result)
            {
                if (g is Command_Toggle ct && ct.toggleAction != null &&
                    (ct.toggleAction.Method?.DeclaringType == tWalkerTurret || ct.toggleAction.Method?.DeclaringType?.DeclaringType == tWalkerTurret))
                {
                    ct.toggleAction = () => SyncWalkerFireAtWill(turret, !fTurretFireAtWill(turret));
                }
                yield return g;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncWalkerFireAtWill(ThingComp comp, bool val)
        {
            if (comp is CompTurretGun turret && comp.parent != null && !comp.parent.Destroyed)
                fTurretFireAtWill(turret) = val;
        }

        // Row 62
        private static IEnumerable<Gizmo> PostTormentRackGizmos(IEnumerable<Gizmo> __result, Thing __instance)
        {
            if (__result == null) yield break;
            if (!MP.IsInMultiplayer || __instance == null)
            {
                foreach (var g in __result) yield return g;
                yield break;
            }
            var rack = __instance;
            int toggleIdx = 0;
            foreach (var g in __result)
            {
                if (g is Command_Toggle ct && ct.toggleAction != null && ct.toggleAction.Method?.DeclaringType?.DeclaringType == tTormentRack ||
                    (g is Command_Toggle ct2 && ct2.toggleAction?.Method?.DeclaringType == tTormentRack))
                {
                    var toggle = (Command_Toggle)g;
                    int which = toggleIdx++;
                    if (which == 0)
                        toggle.toggleAction = () => SyncTormentFlag(rack, 0, !(bool)fTormentAllowed.GetValue(rack));
                    else if (which == 1)
                        toggle.toggleAction = () => SyncTormentFlag(rack, 1, !(bool)fUntilDeath.GetValue(rack));
                }
                yield return g;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncTormentFlag(Thing rack, int which, bool val)
        {
            if (rack == null || rack.Destroyed || !tTormentRack.IsInstanceOfType(rack)) return;
            if (which == 0) fTormentAllowed.SetValue(rack, val);
            else if (which == 1) fUntilDeath.SetValue(rack, val);
        }

        // Row 63
        private static IEnumerable<Gizmo> PostVehicleParkGizmos(IEnumerable<Gizmo> __result, Zone __instance)
        {
            if (__result == null) yield break;
            if (!MP.IsInMultiplayer || __instance == null)
            {
                foreach (var g in __result) yield return g;
                yield break;
            }
            var zone = __instance;
            int idx = 0;
            foreach (var g in __result)
            {
                if (g is Command_Toggle ct && ct.toggleAction != null &&
                    (ct.toggleAction.Method?.DeclaringType == tVehiclePark || ct.toggleAction.Method?.DeclaringType?.DeclaringType == tVehiclePark))
                {
                    int which = idx++;
                    if (which == 0) ct.toggleAction = () => SyncVehicleParkFlag(zone, 0, !(bool)fVpAutoReturn.GetValue(zone));
                    else if (which == 1) ct.toggleAction = () => SyncVehicleParkFlag(zone, 1, !(bool)fVpRepair.GetValue(zone));
                    else if (which == 2) ct.toggleAction = () => SyncVehicleParkFlag(zone, 2, !(bool)fVpResupply.GetValue(zone));
                    else if (which == 3) ct.toggleAction = () => SyncVehicleParkFlag(zone, 3, !(bool)fVpArmamentSwap.GetValue(zone));
                }
                yield return g;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncVehicleParkFlag(Zone zone, int which, bool val)
        {
            if (zone == null || !tVehiclePark.IsInstanceOfType(zone)) return;
            if (which == 0) fVpAutoReturn.SetValue(zone, val);
            else if (which == 1) fVpRepair.SetValue(zone, val);
            else if (which == 2) fVpResupply.SetValue(zone, val);
            else if (which == 3) fVpArmamentSwap.SetValue(zone, val);
        }

        // Row 64
        private static bool PreUnharness(object __instance, ref bool __result)
        {
            // Must check MP.InInterface so any sim/tick/despawn caller never recurses infinitely.
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null) return true;
            var holder = fHarnessHolder.GetValue(__instance) as ThingComp;
            if (holder?.parent != null && !holder.parent.Destroyed)
                SyncUnharness(holder);
            __result = false;
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncUnharness(ThingComp holder)
        {
            if (holder?.parent == null || holder.parent.Destroyed) return;
            var h = pCompHarnessed.GetValue(holder);
            if (h == null) return;
            if (mBlockReason != null && !string.IsNullOrEmpty(mBlockReason.Invoke(h, null) as string)) return;
            mUnharness.Invoke(h, null);
        }
    }

    // =========================================================================
    // Row 66. Imperial Knights (toxicbuckle565.imperialknightsoftherim)
    //         Patch_SearchlightGizmo writes CompKnightHead.lightsOn locally.
    // =========================================================================
    [MpCompatFor("toxicbuckle565.imperialknightsoftherim")]
    internal class VladL2_ImperialKnightsSearchlight
    {
        private const string Tag = "[MPCompat - VladL2 KnightSearchlight] ";
        private static Type tCompHead;
        private static FieldInfo fLightsOn;

        public VladL2_ImperialKnightsSearchlight(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_ImperialKnightsSearchlight);
                tCompHead = AccessTools.TypeByName("LIK.CompKnightHead");
                var tPatch = AccessTools.TypeByName("LIK.Patch_SearchlightGizmo");
                fLightsOn = tCompHead == null ? null : AccessTools.Field(tCompHead, "lightsOn");
                var mPost = tPatch == null ? null : AccessTools.DeclaredMethod(tPatch, "Postfix");
                if (mPost != null && fLightsOn != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncSetSearchlight)).CancelIfAnyArgNull();
                    h.Patch(mPost, postfix: new HarmonyMethod(me, nameof(PostSearchlightGizmo)) { priority = Priority.Last });
                    Log.Message($"{Tag}Patched Patch_SearchlightGizmo -> SyncSetSearchlight (Row 66).");
                }
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PostSearchlightGizmo(Pawn __0, ref IEnumerable<Gizmo> __1)
        {
            if (!MP.IsInMultiplayer || __0 == null || __1 == null) return;
            var comp = Track2UiLog.FindCompByType(__0, tCompHead);
            if (comp == null) return;
            var list = __1 as List<Gizmo> ?? __1.ToList();
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is Command_Toggle ct && ct.defaultLabel == "Searchlight")
                {
                    ct.toggleAction = () => SyncSetSearchlight(comp, !(bool)fLightsOn.GetValue(comp));
                }
            }
            __1 = list;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetSearchlight(ThingComp comp, bool on)
        {
            if (comp?.parent != null && !comp.parent.Destroyed && tCompHead.IsInstanceOfType(comp))
                fLightsOn.SetValue(comp, on);
        }
    }

    // =========================================================================
    // Row 67. Mankinds Finest (phonicmas.rimdark.mankindsfinest)
    //         Genes40kUtils.InspectPrimarchEmbryoGenes & InspectGeneseedVialGenes
    //         generate and destroy a real Pawn (burning Rand + UniqueIDsManager +
    //         potentially discarding a live WorldPawn) from a UI inspect click.
    //         Replace with pure GeneSet local viewer Window in MP.
    // =========================================================================
    [MpCompatFor("phonicmas.rimdark.mankindsfinest")]
    internal class VladL2_MankindsFinestInspect
    {
        private const string Tag = "[MPCompat - VladL2 MankindsFinest] ";
        private static FieldInfo fBirthGenes, fVialXenotype, fVialExtraGene;
        private static PropertyInfo pPrimarchGenes, pVialGeneSet;

        public VladL2_MankindsFinestInspect(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_MankindsFinestInspect);
                var utilsT = AccessTools.TypeByName("Genes40k.Genes40kUtils");
                var embryoT = AccessTools.TypeByName("Genes40k.PrimarchEmbryo");
                var vialT = AccessTools.TypeByName("Genes40k.GeneseedVial");
                if (utilsT == null) return;

                int patched = 0;
                if (embryoT != null)
                {
                    fBirthGenes = AccessTools.Field(embryoT, "birthGenes");
                    pPrimarchGenes = AccessTools.Property(embryoT, "PrimarchGenes");
                    var mEmb = AccessTools.DeclaredMethod(utilsT, "InspectPrimarchEmbryoGenes", new[] { embryoT });
                    if (mEmb != null)
                    {
                        h.Patch(mEmb, prefix: new HarmonyMethod(me, nameof(PreInspectEmbryo)) { priority = Priority.First });
                        patched++;
                    }
                }
                if (vialT != null)
                {
                    pVialGeneSet = AccessTools.Property(vialT, "GeneSet");
                    fVialXenotype = AccessTools.Field(vialT, "xenotype");
                    fVialExtraGene = AccessTools.Field(vialT, "extraGeneFromMaterial");
                    var mVial = AccessTools.DeclaredMethod(utilsT, "InspectGeneseedVialGenes", new[] { vialT });
                    if (mVial != null)
                    {
                        h.Patch(mVial, prefix: new HarmonyMethod(me, nameof(PreInspectVial)) { priority = Priority.First });
                        patched++;
                    }
                }
                Log.Message($"{Tag}Patched {patched}/2 pure GeneSet inspect viewers (Row 67).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreInspectEmbryo(Thing __0)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__0 == null) return false;
            var gs = new GeneSet();
            AddGenesFrom(gs, fBirthGenes?.GetValue(__0) as GeneSet);
            AddGenesFrom(gs, pPrimarchGenes?.GetValue(__0) as GeneSet);
            Find.WindowStack?.Add(new Dialog_PureGeneSetView(__0.LabelCap, gs));
            return false;
        }

        private static bool PreInspectVial(Thing __0)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__0 == null) return false;
            var gs = new GeneSet();
            AddGenesFrom(gs, pVialGeneSet?.GetValue(__0) as GeneSet);
            if (fVialExtraGene?.GetValue(__0) is GeneDef extra)
                gs.AddGene(extra);
            var xeno = fVialXenotype?.GetValue(__0) as XenotypeDef;
            string title = xeno != null ? $"{__0.LabelCap} ({xeno.LabelCap})" : __0.LabelCap;
            Find.WindowStack?.Add(new Dialog_PureGeneSetView(title, gs));
            return false;
        }

        private static void AddGenesFrom(GeneSet dst, GeneSet src)
        {
            if (src?.GenesListForReading == null) return;
            for (int i = 0; i < src.GenesListForReading.Count; i++)
            {
                var g = src.GenesListForReading[i];
                if (g != null && !dst.GenesListForReading.Contains(g))
                    dst.AddGene(g);
            }
        }

        private sealed class Dialog_PureGeneSetView : Window
        {
            private readonly string title;
            private readonly GeneSet geneSet;
            private Vector2 scrollPosition;
            private Vector2 contentSize;

            public override Vector2 InitialSize => new Vector2(736f, 700f);

            public Dialog_PureGeneSetView(string title, GeneSet geneSet)
            {
                this.title = title;
                this.geneSet = geneSet;
                doCloseX = true;
                doCloseButton = true;
                closeOnClickedOutside = true;
                absorbInputAroundWindow = true;
            }

            public override void DoWindowContents(Rect inRect)
            {
                Text.Font = GameFont.Medium;
                Widgets.Label(new Rect(inRect.x, inRect.y, inRect.width, 35f), title);
                Text.Font = GameFont.Small;
                var body = new Rect(inRect.x, inRect.y + 40f, inRect.width, inRect.height - 85f);
                GeneUIUtility.DrawGenesInfo(body, null, InitialSize.y, ref contentSize, ref scrollPosition, geneSet);
            }
        }
    }

    // =========================================================================
    // Row 70. Alpha Genes (sarg.alphagenes)
    //         AlphaMemes.Dialog_ChooseAndRemoveGene, Dialog_EndogeneToXenogene,
    //         Dialog_XenogeneToEndogene open on all PCs and mutate genes/filth/tool
    //         on clicker only. Host-only UI + SyncAlphaGeneTool.
    // =========================================================================
    [MpCompatFor("sarg.alphagenes")]
    internal class VladL2_AlphaGenesDialogs
    {
        private const string Tag = "[MPCompat - VladL2 AlphaGenes] ";
        private static Type tRemove, tEndoToXeno, tXenoToEndo;
        private static FieldInfo fComaHediffDef, fAgSettings, fComaSetting;

        public VladL2_AlphaGenesDialogs(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_AlphaGenesDialogs);
                tRemove = AccessTools.TypeByName("AlphaMemes.Dialog_ChooseAndRemoveGene");
                tEndoToXeno = AccessTools.TypeByName("AlphaMemes.Dialog_EndogeneToXenogene");
                tXenoToEndo = AccessTools.TypeByName("AlphaMemes.Dialog_XenogeneToEndogene");

                var tIntDef = AccessTools.TypeByName("AlphaGenes.InternalDefOf");
                fComaHediffDef = tIntDef == null ? null : AccessTools.Field(tIntDef, "AG_GeneRemovalComa");
                var tAgMod = AccessTools.TypeByName("AlphaGenes.AlphaGenes_Mod");
                fAgSettings = tAgMod == null ? null : AccessTools.Field(tAgMod, "settings");
                fComaSetting = fAgSettings == null ? null : AccessTools.Field(fAgSettings.FieldType, "AG_GeneRemovalComa");

                int patched = 0;
                MP.RegisterSyncMethod(me, nameof(SyncAlphaGeneTool)).CancelIfAnyArgNull();
                var targets = new[] { tRemove, tEndoToXeno, tXenoToEndo };
                for (int i = 0; i < targets.Length; i++)
                {
                    if (targets[i] == null) continue;
                    var mDraw = AccessTools.DeclaredMethod(targets[i], "DoWindowContents", new[] { typeof(Rect) });
                    if (mDraw != null)
                    {
                        h.Patch(mDraw, prefix: new HarmonyMethod(me, nameof(PreDrawAlphaGeneDialog)) { priority = Priority.First });
                        patched++;
                    }
                }
                Log.Message($"{Tag}Patched {patched}/3 Alpha Genes dialogs (Row 70).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreDrawAlphaGeneDialog(Window __instance, Rect inRect)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            if (!MP.IsHosting)
            {
                __instance.Close(false);
                return false;
            }
            var t = __instance.GetType();
            int mode = t == tRemove ? 0 : (t == tEndoToXeno ? 1 : 2);
            var pawn = AccessTools.Field(t, "pawn")?.GetValue(__instance) as Pawn;
            var tool = AccessTools.Field(t, "tool")?.GetValue(__instance) as Thing;
            var genes = AccessTools.Field(t, "genes")?.GetValue(__instance) as List<GeneDef>;
            var fScroll = AccessTools.Field(t, "scrollPosition");
            var fCols = AccessTools.Field(t, "columnCount");
            if (pawn?.genes == null || tool == null || genes == null || fScroll == null) return false;

            int cols = fCols != null ? Math.Max(1, (int)fCols.GetValue(__instance)) : 10;
            Vector2 scrollPos = (Vector2)fScroll.GetValue(__instance);

            Text.Font = GameFont.Small;
            Rect outRect = new Rect(inRect);
            outRect.yMin += 30f;
            outRect.yMax -= 40f;
            string headerKey = mode == 0 ? "AG_ChooseGeneToRemove" : (mode == 1 ? "AG_ChooseGeneToXenogene" : "AG_ChooseGeneToEndogene");
            Widgets.Label(new Rect(0f, 10f, 400f, 30f), headerKey.Translate());
            Rect viewRect = new Rect(0f, 30f, outRect.width - 16f, (genes.Count / cols) * 64 + 164);
            Widgets.BeginScrollView(outRect, ref scrollPos, viewRect);
            for (int i = 0; i < genes.Count; i++)
            {
                var g = genes[i];
                if (g == null) continue;
                Rect r = new Rect(64 * (i % cols) + 10, 64 * (i / cols) + 100, 64f, 64f);
                GUI.DrawTexture(r, g.Icon, ScaleMode.StretchToFill, true, 0f, g.IconColor, 0f, 0f);
                if (Widgets.ButtonInvisible(r))
                {
                    bool hostApplyComa = true;
                    var settings = fAgSettings?.GetValue(null);
                    if (settings != null && fComaSetting != null)
                        hostApplyComa = (bool)fComaSetting.GetValue(settings);
                    SyncAlphaGeneTool(pawn, tool, g, mode, hostApplyComa);
                    __instance.Close();
                    break;
                }
                TooltipHandler.TipRegion(r, g.LabelCap);
            }
            Widgets.EndScrollView();
            fScroll.SetValue(__instance, scrollPos);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncAlphaGeneTool(Pawn pawn, Thing tool, GeneDef geneDef, int mode, bool applyComa)
        {
            if (pawn == null || pawn.Destroyed || pawn.genes == null || tool == null || tool.Destroyed || geneDef == null)
                return;

            if (pawn.Spawned && pawn.Map != null)
            {
                for (int j = 0; j < 20; j++)
                {
                    if (CellFinder.TryFindRandomReachableCellNearPosition(pawn.Position, pawn.Position, pawn.Map, 2f, TraverseParms.For(TraverseMode.NoPassClosedDoors), null, null, out var cell))
                        FilthMaker.TryMakeFilth(cell, pawn.Map, ThingDefOf.Filth_Blood);
                }
            }

            var comaDef = fComaHediffDef?.GetValue(null) as HediffDef;
            if (comaDef != null && pawn.health?.hediffSet?.GetFirstHediffOfDef(comaDef) != null)
                return;

            if (applyComa && comaDef != null)
                pawn.health?.AddHediff(comaDef);

            if (mode == 0)
            {
                var g = pawn.genes.GetGene(geneDef);
                if (g != null) pawn.genes.RemoveGene(g);
            }
            else if (mode == 1)
            {
                var endo = pawn.genes.Endogenes?.FirstOrDefault(x => x.def == geneDef);
                if (endo != null)
                {
                    pawn.genes.RemoveGene(endo);
                    pawn.genes.AddGene(geneDef, xenogene: true);
                }
            }
            else if (mode == 2)
            {
                var xeno = pawn.genes.Xenogenes?.FirstOrDefault(x => x.def == geneDef);
                if (xeno != null)
                {
                    pawn.genes.RemoveGene(xeno);
                    pawn.genes.AddGene(geneDef, xenogene: false);
                }
            }

            if (!tool.Destroyed)
                tool.Destroy();
        }
    }

    // =========================================================================
    // Row 72. Ancot Library / Milira (Ancot.AncotLibrary)
    //         CompCommandPivot.CompGetGizmosExtra toggles sortie and updates
    //         CompCommandTerminal.sortie_Terminal on clicker only.
    // =========================================================================
    [MpCompatFor("Ancot.AncotLibrary")]
    internal class VladL2_AncotCommandPivot
    {
        private const string Tag = "[MPCompat - VladL2 AncotPivot] ";
        private static Type tPivot, tCarrier, tTerminal;
        private static FieldInfo fSortie, fSpawnedPawns, fSortieTerminal;

        public VladL2_AncotCommandPivot(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_AncotCommandPivot);
                tPivot = AccessTools.TypeByName("AncotLibrary.CompCommandPivot");
                tCarrier = AccessTools.TypeByName("AncotLibrary.CompMechCarrier_Custom");
                tTerminal = AccessTools.TypeByName("AncotLibrary.CompCommandTerminal");
                if (tPivot == null) return;

                fSortie = AccessTools.Field(tPivot, "sortie");
                fSpawnedPawns = tCarrier == null ? null : AccessTools.Field(tCarrier, "spawnedPawns");
                fSortieTerminal = tTerminal == null ? null : AccessTools.Field(tTerminal, "sortie_Terminal");
                var mGiz = AccessTools.DeclaredMethod(tPivot, "CompGetGizmosExtra");
                if (mGiz != null && fSortie != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncToggleSortie)).CancelIfAnyArgNull();
                    h.Patch(mGiz, postfix: new HarmonyMethod(me, nameof(PostPivotGizmos)));
                    Log.Message($"{Tag}Patched CompCommandPivot.CompGetGizmosExtra sortie toggle (Row 72).");
                }
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static IEnumerable<Gizmo> PostPivotGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            if (__result == null) yield break;
            if (!MP.IsInMultiplayer || __instance?.parent == null)
            {
                foreach (var g in __result) yield return g;
                yield break;
            }
            var pivot = __instance;
            foreach (var g in __result)
            {
                if (g is Command_Action ca && ca.action != null &&
                    (ca.defaultLabel == null || !ca.defaultLabel.StartsWith("DEV:")) &&
                    (ca.action.Method?.DeclaringType == tPivot || ca.action.Method?.DeclaringType?.DeclaringType == tPivot))
                {
                    ca.action = () => SyncToggleSortie(pivot);
                }
                yield return g;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncToggleSortie(ThingComp pivot)
        {
            if (pivot?.parent == null || pivot.parent.Destroyed || !tPivot.IsInstanceOfType(pivot)) return;
            bool next = !(bool)fSortie.GetValue(pivot);
            fSortie.SetValue(pivot, next);
            if (tCarrier != null && fSpawnedPawns != null && tTerminal != null && fSortieTerminal != null)
            {
                var carrier = Track2UiLog.FindCompByType(pivot.parent, tCarrier);
                var pawns = carrier == null ? null : fSpawnedPawns.GetValue(carrier) as IList;
                if (pawns != null)
                {
                    for (int i = 0; i < pawns.Count; i++)
                    {
                        if (pawns[i] is ThingWithComps twc)
                        {
                            var term = Track2UiLog.FindCompByType(twc, tTerminal);
                            if (term != null) fSortieTerminal.SetValue(term, next);
                        }
                    }
                }
            }
        }
    }

    // =========================================================================
    // Rows 73 & 74. EBSG Framework (ebsg.framework)
    //   Row 73: CompUsable_HediffModule.StartModuleJob writes ownerHediff/usedSlot locally
    //   Row 74: Command_AbilityAutocastToggle right-click flips toggle.autocast locally
    // =========================================================================
    [MpCompatFor("ebsg.framework")]
    internal class VladL2_EbsgFramework
    {
        private const string Tag = "[MPCompat - VladL2 EBSG] ";
        private static FieldInfo fModOwnerHediff, fModOwnerComp, fModUsedSlot, fSlotId;
        private static MethodInfo mTryStartUseJob;
        private static FieldInfo fCmdToggle, fToggleAutocast;

        public VladL2_EbsgFramework(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_EbsgFramework);
                int patched = 0;

                // Row 73
                var tUsable = AccessTools.TypeByName("EBSGFramework.CompUsable_HediffModule");
                var tEffect = AccessTools.TypeByName("EBSGFramework.CompUseEffect_HediffModule");
                var tSlot = AccessTools.TypeByName("EBSGFramework.ModuleSlot");
                if (tUsable != null && tEffect != null)
                {
                    fModOwnerHediff = AccessTools.Field(tEffect, "ownerHediff");
                    fModOwnerComp = AccessTools.Field(tEffect, "ownerComp");
                    fModUsedSlot = AccessTools.Field(tEffect, "usedSlot");
                    fSlotId = tSlot == null ? null : AccessTools.Field(tSlot, "slotID");
                    mTryStartUseJob = AccessTools.Method(typeof(CompUsable), nameof(CompUsable.TryStartUseJob));
                    var mStart = AccessTools.DeclaredMethod(tUsable, "StartModuleJob");
                    if (mStart != null && fModOwnerHediff != null && fModUsedSlot != null && mTryStartUseJob != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncStartModuleJob)).CancelIfAnyArgNull();
                        h.Patch(mStart, prefix: new HarmonyMethod(me, nameof(PreStartModuleJob)) { priority = Priority.First });
                        patched++;
                    }
                }

                // Row 74
                var tCmdAuto = AccessTools.TypeByName("EBSGFramework.Command_AbilityAutocastToggle");
                var tCompAuto = AccessTools.TypeByName("EBSGFramework.CompAbilityEffect_AutocastToggle");
                if (tCmdAuto != null && tCompAuto != null)
                {
                    fCmdToggle = AccessTools.Field(tCmdAuto, "toggle");
                    fToggleAutocast = AccessTools.Field(tCompAuto, "autocast");
                    var mProc = AccessTools.DeclaredMethod(tCmdAuto, "ProcessInput", new[] { typeof(Event) });
                    if (mProc != null && fCmdToggle != null && fToggleAutocast != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncSetAutocast)).CancelIfAnyArgNull();
                        h.Patch(mProc, prefix: new HarmonyMethod(me, nameof(PreAutocastProcessInput)) { priority = Priority.First });
                        patched++;
                    }
                }
                Log.Message($"{Tag}Patched {patched}/2 EBSG Framework hooks (Rows 73 & 74).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreStartModuleJob(ThingComp __instance, Pawn pawn, HediffComp modular, ThingComp parentComp, object slot, bool forced)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            if (__instance == null || pawn == null || modular?.parent == null || parentComp == null || slot == null) return false;
            string slotId = fSlotId?.GetValue(slot) as string ?? "";
            SyncStartModuleJob(__instance, pawn, modular.parent, parentComp, slotId, forced);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncStartModuleJob(ThingComp usableComp, Pawn pawn, Hediff ownerHediff, ThingComp effectComp, string slotId, bool forced)
        {
            if (usableComp?.parent == null || usableComp.parent.Destroyed || pawn == null || pawn.Destroyed || effectComp == null) return;
            fModOwnerHediff.SetValue(effectComp, ownerHediff as HediffWithComps);
            fModOwnerComp?.SetValue(effectComp, null);
            fModUsedSlot.SetValue(effectComp, slotId);
            if (usableComp is CompUsable cu)
                cu.TryStartUseJob(pawn, null, forced);
        }

        private static bool PreAutocastProcessInput(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            var ev = Event.current;
            if (ev == null || ev.button != 1) return true;
            var toggle = fCmdToggle.GetValue(__instance) as AbilityComp;
            if (toggle == null) return true;
            bool next = !(bool)fToggleAutocast.GetValue(toggle);
            SyncSetAutocast(toggle, next);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetAutocast(AbilityComp toggle, bool val)
        {
            if (toggle != null) fToggleAutocast.SetValue(toggle, val);
        }
    }

    // =========================================================================
    // Rows 75 & 84. Vanilla Expanded Framework (oskarpotocki.vanillafactionsexpanded.core)
    //   Row 75: VEF.AnimalBehaviours.CompCorpseDecayer, CompDigWhenHungry, CompGasProducer switches
    //   Row 84: VEF.Buildings.CompRefuelable_DualFuel & Gizmo_SetSecondaryFuelLevel
    // =========================================================================
    [MpCompatFor("OskarPotocki.VanillaFactionsExpanded.Core")]
    internal class VladL2_VefAnimalAndDualFuel
    {
        private const string Tag = "[MPCompat - VladL2 VEF] ";

        // Row 75
        private static Type tDecayer, tDig, tGas;
        private static FieldInfo fDecayingOn, fDiggingOn, fProductionOn;

        // Row 84
        private static Type tDualFuel;
        private static FieldInfo fDualAllowAuto, fGizRefuelable;
        private static ISyncField syncDualAuto, syncDualTarget;

        public VladL2_VefAnimalAndDualFuel(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_VefAnimalAndDualFuel);
                int patched = 0;

                // Row 75
                tDecayer = AccessTools.TypeByName("VEF.AnimalBehaviours.CompCorpseDecayer");
                tDig = AccessTools.TypeByName("VEF.AnimalBehaviours.CompDigWhenHungry");
                tGas = AccessTools.TypeByName("VEF.AnimalBehaviours.CompGasProducer");
                fDecayingOn = tDecayer == null ? null : AccessTools.Field(tDecayer, "decayingOn");
                fDiggingOn = tDig == null ? null : AccessTools.Field(tDig, "diggingOn");
                fProductionOn = tGas == null ? null : AccessTools.Field(tGas, "productionOn");

                MP.RegisterSyncMethod(me, nameof(SyncVefAnimalToggle)).CancelIfAnyArgNull();
                if (tDecayer != null && fDecayingOn != null)
                {
                    var m = AccessTools.DeclaredMethod(tDecayer, "CompGetGizmosExtra");
                    if (m != null) { h.Patch(m, postfix: new HarmonyMethod(me, nameof(PostAnimalGizmos))); patched++; }
                }
                if (tDig != null && fDiggingOn != null)
                {
                    var m = AccessTools.DeclaredMethod(tDig, "CompGetGizmosExtra");
                    if (m != null) { h.Patch(m, postfix: new HarmonyMethod(me, nameof(PostAnimalGizmos))); patched++; }
                }
                if (tGas != null && fProductionOn != null)
                {
                    var m = AccessTools.DeclaredMethod(tGas, "CompGetGizmosExtra");
                    if (m != null) { h.Patch(m, postfix: new HarmonyMethod(me, nameof(PostAnimalGizmos))); patched++; }
                }

                // Row 84: CompRefuelable_DualFuel & Gizmo_SetSecondaryFuelLevel
                tDualFuel = AccessTools.TypeByName("VEF.Buildings.CompRefuelable_DualFuel");
                var tDualGiz = AccessTools.TypeByName("VEF.Buildings.Gizmo_SetSecondaryFuelLevel");
                if (tDualFuel != null)
                {
                    fDualAllowAuto = AccessTools.Field(tDualFuel, "allowAutoRefuelSecondary");
                    syncDualAuto = MP.RegisterSyncField(tDualFuel, "allowAutoRefuelSecondary").SetBufferChanges();
                    syncDualTarget = MP.RegisterSyncField(tDualFuel, "SecondaryTargetFuelLevel").SetBufferChanges();
                    if (tDualGiz != null)
                    {
                        fGizRefuelable = AccessTools.Field(tDualGiz, "refuelable");
                        var mGizGui = AccessTools.DeclaredMethod(tDualGiz, "GizmoOnGUI");
                        if (mGizGui != null && fGizRefuelable != null)
                        {
                            h.Patch(mGizGui,
                                prefix: new HarmonyMethod(me, nameof(PreDualFuelGizmoOnGui)),
                                finalizer: new HarmonyMethod(me, nameof(FinDualFuelGizmoOnGui)));
                            patched++;
                        }
                    }
                    var mDualGizmos = AccessTools.DeclaredMethod(tDualFuel, "CompGetGizmosExtra");
                    if (mDualGizmos != null && fDualAllowAuto != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncDualFuelAutoRefuel)).CancelIfAnyArgNull();
                        h.Patch(mDualGizmos, postfix: new HarmonyMethod(me, nameof(PostDualFuelGizmos)));
                        patched++;
                    }
                }
                Log.Message($"{Tag}Patched {patched}/5 VEF Animal & DualFuel hooks (Rows 75 & 84).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static IEnumerable<Gizmo> PostAnimalGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            if (__result == null) yield break;
            if (!MP.IsInMultiplayer || __instance?.parent == null)
            {
                foreach (var g in __result) yield return g;
                yield break;
            }
            var comp = __instance;
            var ct = comp.GetType();
            int which = ct == tDecayer ? 0 : (ct == tDig ? 1 : (ct == tGas ? 2 : -1));
            FieldInfo f = which == 0 ? fDecayingOn : (which == 1 ? fDiggingOn : (which == 2 ? fProductionOn : null));
            foreach (var g in __result)
            {
                if (which >= 0 && f != null && g is Command_Action ca && ca.action != null &&
                    (ca.defaultLabel == null || !ca.defaultLabel.StartsWith("DEV:")) &&
                    (ca.action.Method?.DeclaringType == ct || ca.action.Method?.DeclaringType?.DeclaringType == ct))
                {
                    ca.action = () => SyncVefAnimalToggle(comp, which, !(bool)f.GetValue(comp));
                }
                yield return g;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncVefAnimalToggle(ThingComp comp, int which, bool val)
        {
            if (comp?.parent == null || comp.parent.Destroyed) return;
            if (which == 0 && tDecayer.IsInstanceOfType(comp)) fDecayingOn.SetValue(comp, val);
            else if (which == 1 && tDig.IsInstanceOfType(comp)) fDiggingOn.SetValue(comp, val);
            else if (which == 2 && tGas.IsInstanceOfType(comp)) fProductionOn.SetValue(comp, val);
        }

        private static void PreDualFuelGizmoOnGui(object __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance == null) return;
            var comp = fGizRefuelable.GetValue(__instance);
            if (comp == null) return;
            MP.WatchBegin();
            syncDualAuto.Watch(comp);
            syncDualTarget.Watch(comp);
            __state = true;
        }

        private static void FinDualFuelGizmoOnGui(bool __state)
        {
            if (__state) MP.WatchEnd();
        }

        private static IEnumerable<Gizmo> PostDualFuelGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            if (__result == null) yield break;
            if (!MP.IsInMultiplayer || __instance?.parent == null)
            {
                foreach (var g in __result) yield return g;
                yield break;
            }
            var comp = __instance;
            foreach (var g in __result)
            {
                if (g is Command_Toggle ct && ct.toggleAction != null &&
                    (ct.toggleAction.Method?.DeclaringType == tDualFuel || ct.toggleAction.Method?.DeclaringType?.DeclaringType == tDualFuel))
                {
                    ct.toggleAction = () => SyncDualFuelAutoRefuel(comp, !(bool)fDualAllowAuto.GetValue(comp));
                }
                yield return g;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncDualFuelAutoRefuel(ThingComp comp, bool val)
        {
            if (comp?.parent != null && !comp.parent.Destroyed && tDualFuel.IsInstanceOfType(comp))
                fDualAllowAuto.SetValue(comp, val);
        }
    }

    // =========================================================================
    // Row 76. Apex Mechanoids (mortis.apexmechanoids)
    //         FloatMenuOptionProvider_TinkerRepair.MakeRepairOption mutates jobQueue
    //         directly and reads QueueOrder.IsDownEvent when holding for repair.
    // =========================================================================
    [MpCompatFor("mortis.apexmechanoids")]
    internal class VladL2_ApexMechanoidsTinker
    {
        private const string Tag = "[MPCompat - VladL2 ApexTinker] ";
        private static Type tDriverRepair;
        private static MethodInfo mIsHolding;

        public VladL2_ApexMechanoidsTinker(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_ApexMechanoidsTinker);
                var provT = AccessTools.TypeByName("ApexMechanoids.FloatMenuOptionProvider_TinkerRepair");
                tDriverRepair = AccessTools.TypeByName("ApexMechanoids.JobDriver_ApexRepairMech");
                mIsHolding = tDriverRepair == null ? null : AccessTools.DeclaredMethod(tDriverRepair, "IsHoldingForRepair", new[] { typeof(Pawn) });
                var mMake = provT == null ? null : AccessTools.DeclaredMethod(provT, "MakeRepairOption", new[] { typeof(Pawn), typeof(Thing), typeof(JobDef) });
                if (mMake != null && tDriverRepair != null && mIsHolding != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncTinkerRepairOrder)).CancelIfAnyArgNull();
                    h.Patch(mMake, postfix: new HarmonyMethod(me, nameof(PostMakeRepairOption)));
                    Log.Message($"{Tag}Patched FloatMenuOptionProvider_TinkerRepair.MakeRepairOption (Row 76).");
                }
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PostMakeRepairOption(Pawn tinker, Thing target, JobDef jobDef, FloatMenuOption __result)
        {
            if (!MP.IsInMultiplayer || __result?.action == null || tinker == null || target == null || jobDef == null) return;
            __result.action = () =>
            {
                bool queueOrder = KeyBindingDefOf.QueueOrder.IsDownEvent;
                SyncTinkerRepairOrder(tinker, target, jobDef, queueOrder);
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncTinkerRepairOrder(Pawn tinker, Thing target, JobDef jobDef, bool queueOrder)
        {
            if (tinker == null || tinker.Destroyed || !tinker.Spawned || tinker.jobs == null || target == null || target.Destroyed || jobDef == null)
                return;
            Job job = JobMaker.MakeJob(jobDef, target);
            job.playerForced = true;
            bool holding = target is Pawn tp && tp.jobs?.curDriver != null &&
                           tDriverRepair.IsInstanceOfType(tp.jobs.curDriver) &&
                           (bool)mIsHolding.Invoke(tp.jobs.curDriver, new object[] { tinker });
            if (!holding)
            {
                tinker.jobs.TryTakeOrderedJob(job, JobTag.Misc, queueOrder);
                return;
            }
            JobQueue jq = tinker.jobs.jobQueue;
            for (int i = 0; i < jq.Count; i++)
            {
                Job j2 = jq[i].job;
                if (j2.def == jobDef && j2.targetA.Thing == target)
                {
                    j2.playerForced = true;
                    if (i > 0 && !queueOrder)
                    {
                        jq.Extract(j2);
                        jq.EnqueueFirst(j2, JobTag.Misc);
                    }
                    return;
                }
            }
            if (job.TryMakePreToilReservations(tinker, errorOnFailed: false))
            {
                if (queueOrder) jq.EnqueueLast(job, JobTag.Misc);
                else jq.EnqueueFirst(job, JobTag.Misc);
            }
        }
    }

    // =========================================================================
    // Row 77. [AV] Mechanoid Skins (veltaris.mechanoidskins)
    //         Dialog_ShowSkinChangeWindow.ColorBoxDef & ColorBoxIdeoDef mutate
    //         overseer.story.favoriteColor and overseer.Ideo.colorDef unsynced.
    // =========================================================================
    [MpCompatFor("veltaris.mechanoidskins")]
    internal class VladL2_AvMechanoidSkinsColor
    {
        private const string Tag = "[MPCompat - VladL2 AVMechSkins] ";
        private static FieldInfo fDlgPawn;

        public VladL2_AvMechanoidSkinsColor(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_AvMechanoidSkinsColor);
                var dlgT = AccessTools.TypeByName("AV_MechanoidSkins.Dialog_ShowSkinChangeWindow");
                if (dlgT == null) return;
                fDlgPawn = AccessTools.Field(dlgT, "pawn");
                var mDef = AccessTools.DeclaredMethod(dlgT, "ColorBoxDef");
                var mIdeo = AccessTools.DeclaredMethod(dlgT, "ColorBoxIdeoDef");
                int patched = 0;
                if (mDef != null && fDlgPawn != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncSetOverseerFavColor)).CancelIfAnyArgNull();
                    h.Patch(mDef, prefix: new HarmonyMethod(me, nameof(PreColorBoxDef)), postfix: new HarmonyMethod(me, nameof(PostColorBoxDef)));
                    patched++;
                }
                if (mIdeo != null && fDlgPawn != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncSetIdeoColor)).CancelIfAnyArgNull();
                    h.Patch(mIdeo, prefix: new HarmonyMethod(me, nameof(PreColorBoxIdeo)), postfix: new HarmonyMethod(me, nameof(PostColorBoxIdeo)));
                    patched++;
                }
                Log.Message($"{Tag}Patched {patched}/2 Dialog_ShowSkinChangeWindow color hooks (Row 77).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PreColorBoxDef(object __instance, out (Pawn overseer, ColorDef prev) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance == null) return;
            var ov = (fDlgPawn.GetValue(__instance) as Pawn)?.GetOverseer();
            if (ov?.story != null) __state = (ov, ov.story.favoriteColor);
        }

        private static void PostColorBoxDef((Pawn overseer, ColorDef prev) __state)
        {
            if (!MP.IsInMultiplayer || __state.overseer?.story == null) return;
            var now = __state.overseer.story.favoriteColor;
            if (now != __state.prev && now != null)
            {
                __state.overseer.story.favoriteColor = __state.prev;
                SyncSetOverseerFavColor(__state.overseer, now);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetOverseerFavColor(Pawn overseer, ColorDef color)
        {
            if (overseer != null && !overseer.Destroyed && overseer.story != null && color != null)
                overseer.story.favoriteColor = color;
        }

        private static void PreColorBoxIdeo(object __instance, out (Ideo ideo, ColorDef prev) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance == null) return;
            var ideo = (fDlgPawn.GetValue(__instance) as Pawn)?.GetOverseer()?.Ideo;
            if (ideo != null) __state = (ideo, ideo.colorDef);
        }

        private static void PostColorBoxIdeo((Ideo ideo, ColorDef prev) __state)
        {
            if (!MP.IsInMultiplayer || __state.ideo == null) return;
            var now = __state.ideo.colorDef;
            if (now != __state.prev && now != null)
            {
                __state.ideo.colorDef = __state.prev;
                SyncSetIdeoColor(__state.ideo, now);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetIdeoColor(Ideo ideo, ColorDef color)
        {
            if (ideo != null && color != null)
                ideo.colorDef = color;
        }
    }

    // =========================================================================
    // Row 82. Grenade Sacrifice (legator.grenadesacrifice)
    //         Mod's own MultiplayerCompat asks for MP.enabled as a property
    //         (it is a field), so PullPinUtility.SyncedPullPin was never registered.
    // =========================================================================
    [MpCompatFor("legator.grenadesacrifice")]
    internal class VladL2_GrenadeSacrifice
    {
        private const string Tag = "[MPCompat - VladL2 GrenadeSacrifice] ";

        public VladL2_GrenadeSacrifice(ModContentPack mod)
        {
            try
            {
                var m = AccessTools.DeclaredMethod("GrenadeSacrifice.PullPinUtility:SyncedPullPin", new[] { typeof(Pawn), typeof(int) });
                if (m != null)
                {
                    MP.RegisterSyncMethod(m).CancelIfAnyArgNull();
                    Log.Message($"{Tag}Registered PullPinUtility.SyncedPullPin (Row 82).");
                }
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }
    }

    // =========================================================================
    // Row 85. Eccentric Tech - Defense Grid (aelanna.eccentrictech.defensegrid)
    //         CompDismantlable.AssignDismantleJob calls StartJob directly.
    // =========================================================================
    [MpCompatFor("Aelanna.EccentricTech.DefenseGrid")]
    internal class VladL2_EccentricDefenseGridDismantle
    {
        private const string Tag = "[MPCompat - VladL2 EccentricDismantle] ";

        public VladL2_EccentricDefenseGridDismantle(ModContentPack mod)
        {
            try
            {
                var m = AccessTools.DeclaredMethod("EccentricDefenseGrid.CompDismantlable:AssignDismantleJob", new[] { typeof(Pawn) });
                if (m != null)
                {
                    MP.RegisterSyncMethod(m).CancelIfAnyArgNull();
                    Log.Message($"{Tag}Registered CompDismantlable.AssignDismantleJob (Row 85).");
                }
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }
    }

    // =========================================================================
    // Row 86. Gastronomy (orion.gastronomy)
    //         ITab_Register_Restaurant.DrawDebts debt click zeroes debt.amount locally.
    // =========================================================================
    [MpCompatFor("Orion.Gastronomy")]
    internal class VladL2_GastronomyDebts
    {
        private const string Tag = "[MPCompat - VladL2 GastronomyDebts] ";
        private static Type tRestMgr, tDebt;
        private static FieldInfo fTabRestaurant, fMgrRestaurants, fDebtPatron, fDebtAmount, fLambdaDebt, fRestDebtList;
        private static PropertyInfo pRestMap, pRestDebts;
        [ThreadStatic] private static MapComponent activeMgr;
        [ThreadStatic] private static int activeRestIdx;

        public VladL2_GastronomyDebts(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_GastronomyDebts);
                var tabT = AccessTools.TypeByName("Gastronomy.Restaurant.ITab_Register_Restaurant");
                var restT = AccessTools.TypeByName("Gastronomy.Restaurant.RestaurantController");
                tRestMgr = AccessTools.TypeByName("Gastronomy.Restaurant.RestaurantsManager");
                tDebt = AccessTools.TypeByName("Gastronomy.Restaurant.Debt");
                var rDebtT = AccessTools.TypeByName("Gastronomy.Restaurant.RestaurantDebt");
                if (tabT == null || restT == null || tRestMgr == null || tDebt == null || rDebtT == null) return;

                fTabRestaurant = AccessTools.Field(tabT, "restaurant");
                fMgrRestaurants = AccessTools.Field(tRestMgr, "restaurants");
                pRestMap = AccessTools.Property(restT, "Map");
                pRestDebts = AccessTools.Property(restT, "Debts");
                fDebtPatron = AccessTools.Field(tDebt, "patron");
                fDebtAmount = AccessTools.Field(tDebt, "amount");
                fRestDebtList = AccessTools.Field(rDebtT, "debts");

                // Find compiler-generated closure inside ITab_Register_Restaurant that holds a Debt field
                MethodInfo lambdaMethod = null;
                foreach (var nt in tabT.GetNestedTypes(AccessTools.all))
                {
                    var df = nt.GetFields(AccessTools.all).FirstOrDefault(f => f.FieldType == tDebt);
                    if (df != null)
                    {
                        var lm = nt.GetMethods(AccessTools.allDeclared).FirstOrDefault(m => m.GetParameters().Length == 0 && m.ReturnType == typeof(void));
                        if (lm != null) { fLambdaDebt = df; lambdaMethod = lm; break; }
                    }
                }
                var mFillTab = AccessTools.DeclaredMethod(tabT, "FillTab");
                if (mFillTab != null && lambdaMethod != null && fLambdaDebt != null && fTabRestaurant != null &&
                    fMgrRestaurants != null && pRestMap != null && pRestDebts != null && fDebtPatron != null && fDebtAmount != null && fRestDebtList != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncClearGastronomyDebt)).CancelIfAnyArgNull();
                    h.Patch(mFillTab, prefix: new HarmonyMethod(me, nameof(PreFillTabTrack)) { priority = Priority.Low }, finalizer: new HarmonyMethod(me, nameof(FinFillTabTrack)));
                    h.Patch(lambdaMethod, prefix: new HarmonyMethod(me, nameof(PreDebtClearClick)) { priority = Priority.First });
                    Log.Message($"{Tag}Patched ITab_Register_Restaurant.DrawDebts clear-debt click (Row 86).");
                }
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PreFillTabTrack(object __instance)
        {
            activeMgr = null;
            activeRestIdx = -1;
            if (!MP.IsInMultiplayer || __instance == null) return;
            var rest = fTabRestaurant.GetValue(__instance);
            var map = rest == null ? null : pRestMap.GetValue(rest) as Map;
            var mgr = map?.GetComponent(tRestMgr);
            var list = mgr == null ? null : fMgrRestaurants.GetValue(mgr) as IList;
            if (mgr != null && list != null)
            {
                activeMgr = mgr;
                activeRestIdx = list.IndexOf(rest);
            }
        }

        private static void FinFillTabTrack()
        {
            activeMgr = null;
            activeRestIdx = -1;
        }

        private static bool PreDebtClearClick(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || __instance == null) return true;
            if (activeMgr == null || activeRestIdx < 0) return false;
            var debt = fLambdaDebt.GetValue(__instance);
            var patron = debt == null ? null : fDebtPatron.GetValue(debt) as Pawn;
            if (patron != null)
                SyncClearGastronomyDebt(activeMgr, activeRestIdx, patron.thingIDNumber);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncClearGastronomyDebt(MapComponent manager, int restIdx, int patronThingId)
        {
            if (manager == null || restIdx < 0 || !tRestMgr.IsInstanceOfType(manager)) return;
            var list = fMgrRestaurants.GetValue(manager) as IList;
            if (list == null || restIdx >= list.Count) return;
            var rest = list[restIdx];
            var debtsObj = rest == null ? null : pRestDebts.GetValue(rest);
            var debts = debtsObj == null ? null : fRestDebtList.GetValue(debtsObj) as IList;
            if (debts == null) return;
            for (int i = 0; i < debts.Count; i++)
            {
                var d = debts[i];
                var p = d == null ? null : fDebtPatron.GetValue(d) as Pawn;
                if (p != null && p.thingIDNumber == patronThingId)
                {
                    fDebtAmount.SetValue(d, 0f);
                    return;
                }
            }
        }
    }

    // =========================================================================
    // Section D — Settings Pages & One-Time Flags (Rows 90–98, 100)
    // =========================================================================

    // Row 90: ReGrowth 2 (regrowth.botr.core)
    [MpCompatFor("regrowth.botr.core")]
    internal class VladL2_ReGrowthSmartFarmingSettings
    {
        private const string Tag = "[MPCompat - VladL2 ReGrowth] ";

        public VladL2_ReGrowthSmartFarmingSettings(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_ReGrowthSmartFarmingSettings);
                var sfT = AccessTools.TypeByName("ReGrowthCore.ReGrowthCore_SmartFarming");
                if (sfT == null) return;
                int patched = 0;
                var mApply = AccessTools.DeclaredMethod(sfT, "ApplySettings");
                if (mApply != null)
                {
                    h.Patch(mApply, prefix: new HarmonyMethod(me, nameof(BlockInMp)) { priority = Priority.First });
                    patched++;
                }
                var mDo = AccessTools.DeclaredMethod(sfT, "DoSettings");
                if (mDo != null)
                {
                    h.Patch(mDo, prefix: new HarmonyMethod(me, nameof(PreDoSettings)) { priority = Priority.First });
                    patched++;
                }
                Log.Message($"{Tag}Patched {patched}/2 ReGrowthCore_SmartFarming hooks (Row 90).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool BlockInMp() => !MP.IsInMultiplayer;
        private static bool PreDoSettings(object __0, Listing_Standard __1)
        {
            if (!MP.IsInMultiplayer) return true;
            __1?.Label("ReGrowth Smart Farming settings are locked during Multiplayer.");
            return false;
        }
    }

    // Row 91: Smooth Terrain (chaoticenrico.smoothterrain)
    [MpCompatFor("chaoticenrico.smoothterrain")]
    internal class VladL2_SmoothTerrainSettings
    {
        private const string Tag = "[MPCompat - VladL2 SmoothTerrain] ";

        public VladL2_SmoothTerrainSettings(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_SmoothTerrainSettings);
                int patched = 0;
                var mSet = AccessTools.DeclaredMethod("ChaoticEnrico.SmoothTerrain.SmoothTerrainMod:DoSettingsWindowContents", new[] { typeof(Rect) });
                if (mSet != null)
                {
                    h.Patch(mSet, prefix: new HarmonyMethod(me, nameof(PreSettingsLock)) { priority = Priority.First });
                    patched++;
                }
                var nanameT = AccessTools.TypeByName("ChaoticEnrico.SmoothTerrain.NanameBridge");
                if (nanameT != null)
                {
                    foreach (var name in new[] { "SmoothMap", "UnsmoothMap", "ConvertLoadedMapsToPlain", "RestyleLoadedMaps" })
                    {
                        var m = AccessTools.DeclaredMethod(nanameT, name);
                        if (m != null)
                        {
                            h.Patch(m, prefix: new HarmonyMethod(me, nameof(BlockUiInMp)) { priority = Priority.First });
                            patched++;
                        }
                    }
                }
                Log.Message($"{Tag}Patched {patched} SmoothTerrain hooks (Row 91).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreSettingsLock(Rect __0)
        {
            if (!MP.IsInMultiplayer) return true;
            Widgets.Label(__0, "Smooth Terrain settings and map terrain rewrites are locked during Multiplayer.");
            return false;
        }
        private static bool BlockUiInMp() => !(MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand);
    }

    // Row 92: Pacing Manager (ferny.pacingmanager)
    [MpCompatFor("ferny.pacingmanager")]
    internal class VladL2_PacingManagerSettings
    {
        private const string Tag = "[MPCompat - VladL2 PacingManager] ";

        public VladL2_PacingManagerSettings(ModContentPack mod)
        {
            try
            {
                var m = AccessTools.DeclaredMethod("ProgressionPacing.ProgressionPacingMod:DoSettingsWindowContents", new[] { typeof(Rect) });
                if (m != null)
                {
                    MpCompat.harmony.Patch(m, prefix: new HarmonyMethod(typeof(VladL2_PacingManagerSettings), nameof(PreSettingsLock)) { priority = Priority.First });
                    Log.Message($"{Tag}Locked ProgressionPacingMod settings in MP (Row 92).");
                }
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreSettingsLock(Rect __0)
        {
            if (!MP.IsInMultiplayer) return true;
            Widgets.Label(__0, "Pacing Manager settings are locked during Multiplayer.");
            return false;
        }
    }

    // Row 93: Quarry (ogliss.thewhitecrayon.quarry)
    [MpCompatFor("ogliss.thewhitecrayon.quarry")]
    internal class VladL2_QuarryLetterAndSettings
    {
        private const string Tag = "[MPCompat - VladL2 Quarry] ";
        private static FieldInfo fLetterSent;

        public VladL2_QuarryLetterAndSettings(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_QuarryLetterAndSettings);
                int patched = 0;

                var setT = AccessTools.TypeByName("Quarry.QuarrySettings");
                fLetterSent = setT == null ? null : AccessTools.Field(setT, "letterSent");
                var mDestroy = AccessTools.DeclaredMethod("Quarry.Building_Quarry:Destroy", new[] { typeof(DestroyMode) });
                if (mDestroy != null && fLetterSent != null)
                {
                    h.Patch(mDestroy, prefix: new HarmonyMethod(me, nameof(PreQuarryDestroy)), finalizer: new HarmonyMethod(me, nameof(FinQuarryDestroy)));
                    patched++;
                }
                var mModSet = AccessTools.DeclaredMethod("Quarry.QuarryMod:DoSettingsWindowContents", new[] { typeof(Rect) });
                if (mModSet != null)
                {
                    h.Patch(mModSet, prefix: new HarmonyMethod(me, nameof(PreSettingsLock)) { priority = Priority.First });
                    patched++;
                }
                Log.Message($"{Tag}Patched {patched}/2 Quarry hooks (Row 93).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PreQuarryDestroy(out (bool active, bool prev) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || fLetterSent == null) return;
            __state = (true, (bool)fLetterSent.GetValue(null));
            fLetterSent.SetValue(null, true);
        }

        private static void FinQuarryDestroy((bool active, bool prev) __state)
        {
            if (__state.active && fLetterSent != null)
                fLetterSent.SetValue(null, __state.prev);
        }

        private static bool PreSettingsLock(Rect __0)
        {
            if (!MP.IsInMultiplayer) return true;
            Widgets.Label(__0, "Quarry settings are locked during Multiplayer.");
            return false;
        }
    }

    // Row 94: Better autocasting for VPE (dev.tobot.vpe.betterautocast)
    [MpCompatFor("dev.tobot.vpe.betterautocast")]
    internal class VladL2_BetterAutocastVpeSettings
    {
        private const string Tag = "[MPCompat - VladL2 BetterAutocastVPE] ";

        public VladL2_BetterAutocastVpeSettings(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_BetterAutocastVpeSettings);
                var modT = AccessTools.TypeByName("BetterAutocastVPE.BetterAutocastVPE");
                if (modT == null) return;
                int patched = 0;
                var mSet = AccessTools.DeclaredMethod(modT, "DoSettingsWindowContents", new[] { typeof(Rect) });
                if (mSet != null)
                {
                    h.Patch(mSet, prefix: new HarmonyMethod(me, nameof(PreSettingsLock)) { priority = Priority.First });
                    patched++;
                }
                var mUninst = AccessTools.DeclaredMethod(modT, "Uninstall");
                if (mUninst != null)
                {
                    h.Patch(mUninst, prefix: new HarmonyMethod(me, nameof(BlockInMp)) { priority = Priority.First });
                    patched++;
                }
                Log.Message($"{Tag}Patched {patched}/2 BetterAutocastVPE hooks (Row 94).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreSettingsLock(Rect __0)
        {
            if (!MP.IsInMultiplayer) return true;
            Widgets.Label(__0, "Better Autocasting for VPE settings are locked during Multiplayer.");
            return false;
        }
        private static bool BlockInMp() => !MP.IsInMultiplayer;
    }

    // Row 95: Rim-Effect: Asari and Reapers (rimeffectrenegade.asarireapers)
    [MpCompatFor("rimeffectrenegade.asarireapers")]
    internal class VladL2_RimEffectAsariReapersSettings
    {
        private const string Tag = "[MPCompat - VladL2 RimEffectAR] ";
        private static FieldInfo fArSettings, fIncidentChances;

        public VladL2_RimEffectAsariReapersSettings(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_RimEffectAsariReapersSettings);
                int patched = 0;

                var modT = AccessTools.TypeByName("RimEffectAR.RimEffectARMod");
                var setT = AccessTools.TypeByName("RimEffectAR.RimEffectARSettings");
                fArSettings = modT == null ? null : AccessTools.Field(modT, "settings");
                fIncidentChances = setT == null ? null : AccessTools.Field(setT, "reaperShipIncidentChances");

                var mModSet = modT == null ? null : AccessTools.DeclaredMethod(modT, "DoSettingsWindowContents", new[] { typeof(Rect) });
                var mSetDraw = setT == null ? null : AccessTools.DeclaredMethod(setT, "DoSettingsWindowContents", new[] { typeof(Rect) });
                if (mModSet != null)
                {
                    h.Patch(mModSet, prefix: new HarmonyMethod(me, nameof(PreSettingsLock)) { priority = Priority.First });
                    patched++;
                }
                else if (mSetDraw != null)
                {
                    h.Patch(mSetDraw, prefix: new HarmonyMethod(me, nameof(PreSettingsLock)) { priority = Priority.First });
                    patched++;
                }

                var mTick = AccessTools.DeclaredMethod("RimEffectAR.ReaperWorldComponent:WorldComponentTick");
                if (mTick != null && fArSettings != null && fIncidentChances != null)
                {
                    h.Patch(mTick, prefix: new HarmonyMethod(me, nameof(PreReaperTickPruneInvalidKeys)));
                    patched++;
                }
                Log.Message($"{Tag}Patched {patched}/2 RimEffectAR hooks (Row 95).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreSettingsLock(Rect __0)
        {
            if (!MP.IsInMultiplayer) return true;
            Widgets.Label(__0, "Rim-Effect: Asari and Reapers settings are locked during Multiplayer.");
            return false;
        }

        private static void PreReaperTickPruneInvalidKeys()
        {
            if (!MP.IsInMultiplayer) return;
            var settings = fArSettings.GetValue(null);
            if (settings == null) return;
            if (fIncidentChances.GetValue(settings) is Dictionary<string, float> dict && dict.Count > 0)
            {
                List<string> bad = null;
                foreach (var k in dict.Keys)
                {
                    if (DefDatabase<IncidentDef>.GetNamedSilentFail(k) == null)
                    {
                        bad ??= new List<string>();
                        bad.Add(k);
                    }
                }
                if (bad != null)
                {
                    for (int i = 0; i < bad.Count; i++) dict.Remove(bad[i]);
                }
            }
        }
    }

    // Row 96: Sleek Work Schedule Tab (squishyjellyfish.nicescheduletab)
    //         autoNightOwl is ON by default and rewrites pawn timetables on recruit
    //         using local mod settings + Faction.OfPlayer; ApplyOnMap throws in MP UI.
    [MpCompatFor("squishyjellyfish.nicescheduletab")]
    internal class VladL2_SleekNightOwl
    {
        private const string Tag = "[MPCompat - VladL2 SleekSchedule] ";

        public VladL2_SleekNightOwl(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_SleekNightOwl);
                var tOwl = AccessTools.TypeByName("NiceScheduleTab.SleekNightOwl");
                if (tOwl == null) return;
                int patched = 0;
                var mBefore = AccessTools.DeclaredMethod(tOwl, "Before");
                var mAfter = AccessTools.DeclaredMethod(tOwl, "After");
                var mApplyMap = AccessTools.DeclaredMethod(tOwl, "ApplyOnMap");
                if (mBefore != null) { h.Patch(mBefore, prefix: new HarmonyMethod(me, nameof(PreBefore)) { priority = Priority.First }); patched++; }
                if (mAfter != null) { h.Patch(mAfter, prefix: new HarmonyMethod(me, nameof(PreAfter)) { priority = Priority.First }); patched++; }
                if (mApplyMap != null) { h.Patch(mApplyMap, prefix: new HarmonyMethod(me, nameof(PreApplyOnMap)) { priority = Priority.First }); patched++; }
                Log.Message($"{Tag}Patched {patched}/3 SleekNightOwl hooks (Row 96).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreBefore(out bool __state) { __state = false; return !MP.IsInMultiplayer; }
        private static bool PreAfter() => !MP.IsInMultiplayer;
        private static bool PreApplyOnMap(ref int __result)
        {
            if (!MP.IsInMultiplayer) return true;
            Messages.Message("Sleek Schedule auto-Night-Owl map apply is disabled in Multiplayer.", MessageTypeDefOf.RejectInput, historical: false);
            __result = 0;
            return false;
        }
    }

    // Row 97: Roo's Minotaur (tug.minotaur)
    //         MaptTick.MapPostTick_Postfix destroys/respawns all chunks every 60 ticks
    //         while MinotaurSettings.regenChunks is true (local setting, not in save).
    [MpCompatFor("tug.minotaur")]
    internal class VladL2_RoosMinotaur
    {
        private const string Tag = "[MPCompat - VladL2 RoosMinotaur] ";

        public VladL2_RoosMinotaur(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_RoosMinotaur);
                int patched = 0;
                var mTick = AccessTools.DeclaredMethod("RBM_Minotaur.MaptTick:MapPostTick_Postfix");
                if (mTick != null)
                {
                    h.Patch(mTick, prefix: new HarmonyMethod(me, nameof(BlockInMp)) { priority = Priority.First });
                    patched++;
                }
                var mSet = AccessTools.DeclaredMethod("RBM_Minotaur.RBM_Minotaur_Mod:DoSettingsWindowContents", new[] { typeof(Rect) });
                if (mSet != null)
                {
                    h.Patch(mSet, prefix: new HarmonyMethod(me, nameof(PreSettingsLock)) { priority = Priority.First });
                    patched++;
                }
                Log.Message($"{Tag}Patched {patched}/2 Roo's Minotaur hooks (Row 97).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool BlockInMp() => !MP.IsInMultiplayer;
        private static bool PreSettingsLock(Rect __0)
        {
            if (!MP.IsInMultiplayer) return true;
            Widgets.Label(__0, "Roo's Minotaur settings are locked during Multiplayer.");
            return false;
        }
    }

    // Row 98: Random Start (bogknight.randomstart)
    //         RandomStartData.startedFromRandom can stay true across sessions and hijack
    //         GenerateIntoMap / ApplyPlayerStartingResearch in MP.
    [MpCompatFor("bogknight.randomstart")]
    internal class VladL2_RandomStartReset
    {
        private const string Tag = "[MPCompat - VladL2 RandomStart] ";
        private static FieldInfo fStartedFromRandom;

        public VladL2_RandomStartReset(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_RandomStartReset);
                var dataT = AccessTools.TypeByName("RandomStartMod.RandomStartData");
                fStartedFromRandom = dataT == null ? null : AccessTools.Field(dataT, "startedFromRandom");
                if (fStartedFromRandom == null) return;

                int patched = 0;
                var mArrive = AccessTools.DeclaredMethod("RandomStartMod.ScenPart_PlayerPawnsArriveMethod_Patch:Prefix");
                var mRes = AccessTools.DeclaredMethod("RandomStartMod.ResearchUtility_Patch:Prefix");
                if (mArrive != null) { h.Patch(mArrive, prefix: new HarmonyMethod(me, nameof(ClearFlagInMp)) { priority = Priority.First }); patched++; }
                if (mRes != null) { h.Patch(mRes, prefix: new HarmonyMethod(me, nameof(ClearFlagInMp)) { priority = Priority.First }); patched++; }
                var mClear = AccessTools.Method(typeof(Verse.Profile.MemoryUtility), nameof(Verse.Profile.MemoryUtility.ClearAllMapsAndWorld));
                if (mClear != null) { h.Patch(mClear, postfix: new HarmonyMethod(me, nameof(ClearFlagAlways))); patched++; }
                Log.Message($"{Tag}Patched {patched}/3 RandomStartData.startedFromRandom guards (Row 98).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void ClearFlagInMp() { if (MP.IsInMultiplayer && fStartedFromRandom != null) fStartedFromRandom.SetValue(null, false); }
        private static void ClearFlagAlways() { if (MP.IsInMultiplayer && fStartedFromRandom != null) fStartedFromRandom.SetValue(null, false); }
    }

    // Row 100: Level Up! (krafs.levelup)
    //          Default-ON LevelingAction_Message calls `new Message(...)` directly,
    //          bypassing MP17 MessagesMarker and desyncing UniqueIDsManager.nextMessageID
    //          whenever (int)Time.time throttling differs between PCs.
    //          LevelingAction_OverheadMessage consumes Rand via MoteMaker.ThrowText and
    //          can also allocate nextMessageID when historical == true.
    [MpCompatFor("krafs.levelup")]
    internal class VladL2_LevelUp
    {
        private const string Tag = "[MPCompat - VladL2 LevelUp] ";
        private static MethodInfo mResolveText;
        private static FieldInfo fMsgText, fOverheadHistorical;
        private static PropertyInfo pInfoPawn;

        public VladL2_LevelUp(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladL2_LevelUp);
                int patched = 0;

                var mExec = AccessTools.DeclaredMethod("LevelUp.ActionMaker:ExecuteActions");
                if (mExec != null)
                {
                    PatchingUtilities.PatchPushPopRand(mExec);
                    patched++;
                }

                var tInfo = AccessTools.TypeByName("LevelUp.LevelingInfo");
                var tText = AccessTools.TypeByName("LevelUp.LevelingAction_Text");
                var tMsg = AccessTools.TypeByName("LevelUp.LevelingAction_Message");
                var tOver = AccessTools.TypeByName("LevelUp.LevelingAction_OverheadMessage");
                pInfoPawn = tInfo == null ? null : AccessTools.Property(tInfo, "Pawn");
                mResolveText = tText == null ? null : AccessTools.DeclaredMethod(tText, "ResolveText");
                fMsgText = tText == null ? null : AccessTools.Field(tText, "text");

                if (tMsg != null && pInfoPawn != null && mResolveText != null && fMsgText != null)
                {
                    var mMsgExec = AccessTools.DeclaredMethod(tMsg, "Execute");
                    if (mMsgExec != null)
                    {
                        h.Patch(mMsgExec, prefix: new HarmonyMethod(me, nameof(PreMessageExecute)) { priority = Priority.First });
                        patched++;
                    }
                }
                if (tOver != null)
                {
                    fOverheadHistorical = AccessTools.Field(tOver, "historical");
                    var mOverExec = AccessTools.DeclaredMethod(tOver, "Execute");
                    if (mOverExec != null && fOverheadHistorical != null)
                    {
                        h.Patch(mOverExec,
                            prefix: new HarmonyMethod(me, nameof(PreOverheadExecute)),
                            finalizer: new HarmonyMethod(me, nameof(FinOverheadExecute)));
                        patched++;
                    }
                }
                Log.Message($"{Tag}Patched {patched}/3 Level Up! hooks (Row 100).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreMessageExecute(object __instance, object __0)
        {
            if (!MP.IsInMultiplayer || __instance == null || __0 == null) return true;
            var pawn = pInfoPawn.GetValue(__0) as Pawn;
            var rawText = fMsgText.GetValue(__instance) as string;
            var resolved = mResolveText.Invoke(null, new object[] { __0, rawText }) as string;
            if (!string.IsNullOrEmpty(resolved))
                Messages.Message(resolved, pawn, MessageTypeDefOf.SilentInput, historical: false);
            return false;
        }

        private static void PreOverheadExecute(object __instance, out (bool active, bool prev) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance == null || fOverheadHistorical == null) return;
            __state = (true, (bool)fOverheadHistorical.GetValue(__instance));
            fOverheadHistorical.SetValue(__instance, false);
        }

        private static void FinOverheadExecute(object __instance, (bool active, bool prev) __state)
        {
            if (__state.active && __instance != null && fOverheadHistorical != null)
                fOverheadHistorical.SetValue(__instance, __state.prev);
        }
    }
}
