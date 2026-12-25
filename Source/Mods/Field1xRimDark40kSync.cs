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
using Verse.Profile;

namespace Multiplayer.Compat
{
    // =========================================================================
    // FIELD1x Wave 1 — RimDark 40k / Mankind's Finest / Core40k Sync (25 Dec 2026)
    // Covers P0 #4-9 + P1 Flag Colour:
    //   - Genes40k.Building_PrimarchGrowthVat (Start, Eject, Select, Cancel)
    //   - Genes40k.Building_GeneGestator (SelectMaterial/CustomChapter, Start, Eject, SelectMatrix, Cancel)
    //   - Genes40k.Gene_WarpShield (IsShielded toggle)
    //   - Genes40k.Gene_Perpetual (DontAddToPerpetualTracker toggle)
    //   - Genes40k.Building_DecorativeFlag (Dialog_ChangeFlagColour accept)
    //   - Core40k.ITab_RankSystem (UnlockRank from tab UI)
    //   - Core40k.Dialog_GeneCustomization (Accept with PayCost + Reconcile)
    // =========================================================================

    [MpCompatFor("Phonicmas.RimDark.MankindsFinest")]
    public class Field1xMankindsFinestSync
    {
        private const string Tag = "[MPCompat - FIELD1x MankindsFinest] ";

        // Gene_WarpShield
        private static Type warpShieldType;
        private static FieldInfo fIsShielded;

        // Gene_Perpetual
        private static Type perpetualType;
        private static FieldInfo fDontAddPerpetual;

        // Building_PrimarchGrowthVat
        private static Type primarchVatType;
        private static FieldInfo fVatContainedEmbryo;
        private static FieldInfo fVatSelectedEmbryo;
        private static FieldInfo fVatStartTick;
        private static FieldInfo fVatGestationTicksTotal;
        private static FieldInfo fVatStartIcon;
        private static FieldInfo fVatEjectIcon;
        private static FieldInfo fVatInsertIcon;
        private static FieldInfo fVatCancelIcon;
        private static MethodInfo mVatOnStop;
        private static MethodInfo mVatGestationTicksFor;
        private static MethodInfo mVatAvailableEmbryo;
        private static FieldInfo fEmbryoMother;

        // Building_GeneGestator
        private static Type gestatorType;
        private static FieldInfo fGestSelectedMaterial;
        private static FieldInfo fGestSelectedCustomChapterId;
        private static FieldInfo fGestSelectedMatrix;
        private static FieldInfo fGestContainedMatrix;
        private static FieldInfo fGestSelectedDisciplines;
        private static FieldInfo fGestDoWork;
        private static FieldInfo fGestStartIcon;
        private static FieldInfo fGestEjectIcon;
        private static FieldInfo fGestMatrixTex;
        private static FieldInfo fGestCancelIcon;
        private static PropertyInfo pGestSelectedCustomChapter;
        private static PropertyInfo pGestHasDisciplinePattern;
        private static PropertyInfo pGestContainedMatrixMod;
        private static PropertyInfo pGestGameComp;
        private static MethodInfo mGestCanConfigureMatrix;
        private static MethodInfo mGestTryDropContainedMatrix;
        private static MethodInfo mGestReset;
        private static MethodInfo mGestAvailableGestatables;
        private static FieldInfo fModCanUsePrimarch;
        private static FieldInfo fModUsesDiscipline;
        private static PropertyInfo pUnlockedPrimarch;
        private static PropertyInfo pUnlockedChapter;
        private static Type customChapterCompType;
        private static PropertyInfo pCustomChapterInstance;
        private static MethodInfo mCustomChapterDesignsOf;
        private static Type customGeneKindType;
        private static FieldInfo fChapterId;
        private static FieldInfo fChapterName;
        private static PropertyInfo pChapterKind;

        // Dialog_CustodesCustomization (Gestator mode Accept)
        private static Type custodesDlgType;
        private static Type custodesDiscDefType;
        private static Type custodesDiscLevelType;
        private static ConstructorInfo cCustodesDiscLevel;
        private static FieldInfo fCustDlgGestator;
        private static MethodInfo mCustDlgValidateLevels;
        private static PropertyInfo pCustDlgCurrentLevels;
        private static FieldInfo fDiscLevelDef;
        private static FieldInfo fDiscLevelValue;

        // Building_DecorativeFlag (P1 cosmetic)
        private static Type decoFlagType;
        private static Type flagDlgType;
        private static Type chapterColourDefType;
        private static FieldInfo fFlagColorOne;
        private static FieldInfo fFlagColorTwo;
        private static FieldInfo fFlagIconPath;
        private static FieldInfo fFlagCurrentPreset;
        private static FieldInfo fFlagDlgTarget;
        private static MethodInfo mFlagSetPrimary;
        private static MethodInfo mFlagSetSecondary;
        private static MethodInfo mFlagSetInsignia;
        private static MethodInfo mFlagSetOriginals;
        private static MethodInfo mFlagReset;
        private static MethodInfo mFlagNotifyColorChanged;
        private static readonly ConditionalWeakTable<Building, StrongBox<object>> flagOrigPreset = new ConditionalWeakTable<Building, StrongBox<object>>();
        private static readonly ConditionalWeakTable<Building, StrongBox<bool>> flagAccepted = new ConditionalWeakTable<Building, StrongBox<bool>>();

        public Field1xMankindsFinestSync(ModContentPack mod)
        {
            try
            {
                int installed = 0;

                // P0 #6: Gene_WarpShield
                warpShieldType = AccessTools.TypeByName("Genes40k.Gene_WarpShield");
                if (warpShieldType != null)
                {
                    fIsShielded = AccessTools.DeclaredField(warpShieldType, "IsShielded");
                    MethodInfo mGizmos = AccessTools.DeclaredMethod(warpShieldType, "GetGizmos", Type.EmptyTypes);
                    if (fIsShielded != null && mGizmos != null)
                    {
                        MP.RegisterSyncMethod(typeof(Field1xMankindsFinestSync), nameof(SyncedSetWarpShield));
                        MpCompat.harmony.Patch(mGizmos, postfix: new HarmonyMethod(typeof(Field1xMankindsFinestSync), nameof(PostWarpShieldGizmos)));
                        installed++;
                    }
                }

                // P0 #7: Gene_Perpetual
                perpetualType = AccessTools.TypeByName("Genes40k.Gene_Perpetual");
                if (perpetualType != null)
                {
                    fDontAddPerpetual = AccessTools.DeclaredField(perpetualType, "DontAddToPerpetualTracker");
                    MethodInfo mGizmos = AccessTools.DeclaredMethod(perpetualType, "GetGizmos", Type.EmptyTypes);
                    if (fDontAddPerpetual != null && mGizmos != null)
                    {
                        MP.RegisterSyncMethod(typeof(Field1xMankindsFinestSync), nameof(SyncedSetPerpetualDisabled));
                        MpCompat.harmony.Patch(mGizmos, postfix: new HarmonyMethod(typeof(Field1xMankindsFinestSync), nameof(PostPerpetualGizmos)));
                        installed++;
                    }
                }

                // P0 #4: Building_PrimarchGrowthVat
                primarchVatType = AccessTools.TypeByName("Genes40k.Building_PrimarchGrowthVat");
                if (primarchVatType != null)
                {
                    fVatContainedEmbryo = AccessTools.DeclaredField(primarchVatType, "containedEmbryo");
                    fVatSelectedEmbryo = AccessTools.DeclaredField(primarchVatType, "selectedEmbryo");
                    fVatStartTick = AccessTools.DeclaredField(primarchVatType, "startTick");
                    fVatGestationTicksTotal = AccessTools.DeclaredField(primarchVatType, "gestationTicksTotal");
                    fVatStartIcon = AccessTools.DeclaredField(primarchVatType, "StartIcon");
                    fVatEjectIcon = AccessTools.DeclaredField(primarchVatType, "EjectEmbryoIcon");
                    fVatInsertIcon = AccessTools.DeclaredField(primarchVatType, "InsertEmbryoIcon");
                    fVatCancelIcon = AccessTools.DeclaredField(primarchVatType, "CancelIcon");
                    mVatOnStop = AccessTools.DeclaredMethod(primarchVatType, "OnStop", Type.EmptyTypes);
                    mVatGestationTicksFor = AccessTools.DeclaredMethod(primarchVatType, "GestationTicksFor");
                    mVatAvailableEmbryo = AccessTools.DeclaredMethod(primarchVatType, "AvailableEmbryo", Type.EmptyTypes);
                    Type embryoType = AccessTools.TypeByName("Genes40k.PrimarchEmbryo");
                    fEmbryoMother = embryoType == null ? null : AccessTools.DeclaredField(embryoType, "mother");
                    MethodInfo mGizmos = AccessTools.DeclaredMethod(primarchVatType, "GetGizmos", Type.EmptyTypes);

                    if (fVatContainedEmbryo != null && fVatSelectedEmbryo != null && fVatStartTick != null
                        && fVatGestationTicksTotal != null && mVatOnStop != null && mVatGestationTicksFor != null
                        && mVatAvailableEmbryo != null && mGizmos != null)
                    {
                        MP.RegisterSyncMethod(typeof(Field1xMankindsFinestSync), nameof(SyncedVatStart));
                        MP.RegisterSyncMethod(typeof(Field1xMankindsFinestSync), nameof(SyncedVatEject));
                        MP.RegisterSyncMethod(typeof(Field1xMankindsFinestSync), nameof(SyncedVatSelectEmbryo));
                        MP.RegisterSyncMethod(typeof(Field1xMankindsFinestSync), nameof(SyncedVatCancelLoad));
                        MpCompat.harmony.Patch(mGizmos, postfix: new HarmonyMethod(typeof(Field1xMankindsFinestSync), nameof(PostPrimarchVatGizmos)));
                        installed++;
                    }
                }

                // P0 #5: Building_GeneGestator
                gestatorType = AccessTools.TypeByName("Genes40k.Building_GeneGestator");
                if (gestatorType != null)
                {
                    fGestSelectedMaterial = AccessTools.DeclaredField(gestatorType, "selectedMaterial");
                    fGestSelectedCustomChapterId = AccessTools.DeclaredField(gestatorType, "selectedCustomChapterId");
                    fGestSelectedMatrix = AccessTools.DeclaredField(gestatorType, "selectedMatrix");
                    fGestContainedMatrix = AccessTools.DeclaredField(gestatorType, "containedMatrix");
                    fGestSelectedDisciplines = AccessTools.DeclaredField(gestatorType, "selectedDisciplines");
                    fGestDoWork = AccessTools.DeclaredField(gestatorType, "doWork");
                    fGestStartIcon = AccessTools.DeclaredField(gestatorType, "StartIcon");
                    fGestEjectIcon = AccessTools.DeclaredField(gestatorType, "EjectIcon");
                    fGestMatrixTex = AccessTools.DeclaredField(gestatorType, "MatrixSelectionTex");
                    fGestCancelIcon = AccessTools.DeclaredField(gestatorType, "CancelIcon");
                    pGestSelectedCustomChapter = AccessTools.Property(gestatorType, "SelectedCustomChapter");
                    pGestHasDisciplinePattern = AccessTools.Property(gestatorType, "HasDisciplinePattern");
                    pGestContainedMatrixMod = AccessTools.Property(gestatorType, "ContainedMatrixMod");
                    pGestGameComp = AccessTools.Property(gestatorType, "GameComp");
                    mGestCanConfigureMatrix = AccessTools.DeclaredMethod(gestatorType, "CanConfigureMatrix", Type.EmptyTypes);
                    mGestTryDropContainedMatrix = AccessTools.DeclaredMethod(gestatorType, "TryDropContainedMatrix", Type.EmptyTypes);
                    mGestReset = AccessTools.DeclaredMethod(gestatorType, "Reset", Type.EmptyTypes);
                    mGestAvailableGestatables = AccessTools.DeclaredMethod(gestatorType, "AvailableGestatables", Type.EmptyTypes);

                    Type matrixModType = pGestContainedMatrixMod?.PropertyType;
                    if (matrixModType != null)
                    {
                        fModCanUsePrimarch = AccessTools.Field(matrixModType, "canUsePrimarchMaterial");
                        fModUsesDiscipline = AccessTools.Field(matrixModType, "usesDisciplineCustomization");
                    }
                    Type unlockedCompType = pGestGameComp?.PropertyType;
                    if (unlockedCompType != null)
                    {
                        pUnlockedPrimarch = AccessTools.Property(unlockedCompType, "UnlockedPrimarchMaterial");
                        pUnlockedChapter = AccessTools.Property(unlockedCompType, "UnlockedChapterMaterial");
                    }
                    customChapterCompType = AccessTools.TypeByName("Genes40k.GameComponent_CustomChapterGenes");
                    if (customChapterCompType != null)
                    {
                        pCustomChapterInstance = AccessTools.Property(customChapterCompType, "Instance");
                        customGeneKindType = AccessTools.TypeByName("Genes40k.CustomGeneKind");
                        if (customGeneKindType != null)
                            mCustomChapterDesignsOf = AccessTools.Method(customChapterCompType, "DesignsOf", new[] { customGeneKindType, typeof(bool) });
                        Type customChapterType = AccessTools.TypeByName("Genes40k.CustomChapterGene");
                        if (customChapterType != null)
                        {
                            fChapterId = AccessTools.Field(customChapterType, "id");
                            fChapterName = AccessTools.Field(customChapterType, "name");
                            pChapterKind = AccessTools.Property(customChapterType, "Kind");
                        }
                    }

                    MethodInfo mGizmos = AccessTools.DeclaredMethod(gestatorType, "GetGizmos", Type.EmptyTypes);
                    if (fGestSelectedMaterial != null && fGestSelectedCustomChapterId != null
                        && fGestSelectedMatrix != null && fGestContainedMatrix != null && fGestDoWork != null
                        && mGestTryDropContainedMatrix != null && mGestReset != null && mGizmos != null)
                    {
                        MP.RegisterSyncMethod(typeof(Field1xMankindsFinestSync), nameof(SyncedGestatorSetMaterial));
                        MP.RegisterSyncMethod(typeof(Field1xMankindsFinestSync), nameof(SyncedGestatorStart));
                        MP.RegisterSyncMethod(typeof(Field1xMankindsFinestSync), nameof(SyncedGestatorEject));
                        MP.RegisterSyncMethod(typeof(Field1xMankindsFinestSync), nameof(SyncedGestatorSelectMatrix));
                        MP.RegisterSyncMethod(typeof(Field1xMankindsFinestSync), nameof(SyncedGestatorCancelLoad));
                        MpCompat.harmony.Patch(mGizmos, postfix: new HarmonyMethod(typeof(Field1xMankindsFinestSync), nameof(PostGestatorGizmos)));
                        installed++;
                    }

                    // Also sync Dialog_CustodesCustomization.AcceptForGestator() (Custodes discipline pattern on GeneGestator)
                    custodesDlgType = AccessTools.TypeByName("Genes40k.Dialog_CustodesCustomization");
                    custodesDiscDefType = AccessTools.TypeByName("Genes40k.CustodesDisciplineDef");
                    custodesDiscLevelType = AccessTools.TypeByName("Genes40k.CustodesDisciplineLevel");
                    if (custodesDlgType != null && custodesDiscDefType != null && custodesDiscLevelType != null && fGestSelectedDisciplines != null)
                    {
                        fCustDlgGestator = AccessTools.DeclaredField(custodesDlgType, "gestator");
                        mCustDlgValidateLevels = AccessTools.DeclaredMethod(custodesDlgType, "ValidateLevels", Type.EmptyTypes);
                        pCustDlgCurrentLevels = AccessTools.Property(custodesDlgType, "CurrentLevels");
                        fDiscLevelDef = AccessTools.Field(custodesDiscLevelType, "def");
                        fDiscLevelValue = AccessTools.Field(custodesDiscLevelType, "level");
                        cCustodesDiscLevel = AccessTools.Constructor(custodesDiscLevelType, new[] { custodesDiscDefType, typeof(int) });
                        MethodInfo mAcceptGest = AccessTools.DeclaredMethod(custodesDlgType, "AcceptForGestator", Type.EmptyTypes);
                        if (fCustDlgGestator != null && mCustDlgValidateLevels != null && pCustDlgCurrentLevels != null
                            && fDiscLevelDef != null && fDiscLevelValue != null && cCustodesDiscLevel != null && mAcceptGest != null)
                        {
                            MP.RegisterSyncMethod(typeof(Field1xMankindsFinestSync), nameof(SyncedGestatorSetDisciplines));
                            MpCompat.harmony.Patch(mAcceptGest, prefix: new HarmonyMethod(typeof(Field1xMankindsFinestSync), nameof(PreCustodesAcceptForGestator)) { priority = Priority.First });
                        }
                        MethodInfo mSaveAsPreset = AccessTools.DeclaredMethod(custodesDlgType, "SaveAsPreset", Type.EmptyTypes);
                        if (mSaveAsPreset != null)
                            MpCompat.harmony.Patch(mSaveAsPreset, prefix: new HarmonyMethod(typeof(Field1xMankindsFinestSync), nameof(PreCustodesBlockPresetSave)) { priority = Priority.First });
                        MethodInfo mSavePreset = AccessTools.DeclaredMethod(custodesDlgType, "SavePreset", Type.EmptyTypes);
                        if (mSavePreset != null)
                            MpCompat.harmony.Patch(mSavePreset, prefix: new HarmonyMethod(typeof(Field1xMankindsFinestSync), nameof(PreCustodesBlockPresetSave)) { priority = Priority.First });
                    }
                }

                // P1 Cosmetic: Building_DecorativeFlag (Dialog_ChangeFlagColour accept + Escape cancel + currentlySelectedPreset)
                decoFlagType = AccessTools.TypeByName("Genes40k.Building_DecorativeFlag");
                flagDlgType = AccessTools.TypeByName("Genes40k.Dialog_ChangeFlagColour");
                chapterColourDefType = AccessTools.TypeByName("Genes40k.ChapterColourDef");
                if (decoFlagType != null)
                {
                    fFlagColorOne = AccessTools.DeclaredField(decoFlagType, "drawColorOne");
                    fFlagColorTwo = AccessTools.DeclaredField(decoFlagType, "drawColorTwo");
                    fFlagIconPath = AccessTools.DeclaredField(decoFlagType, "flagInsigniaFilePath");
                    fFlagCurrentPreset = AccessTools.DeclaredField(decoFlagType, "currentlySelectedPreset");
                    fFlagDlgTarget = flagDlgType == null ? null : AccessTools.DeclaredField(flagDlgType, "decoFlag");
                    mFlagSetPrimary = AccessTools.DeclaredMethod(decoFlagType, "SetPrimaryColor", new[] { typeof(Color) });
                    mFlagSetSecondary = AccessTools.DeclaredMethod(decoFlagType, "SetSecondaryColor", new[] { typeof(Color) });
                    mFlagSetInsignia = AccessTools.DeclaredMethod(decoFlagType, "SetFlagInsignia", new[] { typeof(string), typeof(bool) });
                    mFlagSetOriginals = AccessTools.DeclaredMethod(decoFlagType, "SetOriginals", Type.EmptyTypes);
                    mFlagReset = AccessTools.DeclaredMethod(decoFlagType, "Reset", Type.EmptyTypes);
                    mFlagNotifyColorChanged = AccessTools.Method(decoFlagType, "Notify_ColorChanged", Type.EmptyTypes);
                    if (fFlagColorOne != null && fFlagColorTwo != null && fFlagIconPath != null
                        && mFlagSetPrimary != null && mFlagSetSecondary != null && mFlagSetInsignia != null
                        && mFlagSetOriginals != null && mFlagReset != null)
                    {
                        MP.RegisterSyncMethod(typeof(Field1xMankindsFinestSync), nameof(SyncedApplyFlagColour));
                        MpCompat.harmony.Patch(mFlagSetOriginals, prefix: new HarmonyMethod(typeof(Field1xMankindsFinestSync), nameof(PreFlagSetOriginals)) { priority = Priority.First });
                        MpCompat.harmony.Patch(mFlagReset, postfix: new HarmonyMethod(typeof(Field1xMankindsFinestSync), nameof(PostFlagReset)));
                        ConstructorInfo cFlagDlg = flagDlgType == null ? null : AccessTools.Constructor(flagDlgType, new[] { decoFlagType });
                        if (cFlagDlg != null)
                            MpCompat.harmony.Patch(cFlagDlg, prefix: new HarmonyMethod(typeof(Field1xMankindsFinestSync), nameof(PreFlagDialogCtor)));
                        MethodInfo mWinPostClose = AccessTools.DeclaredMethod(typeof(Window), nameof(Window.PostClose), Type.EmptyTypes);
                        if (mWinPostClose != null && flagDlgType != null && fFlagDlgTarget != null)
                            MpCompat.harmony.Patch(mWinPostClose, postfix: new HarmonyMethod(typeof(Field1xMankindsFinestSync), nameof(PostFlagDialogClose)));
                        installed++;
                    }
                }

                Log.Message($"{Tag}installed {installed}/5 sync groups (WarpShield, Perpetual, PrimarchVat, GeneGestator, DecorativeFlag).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        // --- WarpShield ---
        private static IEnumerable<Gizmo> PostWarpShieldGizmos(IEnumerable<Gizmo> __result, Gene __instance)
        {
            if (__result == null) yield break;
            bool inMp = MP.IsInMultiplayer;
            foreach (Gizmo g in __result)
            {
                if (inMp && g is Command_Toggle toggle && __instance?.pawn != null)
                {
                    Pawn p = __instance.pawn;
                    Gene gene = __instance;
                    toggle.toggleAction = () => SyncedSetWarpShield(p, !(bool)fIsShielded.GetValue(gene));
                }
                yield return g;
            }
        }

        private static void SyncedSetWarpShield(Pawn pawn, bool shielded)
        {
            if (pawn?.genes == null || warpShieldType == null) return;
            List<Gene> genes = pawn.genes.GenesListForReading;
            for (int i = 0; i < genes.Count; i++)
            {
                if (genes[i] != null && warpShieldType.IsInstanceOfType(genes[i]))
                {
                    fIsShielded.SetValue(genes[i], shielded);
                    return;
                }
            }
        }

        // --- Perpetual ---
        private static IEnumerable<Gizmo> PostPerpetualGizmos(IEnumerable<Gizmo> __result, Gene __instance)
        {
            if (__result == null) yield break;
            bool inMp = MP.IsInMultiplayer;
            foreach (Gizmo g in __result)
            {
                if (inMp && g is Command_Toggle toggle && __instance?.pawn != null)
                {
                    Pawn p = __instance.pawn;
                    Gene gene = __instance;
                    toggle.toggleAction = () => SyncedSetPerpetualDisabled(p, !(bool)fDontAddPerpetual.GetValue(gene));
                }
                yield return g;
            }
        }

        private static void SyncedSetPerpetualDisabled(Pawn pawn, bool dontAdd)
        {
            if (pawn?.genes == null || perpetualType == null) return;
            List<Gene> genes = pawn.genes.GenesListForReading;
            for (int i = 0; i < genes.Count; i++)
            {
                if (genes[i] != null && perpetualType.IsInstanceOfType(genes[i]))
                {
                    fDontAddPerpetual.SetValue(genes[i], dontAdd);
                    return;
                }
            }
        }

        // --- PrimarchGrowthVat ---
        private static IEnumerable<Gizmo> PostPrimarchVatGizmos(IEnumerable<Gizmo> __result, Building __instance)
        {
            if (__result == null) yield break;
            bool inMp = MP.IsInMultiplayer;
            Texture2D startIcon = inMp ? fVatStartIcon?.GetValue(null) as Texture2D : null;
            Texture2D ejectIcon = inMp ? fVatEjectIcon?.GetValue(null) as Texture2D : null;
            Texture2D insertIcon = inMp ? fVatInsertIcon?.GetValue(null) as Texture2D : null;
            Texture2D cancelIcon = inMp ? fVatCancelIcon?.GetValue(null) as Texture2D : null;

            foreach (Gizmo g in __result)
            {
                if (inMp && g is Command_Action cmd && cmd.icon != null)
                {
                    Building vat = __instance;
                    if (startIcon != null && ReferenceEquals(cmd.icon, startIcon))
                    {
                        cmd.action = () =>
                        {
                            Dialog_MessageBox window = Dialog_MessageBox.CreateConfirmation(
                                "BEWH.MankindsFinest.PrimarchGrowthVat.PrimarchVatStartConfirmation".Translate(),
                                () => SyncedVatStart(vat),
                                destructive: true);
                            Find.WindowStack.Add(window);
                        };
                    }
                    else if (ejectIcon != null && ReferenceEquals(cmd.icon, ejectIcon))
                    {
                        cmd.action = () => SyncedVatEject(vat);
                    }
                    else if (insertIcon != null && ReferenceEquals(cmd.icon, insertIcon))
                    {
                        cmd.action = () => OpenSyncedEmbryoMenu(vat);
                    }
                    else if (cancelIcon != null && ReferenceEquals(cmd.icon, cancelIcon)
                        && cmd.defaultLabel == "CommandCancelLoad".Translate().ToString())
                    {
                        cmd.action = () => SyncedVatCancelLoad(vat);
                    }
                }
                yield return g;
            }
        }

        private static void OpenSyncedEmbryoMenu(Building vat)
        {
            if (vat == null || vat.Destroyed) return;
            if (mVatAvailableEmbryo.Invoke(vat, null) is not IList embryos || embryos.Count == 0)
                return;

            var list = new List<FloatMenuOption>();
            foreach (object obj in embryos)
            {
                if (obj is not Thing embryo) continue;
                string label = embryo.LabelCap;
                if (fEmbryoMother?.GetValue(embryo) is Pawn existingMother && existingMother.Name != null)
                {
                    // Read private backing field only (never call embryo.Mother getter, which runs PawnGenerator in UI!)
                    label = "BEWH.MankindsFinest.PrimarchGrowthVat.PrimarchMother".Translate(existingMother.Name.ToStringFull)
                        + "\n" + "BEWH.MankindsFinest.PrimarchGrowthVat.PrimarchFather".Translate("BEWH.MankindsFinest.CommonKeywords.Emperor".Translate());
                }
                try
                {
                    int ticks = (int)mVatGestationTicksFor.Invoke(null, new object[] { embryo });
                    if (ticks != 600000)
                        label += "\n" + "BEWH.MankindsFinest.PrimarchGrowthVat.GestationTime".Translate(ticks.ToStringTicksToPeriod());
                }
                catch { }
                Thing captured = embryo;
                list.Add(new FloatMenuOption(label, () => SyncedVatSelectEmbryo(vat, captured), captured, Color.white));
            }
            if (list.Count > 0)
                Find.WindowStack.Add(new FloatMenu(list));
        }

        private static void SyncedVatStart(Building vat)
        {
            if (vat == null || vat.Destroyed) return;
            if ((int)fVatStartTick.GetValue(vat) >= 0) return;
            object contained = fVatContainedEmbryo.GetValue(vat);
            if (contained == null) return;
            int ticks = (int)mVatGestationTicksFor.Invoke(null, new[] { contained });
            fVatGestationTicksTotal.SetValue(vat, ticks);
            fVatStartTick.SetValue(vat, Find.TickManager.TicksGame + ticks);
            fVatSelectedEmbryo.SetValue(vat, null);
        }

        private static void SyncedVatEject(Building vat)
        {
            if (vat == null || vat.Destroyed || !vat.Spawned) return;
            if (fVatContainedEmbryo.GetValue(vat) is not Thing embryo) return;
            if (!GenPlace.TryPlaceThing(embryo, vat.InteractionCell, vat.Map, ThingPlaceMode.Near))
            {
                if (MP.IsExecutingSyncCommandIssuedBySelf)
                    Messages.Message("NoEmptyPlaceLower".Translate().CapitalizeFirst(), vat, MessageTypeDefOf.RejectInput, historical: false);
            }
            else
            {
                fVatContainedEmbryo.SetValue(vat, null);
                mVatOnStop.Invoke(vat, null);
            }
        }

        private static void SyncedVatSelectEmbryo(Building vat, Thing embryo)
        {
            if (vat == null || vat.Destroyed || embryo == null || embryo.Destroyed) return;
            if (fVatContainedEmbryo.GetValue(vat) != null) return;
            if (!fVatSelectedEmbryo.FieldType.IsInstanceOfType(embryo)) return;
            fVatSelectedEmbryo.SetValue(vat, embryo);
        }

        private static void SyncedVatCancelLoad(Building vat)
        {
            if (vat == null || vat.Destroyed) return;
            fVatSelectedEmbryo.SetValue(vat, null);
        }

        // --- Building_GeneGestator ---
        private static IEnumerable<Gizmo> PostGestatorGizmos(IEnumerable<Gizmo> __result, Building __instance)
        {
            if (__result == null) yield break;
            bool inMp = MP.IsInMultiplayer;
            Texture2D startIcon = inMp ? fGestStartIcon?.GetValue(null) as Texture2D : null;
            Texture2D ejectIcon = inMp ? fGestEjectIcon?.GetValue(null) as Texture2D : null;
            Texture2D matrixTex = inMp ? fGestMatrixTex?.GetValue(null) as Texture2D : null;
            Texture2D cancelIcon = inMp ? fGestCancelIcon?.GetValue(null) as Texture2D : null;
            string selectPrimarchLabel = inMp ? "BEWH.MankindsFinest.GeneGestator.SelectXMaterial".Translate("BEWH.MankindsFinest.CommonKeywords.Primarch".Translate()).ToString() : null;
            string selectChapterLabel = inMp ? "BEWH.MankindsFinest.GeneGestator.SelectXMaterial".Translate("BEWH.MankindsFinest.CommonKeywords.Chapter".Translate()).ToString() : null;
            string cancelLabel = inMp ? "CommandCancelLoad".Translate().ToString() : null;

            foreach (Gizmo g in __result)
            {
                if (inMp && g is Command_Action cmd)
                {
                    Building gestator = __instance;
                    if (cmd.defaultLabel != null && (cmd.defaultLabel == selectPrimarchLabel || cmd.defaultLabel == selectChapterLabel))
                    {
                        cmd.action = () => OpenSyncedGestatorMaterialMenu(gestator);
                    }
                    else if (startIcon != null && ReferenceEquals(cmd.icon, startIcon))
                    {
                        cmd.action = () => HandleGestatorStartClick(gestator);
                    }
                    else if (ejectIcon != null && ReferenceEquals(cmd.icon, ejectIcon))
                    {
                        cmd.action = () => SyncedGestatorEject(gestator);
                    }
                    else if (matrixTex != null && ReferenceEquals(cmd.icon, matrixTex))
                    {
                        cmd.action = () => OpenSyncedGestatorMatrixMenu(gestator);
                    }
                    else if (cancelIcon != null && ReferenceEquals(cmd.icon, cancelIcon) && cmd.defaultLabel == cancelLabel)
                    {
                        cmd.action = () => SyncedGestatorCancelLoad(gestator);
                    }
                }
                yield return g;
            }
        }

        private static void OpenSyncedGestatorMaterialMenu(Building gestator)
        {
            if (gestator == null || gestator.Destroyed) return;
            object matrixMod = pGestContainedMatrixMod?.GetValue(gestator);
            object gameComp = pGestGameComp?.GetValue(gestator);
            if (matrixMod == null || gameComp == null) return;

            bool usePrimarch = fModCanUsePrimarch != null && (bool)fModCanUsePrimarch.GetValue(matrixMod);
            ThingDef curMat = fGestSelectedMaterial.GetValue(gestator) as ThingDef;
            int curChapterId = (int)fGestSelectedCustomChapterId.GetValue(gestator);
            object curCustom = pGestSelectedCustomChapter?.GetValue(gestator);

            var list = new List<FloatMenuOption>();
            if ((usePrimarch ? pUnlockedPrimarch : pUnlockedChapter)?.GetValue(gameComp) is IEnumerable unlocked)
            {
                foreach (object obj in unlocked)
                {
                    if (obj is ThingDef mat && mat != curMat)
                    {
                        string defName = mat.defName;
                        list.Add(new FloatMenuOption(mat.LabelCap, () => SyncedGestatorSetMaterial(gestator, defName, -1)));
                    }
                }
            }

            if (pCustomChapterInstance != null && mCustomChapterDesignsOf != null && customGeneKindType != null)
            {
                object ccInst = pCustomChapterInstance.GetValue(null);
                if (ccInst != null)
                {
                    object kindVal = Enum.Parse(customGeneKindType, usePrimarch ? "Primarch" : "Chapter");
                    if (mCustomChapterDesignsOf.Invoke(ccInst, new object[] { kindVal, false }) is IEnumerable customs)
                    {
                        foreach (object cc in customs)
                        {
                            if (cc == null || fChapterId == null || fChapterName == null) continue;
                            int cid = (int)fChapterId.GetValue(cc);
                            if (cid == curChapterId) continue;
                            string cname = fChapterName.GetValue(cc) as string ?? cid.ToString();
                            string kindStr = pChapterKind?.GetValue(cc)?.ToString();
                            string key = kindStr == "Primarch"
                                ? "BEWH.MankindsFinest.CustomPrimarch.GestatorOption"
                                : "BEWH.MankindsFinest.CustomChapter.GestatorOption";
                            int capturedId = cid;
                            list.Add(new FloatMenuOption(key.Translate(cname), () => SyncedGestatorSetMaterial(gestator, "", capturedId)));
                        }
                    }
                }
            }

            if (curMat != null || curCustom != null)
                list.Add(new FloatMenuOption("NoneBrackets".Translate(), () => SyncedGestatorSetMaterial(gestator, "", -1)));

            if (list.Count == 0)
                list.Add(new FloatMenuOption("BEWH.MankindsFinest.GeneGestator.NoAvailableMaterial".Translate(), null));

            Find.WindowStack.Add(new FloatMenu(list));
        }

        private static void HandleGestatorStartClick(Building gestator)
        {
            if (gestator == null || gestator.Destroyed) return;
            ThingDef curMat = fGestSelectedMaterial.GetValue(gestator) as ThingDef;
            object curCustom = pGestSelectedCustomChapter?.GetValue(gestator);
            bool hasPattern = pGestHasDisciplinePattern != null && (bool)pGestHasDisciplinePattern.GetValue(gestator);
            bool canConfigure = mGestCanConfigureMatrix != null && (bool)mGestCanConfigureMatrix.Invoke(gestator, null);

            if (curMat == null && curCustom == null && !hasPattern && canConfigure)
            {
                int avail = 0;
                object matrixMod = pGestContainedMatrixMod?.GetValue(gestator);
                object gameComp = pGestGameComp?.GetValue(gestator);
                if (matrixMod != null)
                {
                    if (fModUsesDiscipline != null && (bool)fModUsesDiscipline.GetValue(matrixMod))
                    {
                        avail++;
                    }
                    else
                    {
                        bool usePrimarch = fModCanUsePrimarch != null && (bool)fModCanUsePrimarch.GetValue(matrixMod);
                        if (gameComp != null && (usePrimarch ? pUnlockedPrimarch : pUnlockedChapter)?.GetValue(gameComp) is ICollection col)
                            avail += col.Count;
                        if (pCustomChapterInstance != null && mCustomChapterDesignsOf != null && customGeneKindType != null)
                        {
                            object ccInst = pCustomChapterInstance.GetValue(null);
                            if (ccInst != null)
                            {
                                object kindVal = Enum.Parse(customGeneKindType, usePrimarch ? "Primarch" : "Chapter");
                                if (mCustomChapterDesignsOf.Invoke(ccInst, new object[] { kindVal, false }) is ICollection ccCol)
                                    avail += ccCol.Count;
                            }
                        }
                    }
                }

                if (avail > 0)
                {
                    TaggedString text = "BEWH.MankindsFinest.GeneGestator.NoGeneMaterialSelectedProceed".Translate();
                    Find.WindowStack.Add(new Dialog_MessageBox(text, "Yes".Translate(), () => SyncedGestatorStart(gestator), "No".Translate()));
                    return;
                }
            }

            SyncedGestatorStart(gestator);
        }

        private static void OpenSyncedGestatorMatrixMenu(Building gestator)
        {
            if (gestator == null || gestator.Destroyed || mGestAvailableGestatables == null) return;
            var list = new List<FloatMenuOption>();
            if (mGestAvailableGestatables.Invoke(gestator, null) is IEnumerable mats)
            {
                foreach (object obj in mats)
                {
                    if (obj is not ThingDef matrix) continue;
                    string defName = matrix.defName;
                    var opt = new FloatMenuOption(matrix.label, () => SyncedGestatorSelectMatrix(gestator, defName));
                    if (gestator.Map == null || gestator.Map.listerThings.ThingsOfDef(matrix).NullOrEmpty())
                        opt.Disabled = true;
                    list.Add(opt);
                }
            }
            if (list.Count == 0)
                list.Add(new FloatMenuOption("BEWH.MankindsFinest.GeneGestator.NoAvailableMaterial".Translate(), null));
            Find.WindowStack.Add(new FloatMenu(list));
        }

        private static void SyncedGestatorSetMaterial(Building gestator, string materialDefName, int customChapterId)
        {
            if (gestator == null || gestator.Destroyed) return;
            if ((bool)fGestDoWork.GetValue(gestator)) return;
            ThingDef mat = string.IsNullOrEmpty(materialDefName) ? null : DefDatabase<ThingDef>.GetNamedSilentFail(materialDefName);
            fGestSelectedMaterial.SetValue(gestator, mat);
            fGestSelectedCustomChapterId.SetValue(gestator, mat != null ? -1 : customChapterId);
        }

        private static void SyncedGestatorStart(Building gestator)
        {
            if (gestator == null || gestator.Destroyed) return;
            if (fGestContainedMatrix.GetValue(gestator) == null) return;
            fGestDoWork.SetValue(gestator, true);
        }

        private static void SyncedGestatorEject(Building gestator)
        {
            if (gestator == null || gestator.Destroyed) return;
            if ((bool)fGestDoWork.GetValue(gestator)) return;
            mGestTryDropContainedMatrix.Invoke(gestator, null);
            mGestReset.Invoke(gestator, null);
        }

        private static void SyncedGestatorSelectMatrix(Building gestator, string matrixDefName)
        {
            if (gestator == null || gestator.Destroyed) return;
            if ((bool)fGestDoWork.GetValue(gestator)) return;
            ThingDef matrix = string.IsNullOrEmpty(matrixDefName) ? null : DefDatabase<ThingDef>.GetNamedSilentFail(matrixDefName);
            if (matrix == null) return;
            fGestSelectedMatrix.SetValue(gestator, matrix);
            if (fGestContainedMatrix.GetValue(gestator) != null)
                mGestTryDropContainedMatrix.Invoke(gestator, null);
        }

        private static void SyncedGestatorCancelLoad(Building gestator)
        {
            if (gestator == null || gestator.Destroyed) return;
            fGestSelectedMatrix.SetValue(gestator, null);
        }

        private static bool PreCustodesAcceptForGestator(Window __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || __instance == null)
                return true;
            if (!(bool)mCustDlgValidateLevels.Invoke(__instance, null))
                return false;
            Building gestator = fCustDlgGestator.GetValue(__instance) as Building;
            if (gestator == null || gestator.Destroyed)
                return false;

            var current = pCustDlgCurrentLevels.GetValue(__instance) as IList;
            int count = current?.Count ?? 0;
            string[] defNames = new string[count];
            int[] levels = new int[count];
            for (int i = 0; i < count; i++)
            {
                object entry = current[i];
                Def d = entry == null ? null : fDiscLevelDef.GetValue(entry) as Def;
                defNames[i] = d?.defName ?? "";
                levels[i] = entry == null ? 0 : (int)fDiscLevelValue.GetValue(entry);
            }
            SyncedGestatorSetDisciplines(gestator, defNames, levels);
            __instance.Close();
            return false;
        }

        private static void SyncedGestatorSetDisciplines(Building gestator, string[] defNames, int[] levels)
        {
            if (gestator == null || gestator.Destroyed || defNames == null || levels == null || defNames.Length != levels.Length)
                return;
            if ((bool)fGestDoWork.GetValue(gestator))
                return;
            if (fGestSelectedDisciplines.GetValue(gestator) is IList targetList)
            {
                targetList.Clear();
                for (int i = 0; i < defNames.Length; i++)
                {
                    if (string.IsNullOrEmpty(defNames[i]) || levels[i] <= 0) continue;
                    Def d = GenDefDatabase.GetDefSilentFail(custodesDiscDefType, defNames[i], false);
                    if (d != null)
                        targetList.Add(cCustodesDiscLevel.Invoke(new object[] { d, levels[i] }));
                }
            }
            fGestSelectedMaterial.SetValue(gestator, null);
            fGestSelectedCustomChapterId.SetValue(gestator, -1);
        }

        private static bool PreCustodesBlockPresetSave()
        {
            if (!MP.IsInMultiplayer)
                return true;
            Messages.Message("Saving Custodes custom chapter presets is disabled in Multiplayer; apply the discipline pattern directly to the gestator instead.", MessageTypeDefOf.RejectInput, historical: false);
            return false;
        }

        // --- Building_DecorativeFlag (P1) ---
        private static void PreFlagDialogCtor(Building decoFlag)
        {
            if (MP.IsInMultiplayer && decoFlag != null)
            {
                if (fFlagCurrentPreset != null)
                    flagOrigPreset.GetOrCreateValue(decoFlag).Value = fFlagCurrentPreset.GetValue(decoFlag);
                flagAccepted.GetOrCreateValue(decoFlag).Value = false;
            }
        }

        private static void PostFlagDialogClose(Window __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || flagDlgType == null || !flagDlgType.IsInstanceOfType(__instance))
                return;
            if (fFlagDlgTarget?.GetValue(__instance) is Building flag && !flag.Destroyed)
            {
                bool wasAccepted = flagAccepted.TryGetValue(flag, out StrongBox<bool> acc) && acc.Value;
                if (!wasAccepted)
                    mFlagReset.Invoke(flag, null);
            }
        }

        private static void PostFlagReset(Building __instance)
        {
            if (MP.IsInMultiplayer && !MP.IsExecutingSyncCommand && __instance != null && fFlagCurrentPreset != null
                && flagOrigPreset.TryGetValue(__instance, out StrongBox<object> orig))
            {
                fFlagCurrentPreset.SetValue(__instance, orig.Value);
            }
        }

        private static bool PreFlagSetOriginals(Building __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || __instance == null)
                return true;
            Color c1 = (Color)fFlagColorOne.GetValue(__instance);
            Color c2 = (Color)fFlagColorTwo.GetValue(__instance);
            string icon = fFlagIconPath.GetValue(__instance) as string ?? "";
            string presetName = (fFlagCurrentPreset?.GetValue(__instance) as Def)?.defName ?? "";
            flagAccepted.GetOrCreateValue(__instance).Value = true;
            // Revert local preview (including currentlySelectedPreset) before synced command executes on all PCs
            mFlagReset.Invoke(__instance, null);
            SyncedApplyFlagColour(__instance, c1.r, c1.g, c1.b, c1.a, c2.r, c2.g, c2.b, c2.a, icon, presetName);
            return false;
        }

        private static void SyncedApplyFlagColour(Building flag, float r1, float g1, float b1, float a1, float r2, float g2, float b2, float a2, string iconPath, string presetDefName)
        {
            if (flag == null || flag.Destroyed) return;
            if (fFlagCurrentPreset != null && chapterColourDefType != null)
            {
                Def preset = string.IsNullOrEmpty(presetDefName) ? null : GenDefDatabase.GetDefSilentFail(chapterColourDefType, presetDefName, false);
                fFlagCurrentPreset.SetValue(flag, preset);
                flagOrigPreset.GetOrCreateValue(flag).Value = preset;
            }
            mFlagSetPrimary.Invoke(flag, new object[] { new Color(r1, g1, b1, a1) });
            mFlagSetSecondary.Invoke(flag, new object[] { new Color(r2, g2, b2, a2) });
            mFlagSetInsignia.Invoke(flag, new object[] { string.IsNullOrEmpty(iconPath) ? null : iconPath, string.IsNullOrEmpty(iconPath) });
            mFlagSetOriginals.Invoke(flag, null);
            mFlagNotifyColorChanged?.Invoke(flag, null);
        }
    }

    // =========================================================================
    // Core40k (Phonicmas.RimDark.FrameworkCore) — P0 #8 (Rank Unlock) & P0 #9 (Gene Customization)
    // =========================================================================
    [MpCompatFor("Phonicmas.RimDark.FrameworkCore")]
    public class Field1xCore40kSync
    {
        private const string Tag = "[MPCompat - FIELD1x Core40k] ";

        // ITab_RankSystem
        private static Type compRankInfoType;
        private static Type rankDefType;
        private static FieldInfo fTabPawn;
        private static FieldInfo fTabCompRankInfo;
        private static FieldInfo fTabRedoRankInfo;
        private static MethodInfo mCompUnlockRank;
        private static MethodInfo mCompHasRank;
        private static PropertyInfo pGameCompRankInfo;
        private static MethodInfo mCanHaveMoreOfRank;
        private static MethodInfo mRankIsLimited;
        private static System.WeakReference<object> lastRankTab;

        // Dialog_GeneCustomization
        private static Type geneCustDlgType;
        private static Type compGeneCustType;
        private static Type variantDefType;
        private static Type maskDefType;
        private static Type choiceType;
        private static FieldInfo fDlgPawn;
        private static FieldInfo fDlgComp;
        private static FieldInfo fDlgSnapshot;
        private static FieldInfo fDlgAccepted;
        private static MethodInfo mDlgNewChoices;
        private static FieldInfo fCompChoices;
        private static PropertyInfo pCompChoices;
        private static MethodInfo mCompInvalidate;
        private static MethodInfo mCompRestore;
        private static MethodInfo mCompReconcile;
        private static MethodInfo mCompSetVariant;
        private static MethodInfo mCompChoiceFor;
        private static MethodInfo mCompOnChanged;
        private static FieldInfo fChoiceGene;
        private static FieldInfo fChoiceVariant;
        private static FieldInfo fChoiceSettings;
        private static FieldInfo fSetColor;
        private static FieldInfo fSetColorTwo;
        private static FieldInfo fSetColorThree;
        private static FieldInfo fSetFlipped;
        private static FieldInfo fSetGlow;
        private static FieldInfo fSetMaskDef;
        private static MethodInfo mVariantCanPayCost;
        private static MethodInfo mVariantPayCost;
        // Maps comp -> original snapshot list while a local Dialog_GeneCustomization is open in MP.
        // Simulation stat queries, Reconcile, and Scribe saving swap to the original snapshot so
        // unpaused local UI browsing can never diverge simulation stats or serialized save state.
        private static readonly Dictionary<ThingComp, object> openDialogSnapshots = new Dictionary<ThingComp, object>();

        public Field1xCore40kSync(ModContentPack mod)
        {
            try
            {
                int installed = 0;

                // P0 #8: ITab_RankSystem.UnlockRank(RankDef)
                Type tabType = AccessTools.TypeByName("Core40k.ITab_RankSystem");
                compRankInfoType = AccessTools.TypeByName("Core40k.CompRankInfo");
                rankDefType = AccessTools.TypeByName("Core40k.RankDef");
                Type rankUtilsType = AccessTools.TypeByName("Core40k.RankUtils");
                if (tabType != null && compRankInfoType != null && rankDefType != null)
                {
                    fTabPawn = AccessTools.DeclaredField(tabType, "pawn");
                    fTabCompRankInfo = AccessTools.DeclaredField(tabType, "compRankInfo");
                    fTabRedoRankInfo = AccessTools.DeclaredField(tabType, "redoRankInfo");
                    MethodInfo mTabUnlock = AccessTools.DeclaredMethod(tabType, "UnlockRank", new[] { rankDefType });
                    mCompUnlockRank = AccessTools.Method(compRankInfoType, "UnlockRank", new[] { rankDefType });
                    mCompHasRank = AccessTools.Method(compRankInfoType, "HasRank", new[] { rankDefType });
                    pGameCompRankInfo = AccessTools.Property(compRankInfoType, "GameComponentRankInfo");
                    if (pGameCompRankInfo != null)
                        mCanHaveMoreOfRank = AccessTools.Method(pGameCompRankInfo.PropertyType, "CanHaveMoreOfRank", new[] { rankDefType });
                    if (rankUtilsType != null)
                        mRankIsLimited = AccessTools.Method(rankUtilsType, "IsLimited", new[] { rankDefType });

                    if (fTabPawn != null && fTabCompRankInfo != null && mTabUnlock != null && mCompUnlockRank != null)
                    {
                        MP.RegisterSyncMethod(typeof(Field1xCore40kSync), nameof(SyncedUnlockRank));
                        MpCompat.harmony.Patch(mTabUnlock, prefix: new HarmonyMethod(typeof(Field1xCore40kSync), nameof(PreTabUnlockRank)) { priority = Priority.First });
                        installed++;
                    }
                }

                // P0 #9: Dialog_GeneCustomization.Accept()
                geneCustDlgType = AccessTools.TypeByName("Core40k.Dialog_GeneCustomization");
                compGeneCustType = AccessTools.TypeByName("Core40k.CompGeneCustomization");
                variantDefType = AccessTools.TypeByName("Core40k.GeneVariantDef");
                maskDefType = AccessTools.TypeByName("Core40k.MaskDef");
                choiceType = AccessTools.TypeByName("Core40k.GeneVariantChoice");
                Type settingsType = AccessTools.TypeByName("Core40k.DecorationSettings");
                if (geneCustDlgType != null && compGeneCustType != null && variantDefType != null && choiceType != null && settingsType != null)
                {
                    fDlgPawn = AccessTools.DeclaredField(geneCustDlgType, "pawn");
                    fDlgComp = AccessTools.DeclaredField(geneCustDlgType, "comp");
                    fDlgSnapshot = AccessTools.DeclaredField(geneCustDlgType, "snapshot");
                    fDlgAccepted = AccessTools.DeclaredField(geneCustDlgType, "accepted");
                    mDlgNewChoices = AccessTools.DeclaredMethod(geneCustDlgType, "NewChoices", Type.EmptyTypes);
                    MethodInfo mDlgAccept = AccessTools.DeclaredMethod(geneCustDlgType, "Accept", Type.EmptyTypes);

                    fCompChoices = AccessTools.DeclaredField(compGeneCustType, "choices");
                    pCompChoices = AccessTools.Property(compGeneCustType, "Choices");
                    mCompInvalidate = AccessTools.DeclaredMethod(compGeneCustType, "Invalidate", Type.EmptyTypes);
                    mCompRestore = AccessTools.Method(compGeneCustType, "Restore");
                    mCompReconcile = AccessTools.Method(compGeneCustType, "Reconcile", Type.EmptyTypes);
                    mCompSetVariant = AccessTools.Method(compGeneCustType, "SetVariant", new[] { typeof(GeneDef), variantDefType });
                    mCompChoiceFor = AccessTools.Method(compGeneCustType, "ChoiceFor", new[] { typeof(GeneDef) });
                    mCompOnChanged = AccessTools.Method(compGeneCustType, "OnChanged", Type.EmptyTypes);

                    fChoiceGene = AccessTools.Field(choiceType, "gene");
                    fChoiceVariant = AccessTools.Field(choiceType, "variant");
                    fChoiceSettings = AccessTools.Field(choiceType, "settings");
                    fSetColor = AccessTools.Field(settingsType, "Color");
                    fSetColorTwo = AccessTools.Field(settingsType, "ColorTwo");
                    fSetColorThree = AccessTools.Field(settingsType, "ColorThree");
                    fSetFlipped = AccessTools.Field(settingsType, "Flipped");
                    fSetGlow = AccessTools.Field(settingsType, "GlowEnabled");
                    fSetMaskDef = AccessTools.Field(settingsType, "maskDef");

                    mVariantCanPayCost = AccessTools.Method(variantDefType, "CanPayCost", new[] { typeof(Pawn), typeof(string).MakeByRefType() });
                    mVariantPayCost = AccessTools.Method(variantDefType, "PayCost", new[] { typeof(Pawn) });

                    if (fDlgPawn != null && fDlgComp != null && fDlgSnapshot != null && fDlgAccepted != null
                        && mDlgNewChoices != null && mDlgAccept != null && fCompChoices != null && pCompChoices != null
                        && mCompInvalidate != null && mCompRestore != null && mCompReconcile != null && mCompSetVariant != null
                        && mCompChoiceFor != null && mVariantCanPayCost != null && mVariantPayCost != null)
                    {
                        MP.RegisterSyncMethod(typeof(Field1xCore40kSync), nameof(SyncedApplyGeneCustomization));
                        MpCompat.harmony.Patch(mDlgAccept, prefix: new HarmonyMethod(typeof(Field1xCore40kSync), nameof(PreGeneCustomizationAccept)) { priority = Priority.First });

                        // Track open dialog snapshot so simulation stat queries, Reconcile, and Scribe saving never see unsynced local preview choices
                        ConstructorInfo cDlg = AccessTools.Constructor(geneCustDlgType, new[] { typeof(Pawn) });
                        if (cDlg != null)
                            MpCompat.harmony.Patch(cDlg, postfix: new HarmonyMethod(typeof(Field1xCore40kSync), nameof(PostGeneCustomizationCtor)));
                        MethodInfo mDlgClose = AccessTools.DeclaredMethod(geneCustDlgType, "Close", new[] { typeof(bool) });
                        if (mDlgClose != null)
                            MpCompat.harmony.Patch(mDlgClose, postfix: new HarmonyMethod(typeof(Field1xCore40kSync), nameof(PostGeneCustomizationClose)));
                        MethodInfo mWinPostClose = AccessTools.DeclaredMethod(typeof(Window), nameof(Window.PostClose), Type.EmptyTypes);
                        if (mWinPostClose != null)
                            MpCompat.harmony.Patch(mWinPostClose, postfix: new HarmonyMethod(typeof(Field1xCore40kSync), nameof(PostGeneCustomizationWindowClose)));

                        // Prevent local preview clicks / ctor Reconcile in Dialog_GeneCustomization from mutating pawn hediffs, abilities, or saved choices before Accept
                        MethodInfo mReconcileGrants = AccessTools.DeclaredMethod(compGeneCustType, "ReconcileGrants", Type.EmptyTypes);
                        if (mReconcileGrants != null)
                            MpCompat.harmony.Patch(mReconcileGrants, prefix: new HarmonyMethod(typeof(Field1xCore40kSync), nameof(PreReconcileGrants)) { priority = Priority.First });
                        MethodInfo mRemoveInvalid = AccessTools.DeclaredMethod(compGeneCustType, "RemoveInvalidChoices", Type.EmptyTypes);
                        if (mRemoveInvalid != null)
                            MpCompat.harmony.Patch(mRemoveInvalid, prefix: new HarmonyMethod(typeof(Field1xCore40kSync), nameof(PreRemoveInvalidChoices)) { priority = Priority.First });

                        // Swap preview choices -> original snapshot for simulation ticks (GetStatOffset/GetStatFactor/Reconcile) and save/resync (PostExposeData)
                        MethodInfo mStatOff = AccessTools.DeclaredMethod(compGeneCustType, "GetStatOffset", new[] { typeof(StatDef) });
                        MethodInfo mStatFac = AccessTools.DeclaredMethod(compGeneCustType, "GetStatFactor", new[] { typeof(StatDef) });
                        MethodInfo mExpose = AccessTools.DeclaredMethod(compGeneCustType, "PostExposeData", Type.EmptyTypes);
                        var simSwapPre = new HarmonyMethod(typeof(Field1xCore40kSync), nameof(PreSwapSnapshotForSim)) { priority = Priority.First };
                        var swapFin = new HarmonyMethod(typeof(Field1xCore40kSync), nameof(FinRestorePreviewAfterSwap)) { priority = Priority.Last };
                        if (mStatOff != null)
                            MpCompat.harmony.Patch(mStatOff, prefix: simSwapPre, finalizer: swapFin);
                        if (mStatFac != null)
                            MpCompat.harmony.Patch(mStatFac, prefix: simSwapPre, finalizer: swapFin);
                        MpCompat.harmony.Patch(mCompReconcile, prefix: simSwapPre, finalizer: swapFin);
                        if (mExpose != null)
                            MpCompat.harmony.Patch(mExpose,
                                prefix: new HarmonyMethod(typeof(Field1xCore40kSync), nameof(PreSwapSnapshotForSave)) { priority = Priority.First },
                                finalizer: swapFin);

                        MethodInfo mClearAll = AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
                        if (mClearAll != null)
                            MpCompat.harmony.Patch(mClearAll, postfix: new HarmonyMethod(typeof(Field1xCore40kSync), nameof(ClearOpenDialogs)));
                        installed++;
                    }
                }

                Log.Message($"{Tag}installed {installed}/2 sync groups (ITab_RankSystem.UnlockRank, Dialog_GeneCustomization.Accept).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        // --- ITab_RankSystem ---
        private static bool PreTabUnlockRank(object __instance, Def rank)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || __instance == null || rank == null)
                return true;

            Pawn pawn = fTabPawn.GetValue(__instance) as Pawn;
            if (pawn == null || pawn.Destroyed)
                return false;

            lastRankTab = new System.WeakReference<object>(__instance);
            SyncedUnlockRank(pawn, rank.defName);
            return false;
        }

        private static void SyncedUnlockRank(Pawn pawn, string rankDefName)
        {
            if (pawn == null || pawn.Destroyed || string.IsNullOrEmpty(rankDefName)) return;
            Def rankDef = GenDefDatabase.GetDefSilentFail(rankDefType, rankDefName, false);
            if (rankDef == null) return;

            ThingComp comp = null;
            List<ThingComp> comps = pawn.AllComps;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    if (comps[i] != null && compRankInfoType.IsInstanceOfType(comps[i]))
                    {
                        comp = comps[i];
                        break;
                    }
                }
            }
            if (comp == null) return;
            if (mCompHasRank != null && (bool)mCompHasRank.Invoke(comp, new object[] { rankDef }))
                return;

            // Re-validate rank limit inside the synced command so two concurrent clicks cannot exceed cap
            if (mRankIsLimited != null && pGameCompRankInfo != null && mCanHaveMoreOfRank != null)
            {
                if ((bool)mRankIsLimited.Invoke(null, new object[] { rankDef }))
                {
                    object gc = pGameCompRankInfo.GetValue(comp);
                    if (gc != null && !(bool)mCanHaveMoreOfRank.Invoke(gc, new object[] { rankDef }))
                    {
                        if (MP.IsExecutingSyncCommandIssuedBySelf)
                            Messages.Message("BEWH.Framework.RankSystem.RankLimitReached".Translate(rankDef.label), pawn, MessageTypeDefOf.RejectInput, historical: false);
                        return;
                    }
                }
            }

            mCompUnlockRank.Invoke(comp, new object[] { rankDef });

            // Refresh open ITab_RankSystem after the synced unlock actually lands
            if (fTabRedoRankInfo != null && lastRankTab != null && lastRankTab.TryGetTarget(out object tab) && tab != null)
            {
                if (ReferenceEquals(fTabPawn.GetValue(tab), pawn))
                    fTabRedoRankInfo.SetValue(tab, true);
            }
        }

        // --- Dialog_GeneCustomization ---
        private static void ClearOpenDialogs()
        {
            openDialogSnapshots.Clear();
            lastRankTab = null;
        }

        private static void PostGeneCustomizationCtor(Window __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            if (fDlgComp.GetValue(__instance) is ThingComp comp)
            {
                object snapshot = fDlgSnapshot.GetValue(__instance);
                if (snapshot != null)
                    openDialogSnapshots[comp] = snapshot;
            }
        }

        private static void PostGeneCustomizationClose(Window __instance)
        {
            if (__instance == null)
                return;
            if (fDlgComp.GetValue(__instance) is ThingComp comp)
                openDialogSnapshots.Remove(comp);
        }

        private static void PostGeneCustomizationWindowClose(Window __instance)
        {
            if (__instance == null || geneCustDlgType == null || !geneCustDlgType.IsInstanceOfType(__instance))
                return;
            if (fDlgComp.GetValue(__instance) is ThingComp comp && openDialogSnapshots.TryGetValue(comp, out object origSnap))
            {
                openDialogSnapshots.Remove(comp);
                bool wasAccepted = (bool)fDlgAccepted.GetValue(__instance);
                if (!wasAccepted && origSnap != null)
                    mCompRestore.Invoke(comp, new[] { origSnap });
            }
        }

        private static bool PreReconcileGrants()
        {
            // Never add/remove pawn hediffs or abilities locally during UI preview before SyncedApplyGeneCustomization runs
            return !MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand;
        }

        private static bool PreRemoveInvalidChoices(ref bool __result)
        {
            if (MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand)
            {
                __result = false;
                return false;
            }
            return true;
        }

        private static void PreSwapSnapshotForSim(ThingComp __instance, out object __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || MP.InInterface || openDialogSnapshots.Count == 0 || __instance == null)
                return;
            if (openDialogSnapshots.TryGetValue(__instance, out object origSnapshot) && origSnapshot != null)
            {
                object cur = fCompChoices.GetValue(__instance);
                if (ReferenceEquals(cur, origSnapshot))
                    return;
                __state = cur;
                fCompChoices.SetValue(__instance, origSnapshot);
                mCompInvalidate.Invoke(__instance, null);
            }
        }

        private static void PreSwapSnapshotForSave(ThingComp __instance, out object __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Saving || openDialogSnapshots.Count == 0 || __instance == null)
                return;
            if (openDialogSnapshots.TryGetValue(__instance, out object origSnapshot) && origSnapshot != null)
            {
                object cur = fCompChoices.GetValue(__instance);
                if (ReferenceEquals(cur, origSnapshot))
                    return;
                __state = cur;
                fCompChoices.SetValue(__instance, origSnapshot);
            }
        }

        private static Exception FinRestorePreviewAfterSwap(ThingComp __instance, object __state, Exception __exception)
        {
            if (__state != null && __instance != null)
            {
                fCompChoices.SetValue(__instance, __state);
                mCompInvalidate.Invoke(__instance, null);
            }
            return __exception;
        }

        private static bool PreGeneCustomizationAccept(Window __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || __instance == null)
                return true;

            Pawn pawn = fDlgPawn.GetValue(__instance) as Pawn;
            ThingComp comp = fDlgComp.GetValue(__instance) as ThingComp;
            object snapshot = fDlgSnapshot.GetValue(__instance);
            if (pawn == null || comp == null || snapshot == null)
                return false;

            // 1. Local affordability pre-check (matches Dialog_GeneCustomization.Accept lines 762-770)
            if (mDlgNewChoices.Invoke(__instance, null) is IList newChoices)
            {
                for (int i = 0; i < newChoices.Count; i++)
                {
                    object ch = newChoices[i];
                    object variant = ch == null ? null : fChoiceVariant.GetValue(ch);
                    if (variant == null) continue;
                    object[] args = { pawn, null };
                    if (!(bool)mVariantCanPayCost.Invoke(variant, args))
                    {
                        Def vDef = variant as Def;
                        string reason = args[1] as string ?? string.Empty;
                        Messages.Message("BEWH.Framework.GeneCustomization.CannotPay".Translate(vDef != null ? vDef.LabelCap : (TaggedString)"", reason), pawn, MessageTypeDefOf.RejectInput, historical: false);
                        return false;
                    }
                }
            }

            // 2. Pack complete target Choices state into MP-native primitive arrays
            var choices = pCompChoices.GetValue(comp) as IList;
            int n = choices?.Count ?? 0;
            string[] geneNames = new string[n];
            string[] variantNames = new string[n];
            string[] maskNames = new string[n];
            float[] colors = new float[n * 12]; // 3 colors * 4 channels
            bool[] flags = new bool[n * 2];     // Flipped, GlowEnabled

            for (int i = 0; i < n; i++)
            {
                object ch = choices[i];
                Def gDef = fChoiceGene.GetValue(ch) as Def;
                Def vDef = fChoiceVariant.GetValue(ch) as Def;
                object s = fChoiceSettings.GetValue(ch);
                geneNames[i] = gDef?.defName ?? "";
                variantNames[i] = vDef?.defName ?? "";
                Def mDef = s == null ? null : fSetMaskDef.GetValue(s) as Def;
                maskNames[i] = mDef?.defName ?? "";
                Color c1 = s != null ? (Color)fSetColor.GetValue(s) : Color.white;
                Color c2 = s != null ? (Color)fSetColorTwo.GetValue(s) : Color.white;
                Color c3 = s != null ? (Color)fSetColorThree.GetValue(s) : Color.white;
                int ci = i * 12;
                colors[ci + 0] = c1.r; colors[ci + 1] = c1.g; colors[ci + 2] = c1.b; colors[ci + 3] = c1.a;
                colors[ci + 4] = c2.r; colors[ci + 5] = c2.g; colors[ci + 6] = c2.b; colors[ci + 7] = c2.a;
                colors[ci + 8] = c3.r; colors[ci + 9] = c3.g; colors[ci + 10] = c3.b; colors[ci + 11] = c3.a;
                flags[i * 2 + 0] = s != null && (bool)fSetFlipped.GetValue(s);
                flags[i * 2 + 1] = s != null && (bool)fSetGlow.GetValue(s);
            }

            // 3. Revert local preview state BEFORE dispatching sync command (zero in-flight divergence!)
            openDialogSnapshots.Remove(comp);
            mCompRestore.Invoke(comp, new[] { snapshot });
            fDlgAccepted.SetValue(__instance, true);
            SyncedApplyGeneCustomization(pawn, geneNames, variantNames, maskNames, colors, flags);
            __instance.Close();
            return false;
        }

        private static void SyncedApplyGeneCustomization(Pawn pawn, string[] geneNames, string[] variantNames, string[] maskNames, float[] colors, bool[] flags)
        {
            if (pawn == null || pawn.Destroyed || geneNames == null || variantNames == null) return;
            ThingComp comp = null;
            List<ThingComp> comps = pawn.AllComps;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    if (comps[i] != null && compGeneCustType.IsInstanceOfType(comps[i]))
                    {
                        comp = comps[i];
                        break;
                    }
                }
            }
            if (comp == null) return;

            // If another local player currently has Dialog_GeneCustomization open for this exact pawn/comp,
            // close their preview dialog cleanly and restore comp.choices to its pre-dialog snapshot FIRST so
            // existing-choice cost checks, Reconcile(), and future dialog Close() stay 100% deterministic across peers.
            if (openDialogSnapshots.TryGetValue(comp, out object openSnap))
            {
                openDialogSnapshots.Remove(comp);
                if (geneCustDlgType != null && Find.WindowStack?.Windows != null)
                {
                    var wins = new List<Window>(Find.WindowStack.Windows);
                    for (int i = 0; i < wins.Count; i++)
                    {
                        Window w = wins[i];
                        if (w != null && geneCustDlgType.IsInstanceOfType(w) && ReferenceEquals(fDlgComp.GetValue(w), comp))
                        {
                            fDlgAccepted.SetValue(w, true);
                            Find.WindowStack.TryRemove(w, false);
                        }
                    }
                }
                if (openSnap != null)
                    mCompRestore.Invoke(comp, new[] { openSnap });
            }

            int n = geneNames.Length;
            if (variantNames.Length != n || (maskNames != null && maskNames.Length != n)
                || (colors != null && colors.Length != n * 12) || (flags != null && flags.Length != n * 2))
                return;

            // Collect existing (gene, variant) pairs to identify newly-added variants that must pay cost
            var existing = new HashSet<(GeneDef, Def)>();
            var curChoices = pCompChoices.GetValue(comp) as IList;
            if (curChoices != null)
            {
                for (int i = 0; i < curChoices.Count; i++)
                {
                    object ch = curChoices[i];
                    if (ch != null && fChoiceGene.GetValue(ch) is GeneDef eg && fChoiceVariant.GetValue(ch) is Def ev)
                        existing.Add((eg, ev));
                }
            }

            // Resolve targets and verify CanPayCost on all newly-added choices BEFORE mutating anything
            var targetPairs = new List<(GeneDef gene, Def variant, int idx)>(n);
            var toPay = new List<Def>();
            var targetGenes = new HashSet<GeneDef>();
            for (int i = 0; i < n; i++)
            {
                if (string.IsNullOrEmpty(geneNames[i]) || string.IsNullOrEmpty(variantNames[i]))
                    continue;
                GeneDef gDef = DefDatabase<GeneDef>.GetNamedSilentFail(geneNames[i]);
                Def vDef = GenDefDatabase.GetDefSilentFail(variantDefType, variantNames[i], false);
                if (gDef == null || vDef == null)
                    continue;
                targetPairs.Add((gDef, vDef, i));
                targetGenes.Add(gDef);
                if (!existing.Contains((gDef, vDef)))
                {
                    object[] args = { pawn, null };
                    if (!(bool)mVariantCanPayCost.Invoke(vDef, args))
                    {
                        if (MP.IsExecutingSyncCommandIssuedBySelf)
                            Messages.Message("BEWH.Framework.GeneCustomization.CannotPay".Translate(vDef.LabelCap, args[1] as string ?? string.Empty), pawn, MessageTypeDefOf.RejectInput, historical: false);
                        return;
                    }
                    toPay.Add(vDef);
                }
            }

            // Remove choices for genes no longer present in target set
            if (curChoices != null)
            {
                var toRemove = new List<GeneDef>();
                for (int i = 0; i < curChoices.Count; i++)
                {
                    object ch = curChoices[i];
                    if (ch != null && fChoiceGene.GetValue(ch) is GeneDef eg && !targetGenes.Contains(eg))
                        toRemove.Add(eg);
                }
                for (int i = 0; i < toRemove.Count; i++)
                    mCompSetVariant.Invoke(comp, new object[] { toRemove[i], null });
            }

            // Apply variants & decoration settings
            for (int i = 0; i < targetPairs.Count; i++)
            {
                var (gDef, vDef, idx) = targetPairs[i];
                mCompSetVariant.Invoke(comp, new object[] { gDef, vDef });
                object ch = mCompChoiceFor.Invoke(comp, new object[] { gDef });
                object s = ch == null ? null : fChoiceSettings.GetValue(ch);
                if (s != null && colors != null && flags != null)
                {
                    int ci = idx * 12;
                    fSetColor.SetValue(s, new Color(colors[ci + 0], colors[ci + 1], colors[ci + 2], colors[ci + 3]));
                    fSetColorTwo.SetValue(s, new Color(colors[ci + 4], colors[ci + 5], colors[ci + 6], colors[ci + 7]));
                    fSetColorThree.SetValue(s, new Color(colors[ci + 8], colors[ci + 9], colors[ci + 10], colors[ci + 11]));
                    fSetFlipped.SetValue(s, flags[idx * 2 + 0]);
                    fSetGlow.SetValue(s, flags[idx * 2 + 1]);
                    if (maskDefType != null && maskNames != null)
                    {
                        Def mDef = string.IsNullOrEmpty(maskNames[idx]) ? null : GenDefDatabase.GetDefSilentFail(maskDefType, maskNames[idx], false);
                        fSetMaskDef.SetValue(s, mDef);
                    }
                }
            }

            for (int i = 0; i < toPay.Count; i++)
                mVariantPayCost.Invoke(toPay[i], new object[] { pawn });

            mCompOnChanged?.Invoke(comp, null);
            mCompReconcile.Invoke(comp, null);
        }
    }
}
