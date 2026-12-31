using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using RimWorld.QuestGen;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Profile;

namespace Multiplayer.Compat
{
    // =========================================================================
    // Vlad's 2026-12-31 Field 1.7 Co-op Audit Wave (rimmingHQ.md)
    // Covers Cat A (#1–#2), Cat B (#3), Cat C (#5–#13, #15–#16, #18–#23, #25),
    // Cat D (#28, #31), Cat E (#33), and Rarer Clicks (#1–#4, #6–#8, #10).
    // (Items #4, #14, #17, #24, #26, #29, #30, #32, #34, #35, #36, Rarer #5 & #9
    //  were patched directly in their existing dedicated files.)
    // =========================================================================

    // =========================================================================
    // #1. [AV] Mechanoid Skins (veltaris.mechanoidskins)
    //     - Lazy sculptureData init in draw/GetMinifiedSkinGraphic burns Rand per PC
    //     - Unconditional temp MechSculptureData in GetMinifiedSkinGraphic & Plushie.TreasureGraphic
    // =========================================================================
    [MpCompatFor("veltaris.mechanoidskins")]
    internal class VladHq_MechanoidSkins
    {
        private const string Tag = "[MPCompat - MechanoidSkins] ";
        private static Type sculptureT, dataT, plushieT;
        private static FieldInfo fData, fBaseScale, fUseDefaultZ, fSpecZ, fUseOutline;
        private static ConstructorInfo ctorData;

        public VladHq_MechanoidSkins(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladHq_MechanoidSkins);
                int patched = 0;

                sculptureT = AccessTools.TypeByName("AV_MechanoidSkins.Sculpture.Building_MechanoidSculpture");
                dataT = AccessTools.TypeByName("AV_MechanoidSkins.Sculpture.MechSculptureData");
                plushieT = AccessTools.TypeByName("AV_MechanoidSkins.Sculpture.Building_MechanoidPlushie");
                if (sculptureT == null || dataT == null) return;

                fData = AccessTools.Field(sculptureT, "sculptureData");
                fBaseScale = AccessTools.Field(sculptureT, "BaseScale");
                fUseDefaultZ = AccessTools.Field(sculptureT, "UseDefaultScalingZOffset");
                fSpecZ = AccessTools.Field(sculptureT, "SpecificZOffset");
                fUseOutline = AccessTools.Field(sculptureT, "UseOutline");
                ctorData = dataT.GetConstructor(new[] { typeof(IntVec2), typeof(float), typeof(bool), typeof(float), typeof(bool) });

                var mPostMake = AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.PostMake));
                if (mPostMake != null && fData != null && ctorData != null)
                {
                    h.Patch(mPostMake, postfix: new HarmonyMethod(me, nameof(PostThingMake)));
                    patched++;
                }

                var preRand = new HarmonyMethod(me, nameof(PreSeedRand));
                var finRand = new HarmonyMethod(me, nameof(FinPopRand));
                foreach (var name in new[] { "GetMinifiedSkinGraphic", "DrawMechAt", "GetSkinGraphic", "GetSkinOutlineGraphic" })
                {
                    var m = AccessTools.DeclaredMethod(sculptureT, name);
                    if (m != null) { h.Patch(m, prefix: preRand, finalizer: finRand); patched++; }
                }
                if (plushieT != null)
                {
                    var mTreas = AccessTools.DeclaredMethod(plushieT, "TreasureGraphic");
                    if (mTreas != null) { h.Patch(mTreas, prefix: preRand, finalizer: finRand); patched++; }
                }

                Log.Message($"{Tag}Patched {patched} sculpture/plushie deterministic init & draw-Rand hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PostThingMake(Thing __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || !sculptureT.IsInstanceOfType(__instance)) return;
            if (fData.GetValue(__instance) != null) return;
            Rand.PushState(__instance.thingIDNumber);
            try
            {
                var d = ctorData.Invoke(new object[]
                {
                    __instance.def.size,
                    fBaseScale != null ? (float)fBaseScale.GetValue(__instance) : 1.2f,
                    fUseDefaultZ == null || (bool)fUseDefaultZ.GetValue(__instance),
                    fSpecZ != null ? (float)fSpecZ.GetValue(__instance) : 0f,
                    fUseOutline != null && (bool)fUseOutline.GetValue(__instance)
                });
                fData.SetValue(__instance, d);
            }
            finally { Rand.PopState(); }
        }

        private static void PreSeedRand(Thing __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance == null) return;
            Rand.PushState(__instance.thingIDNumber);
            __state = true;
        }

        private static void FinPopRand(bool __state)
        {
            if (__state) Rand.PopState();
        }
    }

    // =========================================================================
    // #2. Statue of Animal (zal.statueofanimal)
    //     - Lazy InitStatue in MinifiedStatueOfAnimal.DrawAt reads per-PC presets/settings & burns Rand
    //     - Pedestal gizmo, Dialog_NameStatue, Window_EditStatue, CopyFromPet, Dialog_PresetList unsynced
    // =========================================================================
    [MpCompatFor("zal.statueofanimal")]
    internal class VladHq_StatueOfAnimal
    {
        private const string Tag = "[MPCompat - StatueOfAnimal] ";
        private static Type statueT, dataT, baseEnumT, editWinT, nameDlgT, presetDlgT;
        private static FieldInfo fName, fData, fBaseType;
        private static FieldInfo fPawnKind, fLifeStage, fGender, fOffset, fScale, fPacked;
        private static FieldInfo fEditStatue, fNameStatue, fPresetStatue;
        private static PropertyInfo pIsValid;
        private static ConstructorInfo ctorData;
        private static MethodInfo mResolveGraphics, mResolveBaseGraphic;

        private struct StatueSnap
        {
            public bool Active;
            public Thing Statue;
            public PawnKindDef Kind;
            public int LifeStage, Gender;
            public Vector2 Offset;
            public float Scale;
            public bool Packed;
            public string Name;
        }

        public VladHq_StatueOfAnimal(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladHq_StatueOfAnimal);
                int patched = 0;

                statueT = AccessTools.TypeByName("StatueOfAnimal.Building_StatueOfAnimal");
                dataT = AccessTools.TypeByName("StatueOfAnimal.StatueOfAnimalData");
                baseEnumT = AccessTools.TypeByName("StatueOfAnimal.BaseGraphicType");
                editWinT = AccessTools.TypeByName("StatueOfAnimal.Window_EditStatue");
                nameDlgT = AccessTools.TypeByName("StatueOfAnimal.Dialog_NameStatue");
                presetDlgT = AccessTools.TypeByName("StatueOfAnimal.Dialog_PresetList");
                if (statueT == null || dataT == null) return;

                fName = AccessTools.Field(statueT, "name");
                fData = AccessTools.Field(statueT, "dataStatue");
                fBaseType = AccessTools.Field(statueT, "baseGraphicType");
                pIsValid = AccessTools.Property(statueT, "IsValid");
                fPawnKind = AccessTools.Field(dataT, "pawnKindDef");
                fLifeStage = AccessTools.Field(dataT, "lifeStageIndex");
                fGender = AccessTools.Field(dataT, "gender");
                fOffset = AccessTools.Field(dataT, "offset");
                fScale = AccessTools.Field(dataT, "scale");
                fPacked = AccessTools.Field(dataT, "packed");
                ctorData = dataT.GetConstructor(new[] { typeof(Color) });
                mResolveGraphics = statueT.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name == "ResolveGraphics" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.IsEnum);
                mResolveBaseGraphic = AccessTools.DeclaredMethod(statueT, "ResolveBaseGraphic", Type.EmptyTypes);

                var mInit = AccessTools.DeclaredMethod(statueT, "InitStatue", Type.EmptyTypes);
                if (mInit != null && ctorData != null && fData != null)
                {
                    h.Patch(mInit, prefix: new HarmonyMethod(me, nameof(PreInitStatue)) { priority = Priority.First });
                    var mPostMake = AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.PostMake));
                    if (mPostMake != null)
                        h.Patch(mPostMake, postfix: new HarmonyMethod(me, nameof(PostThingMake)));
                    patched++;
                }

                var mGiz = AccessTools.DeclaredMethod(statueT, "GetStatueGizmos", Type.EmptyTypes);
                if (mGiz != null && fBaseType != null && baseEnumT != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncSetBaseGraphic)).CancelIfAnyArgNull();
                    h.Patch(mGiz, postfix: new HarmonyMethod(me, nameof(PostStatueGizmos)) { priority = Priority.Last });
                    patched++;
                }

                if (fPawnKind != null && fLifeStage != null && fGender != null && fOffset != null && fScale != null && fPacked != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncSetStatueState));
                    if (editWinT != null)
                    {
                        fEditStatue = AccessTools.Field(editWinT, "statue") ?? editWinT.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).FirstOrDefault(f => f.FieldType == statueT);
                        var mDoWin = AccessTools.DeclaredMethod(editWinT, "DoWindowContents", new[] { typeof(Rect) });
                        if (fEditStatue != null && mDoWin != null)
                        {
                            h.Patch(mDoWin,
                                prefix: new HarmonyMethod(me, nameof(PreEditWindow)),
                                finalizer: new HarmonyMethod(me, nameof(FinWindowSync)));
                            patched++;
                        }
                        var mCopyPet = AccessTools.DeclaredMethod(editWinT, "CopyFromPet", Type.EmptyTypes);
                        if (fEditStatue != null && mCopyPet != null)
                        {
                            h.Patch(mCopyPet, postfix: new HarmonyMethod(me, nameof(PostCopyFromPet)));
                            patched++;
                        }
                    }
                    if (nameDlgT != null)
                    {
                        fNameStatue = AccessTools.Field(nameDlgT, "statue") ?? nameDlgT.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).FirstOrDefault(f => f.FieldType == statueT);
                        var mDoWin = AccessTools.DeclaredMethod(nameDlgT, "DoWindowContents", new[] { typeof(Rect) });
                        if (fNameStatue != null && mDoWin != null)
                        {
                            h.Patch(mDoWin,
                                prefix: new HarmonyMethod(me, nameof(PreNameWindow)),
                                finalizer: new HarmonyMethod(me, nameof(FinWindowSync)));
                            patched++;
                        }
                    }
                    if (presetDlgT != null)
                    {
                        fPresetStatue = AccessTools.Field(presetDlgT, "statue") ?? presetDlgT.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).FirstOrDefault(f => f.FieldType == statueT);
                        var mLoad = AccessTools.DeclaredMethod(presetDlgT, "Load");
                        if (fPresetStatue != null && mLoad != null)
                        {
                            h.Patch(mLoad,
                                prefix: new HarmonyMethod(me, nameof(PrePresetLoad)),
                                finalizer: new HarmonyMethod(me, nameof(FinWindowSync)));
                            patched++;
                        }
                    }
                }

                Log.Message($"{Tag}Patched {patched} Statue of Animal deterministic init & UI sync hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PostThingMake(Thing __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || !statueT.IsInstanceOfType(__instance)) return;
            if (pIsValid != null && (bool)pIsValid.GetValue(__instance)) return;
            DeterministicInit(__instance);
        }

        private static bool PreInitStatue(Thing __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            DeterministicInit(__instance);
            return false;
        }

        private static void DeterministicInit(Thing statue)
        {
            Rand.PushState(statue.thingIDNumber);
            try
            {
                var d = ctorData.Invoke(new object[] { statue.DrawColor });
                fData.SetValue(statue, d);
                var pk = fPawnKind?.GetValue(d) as PawnKindDef;
                fName?.SetValue(statue, pk != null ? pk.LabelCap.ToString() : "");
            }
            finally { Rand.PopState(); }
        }

        private static IEnumerable<Gizmo> PostStatueGizmos(IEnumerable<Gizmo> __result, Thing __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || __result == null) return __result;
            var list = __result.ToList();
            var statue = __instance;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is Command_Action cmd && cmd.action != null)
                {
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) { orig(); return; }
                        int prev = Convert.ToInt32(fBaseType.GetValue(statue));
                        orig();
                        int next = Convert.ToInt32(fBaseType.GetValue(statue));
                        if (next != prev)
                        {
                            fBaseType.SetValue(statue, Enum.ToObject(baseEnumT, prev));
                            mResolveBaseGraphic?.Invoke(statue, null);
                            SyncSetBaseGraphic(statue, next);
                        }
                    };
                }
            }
            return list;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetBaseGraphic(Thing statue, int baseTypeVal)
        {
            if (statue == null || statue.Destroyed || !statueT.IsInstanceOfType(statue)) return;
            fBaseType.SetValue(statue, Enum.ToObject(baseEnumT, baseTypeVal));
            mResolveBaseGraphic?.Invoke(statue, null);
        }

        private static StatueSnap Capture(Thing statue)
        {
            if (statue == null) return default;
            var d = fData.GetValue(statue);
            if (d == null) return default;
            return new StatueSnap
            {
                Active = true,
                Statue = statue,
                Kind = fPawnKind.GetValue(d) as PawnKindDef,
                LifeStage = (int)fLifeStage.GetValue(d),
                Gender = Convert.ToInt32(fGender.GetValue(d)),
                Offset = (Vector2)fOffset.GetValue(d),
                Scale = (float)fScale.GetValue(d),
                Packed = (bool)fPacked.GetValue(d),
                Name = fName?.GetValue(statue) as string ?? ""
            };
        }

        private static bool Changed(StatueSnap a, StatueSnap b)
        {
            return a.Kind != b.Kind || a.LifeStage != b.LifeStage || a.Gender != b.Gender ||
                   a.Offset != b.Offset || !Mathf.Approximately(a.Scale, b.Scale) ||
                   a.Packed != b.Packed || a.Name != b.Name;
        }

        private static void ApplySnap(Thing statue, PawnKindDef kind, int lifeStage, int gender, Vector2 offset, float scale, bool packed, string name)
        {
            var d = fData.GetValue(statue);
            if (d == null) return;
            if (kind != null) fPawnKind.SetValue(d, kind);
            fLifeStage.SetValue(d, lifeStage);
            fGender.SetValue(d, Enum.ToObject(fGender.FieldType, gender));
            fOffset.SetValue(d, offset);
            fScale.SetValue(d, scale);
            fPacked.SetValue(d, packed);
            fName?.SetValue(statue, name ?? "");
            InvokeResolveGraphics(statue);
        }

        private static void InvokeResolveGraphics(Thing statue)
        {
            if (mResolveGraphics == null) return;
            var p = mResolveGraphics.GetParameters();
            if (p.Length == 1)
                mResolveGraphics.Invoke(statue, new object[] { Enum.ToObject(p[0].ParameterType, 0) });
        }

        private static void PreEditWindow(object __instance, out StatueSnap __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return;
            __state = Capture(fEditStatue?.GetValue(__instance) as Thing);
        }

        private static void PreNameWindow(object __instance, out StatueSnap __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return;
            __state = Capture(fNameStatue?.GetValue(__instance) as Thing);
        }

        private static void PrePresetLoad(object __instance, out StatueSnap __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return;
            __state = Capture(fPresetStatue?.GetValue(__instance) as Thing);
        }

        private static void FinWindowSync(StatueSnap __state)
        {
            if (!__state.Active || __state.Statue == null) return;
            var after = Capture(__state.Statue);
            if (!after.Active || !Changed(__state, after)) return;
            ApplySnap(__state.Statue, __state.Kind, __state.LifeStage, __state.Gender, __state.Offset, __state.Scale, __state.Packed, __state.Name);
            SyncSetStatueState(__state.Statue, after.Kind, after.LifeStage, after.Gender, after.Offset, after.Scale, after.Packed, after.Name);
        }

        private static void PostCopyFromPet(object __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return;
            var statue = fEditStatue?.GetValue(__instance) as Thing;
            var wins = Find.WindowStack?.Windows;
            if (statue == null || wins == null || wins.Count == 0) return;
            if (wins[wins.Count - 1] is not FloatMenu fm || fm.options == null) return;
            for (int i = 0; i < fm.options.Count; i++)
            {
                var opt = fm.options[i];
                if (opt?.action == null) continue;
                var orig = opt.action;
                opt.action = () =>
                {
                    var before = Capture(statue);
                    orig();
                    var after = Capture(statue);
                    if (before.Active && after.Active && Changed(before, after))
                    {
                        ApplySnap(statue, before.Kind, before.LifeStage, before.Gender, before.Offset, before.Scale, before.Packed, before.Name);
                        SyncSetStatueState(statue, after.Kind, after.LifeStage, after.Gender, after.Offset, after.Scale, after.Packed, after.Name);
                    }
                };
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetStatueState(Thing statue, PawnKindDef kind, int lifeStage, int gender, Vector2 offset, float scale, bool packed, string name)
        {
            if (statue == null || statue.Destroyed || !statueT.IsInstanceOfType(statue)) return;
            ApplySnap(statue, kind, lifeStage, gender, offset, scale, packed, name);
        }
    }

    // =========================================================================
    // #3. Modern Empire Tab (astryl.modernempiretab)
    //     - RoyaltyTabWorker_ModernHierarchy.Notify_Open & OpenInviteMenu
    //     - RoyaltyTabWorker_ModernVassals.DoPotentialVassal & DoDeliverButton
    //     - GameComponent_EmpireWarmup.Warmup (per-PC setting)
    // =========================================================================
    [MpCompatFor("astryl.modernempiretab")]
    internal class VladHq_ModernEmpireTab
    {
        private const string Tag = "[MPCompat - ModernEmpireTab] ";
        private static MethodInfo mNotifyColonists, mRefreshPawns, mAllColonistsWithTitle, mTitleIndex;
        private static PropertyInfo pHierarchyInst, pTitleHolders;
        private static FieldInfo fNobleVisitDef, fTabParent, fParentDevMode;
        private static FieldInfo fTitheLord, fTitheDays, fTitheSetting, fTitheSettlement;
        private static Type vassalCompT, titheSettingEnumT;
        private static PropertyInfo pVassalInst;
        private static MethodInfo mGetTitheInfo;

        private struct VassalSnap
        {
            public bool Active;
            public object Vassal;
            public Settlement Settlement;
            public Pawn Lord;
            public int Days;
            public int Setting;
        }

        public VladHq_ModernEmpireTab(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladHq_ModernEmpireTab);
                int patched = 0;

                var empUtilT = AccessTools.TypeByName("VFEEmpire.EmpireUtility");
                var hierCompT = AccessTools.TypeByName("VFEEmpire.WorldComponent_Hierarchy");
                var defOfT = AccessTools.TypeByName("VFEEmpire.VFEE_DefOf");
                var modHierT = AccessTools.TypeByName("ModernEmpireTab.RoyaltyTabWorker_ModernHierarchy");
                var modVasT = AccessTools.TypeByName("ModernEmpireTab.RoyaltyTabWorker_ModernVassals");
                var titleUtilT = AccessTools.TypeByName("VFEEmpire.EmpireTitleUtility");
                var titheT = AccessTools.TypeByName("VFEEmpire.TitheInfo");
                vassalCompT = AccessTools.TypeByName("VFEEmpire.WorldComponent_Vassals");
                var warmupT = AccessTools.TypeByName("ModernEmpireTab.GameComponent_EmpireWarmup");

                mNotifyColonists = empUtilT == null ? null : AccessTools.DeclaredMethod(empUtilT, "Notify_ColonistsChanged");
                mAllColonistsWithTitle = empUtilT == null ? null : AccessTools.DeclaredMethod(empUtilT, "AllColonistsWithTitle");
                pHierarchyInst = hierCompT == null ? null : AccessTools.Property(hierCompT, "Instance");
                pTitleHolders = hierCompT == null ? null : AccessTools.Property(hierCompT, "TitleHolders");
                mRefreshPawns = hierCompT == null ? null : AccessTools.DeclaredMethod(hierCompT, "RefreshPawns", new[] { typeof(bool) });
                fNobleVisitDef = defOfT == null ? null : AccessTools.Field(defOfT, "VFEE_NobleVisit");
                mTitleIndex = titleUtilT == null ? null : AccessTools.DeclaredMethod(titleUtilT, "TitleIndex", new[] { typeof(RoyalTitleDef) });

                if (modHierT != null)
                {
                    fTabParent = AccessTools.Field(modHierT, "parent");
                    if (fTabParent != null) fParentDevMode = AccessTools.Field(fTabParent.FieldType, "DevMode");

                    var mOpen = AccessTools.DeclaredMethod(modHierT, "Notify_Open", Type.EmptyTypes);
                    if (mOpen != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncRefreshModernHierarchy));
                        h.Patch(mOpen, prefix: new HarmonyMethod(me, nameof(PreNotifyOpen)));
                        patched++;
                    }
                    var mInvite = AccessTools.DeclaredMethod(modHierT, "OpenInviteMenu", new[] { typeof(Pawn), typeof(RoyalTitleDef), typeof(Faction) });
                    if (mInvite != null && mAllColonistsWithTitle != null && mTitleIndex != null && fNobleVisitDef != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncInviteModernNoble));
                        h.Patch(mInvite, prefix: new HarmonyMethod(me, nameof(PreOpenInviteMenu)) { priority = Priority.First });
                        patched++;
                    }
                }

                if (modVasT != null && titheT != null && vassalCompT != null)
                {
                    fTitheLord = AccessTools.Field(titheT, "Lord");
                    fTitheDays = AccessTools.Field(titheT, "DaysSinceDelivery");
                    fTitheSetting = AccessTools.Field(titheT, "Setting");
                    fTitheSettlement = AccessTools.Field(titheT, "Settlement");
                    titheSettingEnumT = fTitheSetting?.FieldType;
                    pVassalInst = AccessTools.Property(vassalCompT, "Instance");
                    mGetTitheInfo = AccessTools.DeclaredMethod(vassalCompT, "GetTitheInfo", new[] { typeof(Settlement) });

                    if (fTitheLord != null && fTitheDays != null && fTitheSetting != null && fTitheSettlement != null && mGetTitheInfo != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncVassalState));
                        var mPot = AccessTools.DeclaredMethod(modVasT, "DoPotentialVassal");
                        if (mPot != null)
                        {
                            h.Patch(mPot,
                                prefix: new HarmonyMethod(me, nameof(PreDoPotentialVassal)),
                                finalizer: new HarmonyMethod(me, nameof(FinDoPotentialVassal)));
                            patched++;
                        }
                        var mDel = AccessTools.DeclaredMethod(modVasT, "DoDeliverButton");
                        if (mDel != null)
                        {
                            h.Patch(mDel,
                                prefix: new HarmonyMethod(me, nameof(PreDoDeliverButton)),
                                postfix: new HarmonyMethod(me, nameof(PostDoDeliverButton)));
                            patched++;
                        }
                    }
                }

                if (warmupT != null)
                {
                    var mWarmup = AccessTools.DeclaredMethod(warmupT, "Warmup", Type.EmptyTypes);
                    if (mWarmup != null)
                    {
                        h.Patch(mWarmup, prefix: new HarmonyMethod(me, nameof(SkipInMp)));
                        patched++;
                    }
                }

                Log.Message($"{Tag}Patched {patched} Modern Empire Tab hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;

        private static bool PreNotifyOpen()
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            SyncRefreshModernHierarchy();
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncRefreshModernHierarchy()
        {
            mNotifyColonists?.Invoke(null, null);
            var inst = pHierarchyInst?.GetValue(null);
            if (inst != null) mRefreshPawns?.Invoke(inst, new object[] { false });
        }

        private static bool PreOpenInviteMenu(object __instance, Pawn noble, RoyalTitleDef title, Faction empire)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            if (noble == null || title == null || empire == null) return false;

            bool devMode = false;
            var parentObj = fTabParent?.GetValue(__instance);
            if (parentObj != null && fParentDevMode != null)
                devMode = (bool)fParentDevMode.GetValue(parentObj);

            var list = new List<FloatMenuOption>();
            if (mAllColonistsWithTitle.Invoke(null, null) is IEnumerable pawns)
            {
                int nobleId = noble.thingIDNumber;
                int targetIdx = (int)mTitleIndex.Invoke(null, new object[] { title });
                foreach (var obj in pawns)
                {
                    if (obj is not Pawn colonist || colonist.royalty == null) continue;
                    var curTitle = colonist.royalty.GetCurrentTitle(empire);
                    int diff = targetIdx - (int)mTitleIndex.Invoke(null, new object[] { curTitle });
                    int honorCost = diff <= 0 ? 1 : diff * 2;
                    var col = colonist;
                    list.Add(new FloatMenuOption("VFEE.InviteAs".Translate(col.Name.ToStringShort, honorCost),
                        () => SyncInviteModernNoble(nobleId, col, empire, honorCost, devMode)));
                }
            }
            if (list.Count == 0)
                list.Add(new FloatMenuOption("ModernEmpireTab.NoTitledColonists".Translate(), null));
            Find.WindowStack.Add(new FloatMenu(list));
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncInviteModernNoble(int nobleThingId, Pawn colonist, Faction empire, int honorCost, bool devMode)
        {
            if (colonist == null || colonist.Destroyed || colonist.royalty == null || empire == null) return;
            if (colonist.Faction != Faction.OfPlayer) return;
            if (devMode && !Prefs.DevMode) devMode = false;

            Pawn noble = null;
            var inst = pHierarchyInst?.GetValue(null);
            if (inst != null && pTitleHolders?.GetValue(inst) is IEnumerable holders)
            {
                foreach (var obj in holders)
                    if (obj is Pawn p && p.thingIDNumber == nobleThingId) { noble = p; break; }
            }
            if (noble == null) return;

            var questDef = fNobleVisitDef.GetValue(null) as QuestScriptDef;
            if (questDef == null) return;

            if (devMode || colonist.royalty.TryRemoveFavor(empire, honorCost))
            {
                var slate = new Slate();
                slate.Set("noble", noble);
                slate.Set("honorCost", honorCost);
                QuestUtility.SendLetterQuestAvailable(QuestUtility.GenerateQuestAndMakeAvailable(questDef, slate));
            }
            else if (MP.IsExecutingSyncCommandIssuedBySelf)
            {
                Messages.Message("CommandCallRoyalAidNotEnoughFavor".Translate(), MessageTypeDefOf.RejectInput, historical: false);
            }
        }

        private static void PreDoPotentialVassal(object vassal, out VassalSnap __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || vassal == null) return;
            __state = new VassalSnap
            {
                Active = true,
                Vassal = vassal,
                Settlement = fTitheSettlement.GetValue(vassal) as Settlement,
                Lord = fTitheLord.GetValue(vassal) as Pawn,
                Days = (int)fTitheDays.GetValue(vassal),
                Setting = Convert.ToInt32(fTitheSetting.GetValue(vassal))
            };
        }

        private static void FinDoPotentialVassal(VassalSnap __state)
        {
            if (!__state.Active || __state.Vassal == null || __state.Settlement == null) return;
            var newLord = fTitheLord.GetValue(__state.Vassal) as Pawn;
            int newDays = (int)fTitheDays.GetValue(__state.Vassal);
            int newSetting = Convert.ToInt32(fTitheSetting.GetValue(__state.Vassal));
            if (newLord == __state.Lord && newDays == __state.Days && newSetting == __state.Setting) return;
            fTitheLord.SetValue(__state.Vassal, __state.Lord);
            fTitheDays.SetValue(__state.Vassal, __state.Days);
            fTitheSetting.SetValue(__state.Vassal, Enum.ToObject(titheSettingEnumT, __state.Setting));
            SyncVassalState(__state.Settlement, newLord, newDays, newSetting);
        }

        private static void PreDoDeliverButton(out int __state) => __state = Find.WindowStack?.Windows?.Count ?? 0;

        private static void PostDoDeliverButton(object vassal, int __state)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || vassal == null) return;
            var wins = Find.WindowStack?.Windows;
            if (wins == null || wins.Count <= __state || wins[wins.Count - 1] is not FloatMenu fm || fm.options == null) return;
            var settlement = fTitheSettlement.GetValue(vassal) as Settlement;
            if (settlement == null) return;
            var v = vassal;
            for (int i = 0; i < fm.options.Count; i++)
            {
                var opt = fm.options[i];
                if (opt?.action == null) continue;
                var orig = opt.action;
                opt.action = () =>
                {
                    int prev = Convert.ToInt32(fTitheSetting.GetValue(v));
                    orig();
                    int next = Convert.ToInt32(fTitheSetting.GetValue(v));
                    if (next != prev)
                    {
                        fTitheSetting.SetValue(v, Enum.ToObject(titheSettingEnumT, prev));
                        SyncVassalState(settlement, fTitheLord.GetValue(v) as Pawn, (int)fTitheDays.GetValue(v), next);
                    }
                };
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncVassalState(Settlement settlement, Pawn lord, int days, int setting)
        {
            if (settlement == null || !settlement.Spawned) return;
            var comp = pVassalInst?.GetValue(null) ?? Find.World?.GetComponent(vassalCompT);
            if (comp == null || mGetTitheInfo == null) return;
            var v = mGetTitheInfo.Invoke(comp, new object[] { settlement });
            if (v == null) return;
            fTitheLord.SetValue(v, lord);
            fTitheDays.SetValue(v, days);
            fTitheSetting.SetValue(v, Enum.ToObject(titheSettingEnumT, setting));
        }
    }

    // =========================================================================
    // #5. Security Clearance (7f.SecurityClearance)
    // =========================================================================
    [MpCompatFor("7f.SecurityClearance")]
    internal class VladHq_SecurityClearance
    {
        private const string Tag = "[MPCompat - SecurityClearance] ";
        private static Type compT, levelEnumT;
        private static FieldInfo fLevel;

        public VladHq_SecurityClearance(ModContentPack mod)
        {
            try
            {
                compT = AccessTools.TypeByName("SecurityClearance.CompSecurityClearance");
                var cmdT = AccessTools.TypeByName("SecurityClearance.Command_SetSecurityClearanceLevel");
                if (compT == null || cmdT == null) return;
                fLevel = AccessTools.Field(compT, "clearanceLevel");
                levelEnumT = fLevel?.FieldType;
                var mProc = AccessTools.DeclaredMethod(cmdT, "ProcessInput", new[] { typeof(Event) });
                if (fLevel == null || levelEnumT == null || mProc == null) return;

                var me = typeof(VladHq_SecurityClearance);
                MP.RegisterSyncMethod(me, nameof(SyncSetClearance));
                MpCompat.harmony.Patch(mProc,
                    prefix: new HarmonyMethod(me, nameof(PreProcessInput)),
                    postfix: new HarmonyMethod(me, nameof(PostProcessInput)));
                Log.Message($"{Tag}Patched Command_SetSecurityClearanceLevel FloatMenu sync.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PreProcessInput(out int __state) => __state = Find.WindowStack?.Windows?.Count ?? 0;

        private static void PostProcessInput(int __state)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return;
            var wins = Find.WindowStack?.Windows;
            if (wins == null || wins.Count <= __state || wins[wins.Count - 1] is not FloatMenu fm || fm.options == null) return;
            for (int i = 0; i < fm.options.Count; i++)
            {
                var opt = fm.options[i];
                if (opt?.action == null) continue;
                var orig = opt.action;
                opt.action = () =>
                {
                    if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) { orig(); return; }
                    var sel = Find.Selector?.SelectedObjectsListForReading;
                    if (sel == null) { orig(); return; }
                    var snaps = new List<(ThingWithComps twc, ThingComp comp, int prev)>();
                    for (int k = 0; k < sel.Count; k++)
                    {
                        if (sel[k] is ThingWithComps twc)
                        {
                            var c = Track2UiLog.FindCompByType(twc, compT);
                            if (c != null) snaps.Add((twc, c, Convert.ToInt32(fLevel.GetValue(c))));
                        }
                    }
                    orig();
                    var changedThings = new List<Thing>();
                    int newLevel = 0;
                    for (int k = 0; k < snaps.Count; k++)
                    {
                        int cur = Convert.ToInt32(fLevel.GetValue(snaps[k].comp));
                        if (cur != snaps[k].prev)
                        {
                            newLevel = cur;
                            fLevel.SetValue(snaps[k].comp, Enum.ToObject(levelEnumT, snaps[k].prev));
                            changedThings.Add(snaps[k].twc);
                        }
                    }
                    if (changedThings.Count > 0)
                        SyncSetClearance(changedThings, newLevel);
                };
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetClearance(List<Thing> things, int level)
        {
            if (things == null || compT == null || fLevel == null) return;
            var val = Enum.ToObject(levelEnumT, level);
            for (int i = 0; i < things.Count; i++)
            {
                var c = Track2UiLog.FindCompByType(things[i], compT);
                if (c != null) fLevel.SetValue(c, val);
            }
        }
    }

    // =========================================================================
    // #6. Visit Settlements remaining dialogs & ally float menu
    //     - VS_Dialog_RentBeds (TryRentBeds, CancelRoomRent)
    //     - VS_Dialog_TradeSupplies (Complete Transaction button)
    //     - VS_PenalizeForOpening+VS_SettlementInteractionMenu ally float menu
    //     - VS_Dialog_SettlementInteraction open gated to owning faction
    // =========================================================================
    [MpCompatFor("NinaGoblin.VisitSettlements")]
    internal class VladHq_VisitSettlementsDialogs
    {
        private const string Tag = "[MPCompat - VisitSettlements Dialogs] ";
        private static Type rentDlgT, tradeDlgT, interDlgT;
        private static FieldInfo fRentInter, fRentTarget, fRentDays, fRentCost;
        private static FieldInfo fTradeInter, fTradeTarget, fTradeQty;
        private static FieldInfo fInterPawn;
        private static MethodInfo mTryRent, mCancelRent, mTradeTryDeduct, mTradeTransfer;

        public VladHq_VisitSettlementsDialogs(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladHq_VisitSettlementsDialogs);
                int patched = 0;

                rentDlgT = AccessTools.TypeByName("VS_Dialog_RentBeds");
                if (rentDlgT != null)
                {
                    fRentInter = AccessTools.Field(rentDlgT, "interactingPawn");
                    fRentTarget = AccessTools.Field(rentDlgT, "targetPawn");
                    fRentDays = AccessTools.Field(rentDlgT, "selectedDays");
                    fRentCost = AccessTools.Field(rentDlgT, "totalCost");
                    mTryRent = AccessTools.DeclaredMethod(rentDlgT, "TryRentBeds", Type.EmptyTypes);
                    mCancelRent = AccessTools.DeclaredMethod(rentDlgT, "CancelRoomRent", new[] { typeof(int) });
                    if (mTryRent != null && fRentInter != null && fRentTarget != null && fRentDays != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncRentBeds));
                        h.Patch(mTryRent, prefix: new HarmonyMethod(me, nameof(PreTryRentBeds)) { priority = Priority.First });
                        patched++;
                    }
                    if (mCancelRent != null && fRentInter != null && fRentTarget != null && fRentCost != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncCancelRoomRent));
                        h.Patch(mCancelRent, prefix: new HarmonyMethod(me, nameof(PreCancelRoomRent)) { priority = Priority.First });
                        patched++;
                    }
                }

                tradeDlgT = AccessTools.TypeByName("VS_Dialog_TradeSupplies");
                if (tradeDlgT != null)
                {
                    fTradeInter = AccessTools.Field(tradeDlgT, "interactingPawn");
                    fTradeTarget = AccessTools.Field(tradeDlgT, "targetPawn");
                    fTradeQty = AccessTools.Field(tradeDlgT, "selectedQuantities");
                    mTradeTryDeduct = AccessTools.DeclaredMethod(tradeDlgT, "TryDeductSilver", new[] { typeof(Pawn), typeof(int) });
                    mTradeTransfer = AccessTools.DeclaredMethod(tradeDlgT, "TransferSilver", new[] { typeof(Pawn), typeof(int) });
                    var mDoWin = AccessTools.DeclaredMethod(tradeDlgT, "DoWindowContents", new[] { typeof(Rect) });
                    if (mDoWin != null && fTradeInter != null && fTradeTarget != null && fTradeQty != null && mTradeTryDeduct != null && mTradeTransfer != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncTradeSupplies));
                        h.Patch(mDoWin, transpiler: new HarmonyMethod(me, nameof(TranspileTradeSupplies)));
                        patched++;
                    }
                }

                var interMenuT = AccessTools.TypeByName("VS_PenalizeForOpening+VS_SettlementInteractionMenu");
                var mMenuPost = interMenuT == null ? null : AccessTools.DeclaredMethod(interMenuT, "Postfix");
                if (mMenuPost != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncInteractWithAlly)).CancelIfAnyArgNull();
                    h.Patch(mMenuPost, postfix: new HarmonyMethod(me, nameof(PostAllyMenu)) { priority = Priority.Last });
                    patched++;
                }

                // Gate VS_Dialog_SettlementInteraction to the interacting pawn's owning PC so peer 2 isn't paused/popped
                interDlgT = AccessTools.TypeByName("VS_Dialog_SettlementInteraction");
                fInterPawn = interDlgT == null ? null : AccessTools.Field(interDlgT, "interactingPawn");
                var mWinAdd = AccessTools.DeclaredMethod(typeof(WindowStack), nameof(WindowStack.Add), new[] { typeof(Window) });
                if (interDlgT != null && fInterPawn != null && mWinAdd != null)
                {
                    h.Patch(mWinAdd, prefix: new HarmonyMethod(me, nameof(PreWindowStackAdd)));
                    patched++;
                }

                Log.Message($"{Tag}Patched {patched} Visit Settlements dialog/ally hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreWindowStackAdd(Window window)
        {
            if (!MP.IsInMultiplayer || window == null || !interDlgT.IsInstanceOfType(window)) return true;
            var pawn = fInterPawn.GetValue(window) as Pawn;
            if (pawn != null && pawn.Faction != MP.RealPlayerFaction) return false;
            return true;
        }

        private static bool PreTryRentBeds(Window __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            var inter = fRentInter.GetValue(__instance) as Pawn;
            var target = fRentTarget.GetValue(__instance) as Pawn;
            int days = (int)fRentDays.GetValue(__instance);
            int cost = fRentCost != null ? (int)fRentCost.GetValue(__instance) : 0;
            if (inter != null && target != null)
            {
                SyncRentBeds(inter, target, days, cost);
                __instance.Close();
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncRentBeds(Pawn inter, Pawn target, int days, int totalCost)
        {
            if (inter == null || target == null || inter.Destroyed || target.Destroyed || inter.Faction != Faction.OfPlayer) return;
            var ctor = rentDlgT.GetConstructor(new[] { typeof(Pawn), typeof(Pawn) });
            if (ctor == null) return;
            var dlg = ctor.Invoke(new object[] { inter, target });
            fRentDays.SetValue(dlg, days);
            fRentCost?.SetValue(dlg, totalCost);
            bool pushed = SpiderWorldUtil.TryPush(inter.Map, inter.Faction);
            try { mTryRent.Invoke(dlg, null); }
            finally { SpiderWorldUtil.PopIf(inter.Map, pushed); }
        }

        private static bool PreCancelRoomRent(Window __instance, int roomId)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            var inter = fRentInter.GetValue(__instance) as Pawn;
            var target = fRentTarget.GetValue(__instance) as Pawn;
            int cost = (int)fRentCost.GetValue(__instance);
            if (inter != null && target != null)
            {
                SyncCancelRoomRent(inter, target, roomId, cost);
                __instance.Close();
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncCancelRoomRent(Pawn inter, Pawn target, int roomId, int totalCost)
        {
            if (inter == null || target == null || inter.Destroyed || inter.Faction != Faction.OfPlayer) return;
            var ctor = rentDlgT.GetConstructor(new[] { typeof(Pawn), typeof(Pawn) });
            if (ctor == null) return;
            var dlg = ctor.Invoke(new object[] { inter, target });
            fRentCost.SetValue(dlg, totalCost);
            bool pushed = SpiderWorldUtil.TryPush(inter.Map, inter.Faction);
            try { mCancelRent.Invoke(dlg, new object[] { roomId }); }
            finally { SpiderWorldUtil.PopIf(inter.Map, pushed); }
        }

        private static IEnumerable<CodeInstruction> TranspileTradeSupplies(IEnumerable<CodeInstruction> instructions)
        {
            var helper = AccessTools.Method(typeof(VladHq_VisitSettlementsDialogs), nameof(InterceptTradeButton));
            foreach (var ci in instructions)
            {
                yield return ci;
                if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) &&
                    ci.operand is MethodInfo mi && mi.DeclaringType == typeof(Widgets) && mi.Name == nameof(Widgets.ButtonText))
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(OpCodes.Call, helper);
                }
            }
        }

        private static bool InterceptTradeButton(bool clicked, Window dlg)
        {
            if (!clicked || !MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return clicked;
            var inter = fTradeInter.GetValue(dlg) as Pawn;
            var target = fTradeTarget.GetValue(dlg) as Pawn;
            var dict = fTradeQty.GetValue(dlg) as Dictionary<ThingDef, int>;
            if (inter == null || target == null || dict == null) return false;
            var defs = new List<ThingDef>();
            var counts = new List<int>();
            foreach (var kv in dict)
            {
                if (kv.Key != null && kv.Value > 0)
                {
                    defs.Add(kv.Key);
                    counts.Add(kv.Value);
                }
            }
            if (defs.Count == 0)
            {
                Messages.Message("VS_NoItemsSelected".Translate(), MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }
            SyncTradeSupplies(inter, target, defs, counts);
            dlg.Close();
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncTradeSupplies(Pawn inter, Pawn target, List<ThingDef> defs, List<int> counts)
        {
            if (inter == null || target == null || inter.Destroyed || target.Destroyed || inter.Faction != Faction.OfPlayer) return;
            if (defs == null || counts == null) return;
            int n = Math.Min(defs.Count, counts.Count);
            int totalCost = 0;
            for (int i = 0; i < n; i++)
                if (defs[i] != null && counts[i] > 0)
                    totalCost += counts[i] * Mathf.CeilToInt(defs[i].BaseMarketValue);
            if (totalCost <= 0) return;

            var ctor = tradeDlgT.GetConstructor(new[] { typeof(Pawn), typeof(Pawn) });
            if (ctor == null) return;
            var dlg = ctor.Invoke(new object[] { inter, target });
            if (!(bool)mTradeTryDeduct.Invoke(dlg, new object[] { inter, totalCost }))
            {
                if (MP.IsExecutingSyncCommandIssuedBySelf)
                    Messages.Message("VS_NotEnoughSilverReq".Translate(totalCost), MessageTypeDefOf.RejectInput, historical: false);
                return;
            }
            mTradeTransfer.Invoke(dlg, new object[] { target, totalCost });
            for (int i = 0; i < n; i++)
            {
                if (defs[i] != null && counts[i] > 0)
                {
                    Thing t = ThingMaker.MakeThing(defs[i]);
                    t.stackCount = counts[i];
                    inter.inventory.innerContainer.TryAdd(t);
                }
            }
            if (MP.IsExecutingSyncCommandIssuedBySelf)
                Messages.Message("VS_TransactionCompleted".Translate(totalCost), MessageTypeDefOf.PositiveEvent, historical: false);
        }

        // Positional binding on static Harmony Postfix(List<Pawn> selectedPawns, Vector3 clickPos, ref FloatMenuContext context, ref List<FloatMenuOption> __result)
        private static void PostAllyMenu(List<Pawn> __0, Vector3 __1, ref List<FloatMenuOption> __3)
        {
            if (!MP.IsInMultiplayer || __0 == null || __0.Count != 1 || __3 == null) return;
            var pawn = __0[0];
            if (pawn == null || pawn.Map == null) return;
            var cell = IntVec3.FromVector3(__1);
            if (!cell.InBounds(pawn.Map)) return;
            var labelPrefix = "VS_InteractWith".Translate("").ToString();
            for (int i = 0; i < __3.Count; i++)
            {
                var opt = __3[i];
                if (opt?.action == null || opt.action.Target == null) continue;
                if (!string.IsNullOrEmpty(labelPrefix) && (opt.Label == null || !opt.Label.StartsWith(labelPrefix))) continue;
                var tt = opt.action.Target.GetType();
                if (tt.DeclaringType == null || tt.DeclaringType.Name != "VS_SettlementInteractionMenu") continue;
                // Extract target pawn from closure or cell
                Pawn target = null;
                foreach (var fi in tt.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (fi.FieldType == typeof(Pawn))
                    {
                        var cand = fi.GetValue(opt.action.Target) as Pawn;
                        if (cand != null && cand != pawn) { target = cand; break; }
                    }
                }
                if (target != null)
                {
                    var p = pawn;
                    var t = target;
                    opt.action = () => SyncInteractWithAlly(p, t);
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncInteractWithAlly(Pawn pawn, Pawn target)
        {
            if (pawn == null || target == null || pawn.Destroyed || target.Destroyed || pawn.Faction != Faction.OfPlayer) return;
            var jobDef = DefDatabase<JobDef>.GetNamedSilentFail("InteractWithAlly");
            if (jobDef == null) return;
            var job = JobMaker.MakeJob(jobDef, target);
            pawn.jobs?.StartJob(job, JobCondition.InterruptForced);
        }
    }

    // =========================================================================
    // #7. Ancot Library (Ancot.AncotLibrary)
    //     - Gizmo_TurretGun & Gizmo_TurretGunBuilding (fireAtWill, forcedTarget)
    //     - CompPhysicalShield.GetGizmos (0)
    //     - ThingCarrierGizmo.GizmoOnGUI (CompThingCarrier_Custom.maxToFill watch)
    //     - CompIntegrationWeaponSystem.CompGetWornGizmosExtra (1)
    //     - Bonus: CompPointDefense switchOn toggle gizmo
    // =========================================================================
    [MpCompatFor("Ancot.AncotLibrary")]
    internal class VladHq_AncotLibrary
    {
        private const string Tag = "[MPCompat - AncotLibrary HQ] ";
        private static ISyncField fMaxToFill;
        private static FieldInfo fCarrier;
        private static Type turretCustomT, turretBuildT, pointDefT;
        private static FieldInfo fGizCompsCustom, fGizCompsBuild, fPointSwitchOn;
        private static FieldInfo fCustomFire, fCustomForced, fCustomCur, fCustomDowned;
        private static FieldInfo fBuildFire, fBuildForced, fBuildCur, fBuildDowned;
        private static MethodInfo mCustomReset, mBuildReset;

        private struct TurretSnap
        {
            public ThingComp Comp;
            public bool FireAtWill;
            public LocalTargetInfo Forced;
            public LocalTargetInfo Current;
            public bool Downed;
        }

        public VladHq_AncotLibrary(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladHq_AncotLibrary);
                int patched = 0;

                if (AccessTools.TypeByName("AncotLibrary.CompPhysicalShield") != null)
                {
                    MpCompat.RegisterLambdaMethod("AncotLibrary.CompPhysicalShield", "GetGizmos", 0);
                    patched++;
                }

                if (AccessTools.TypeByName("AncotLibrary.CompIntegrationWeaponSystem") != null)
                {
                    MpCompat.RegisterLambdaMethod("AncotLibrary.CompIntegrationWeaponSystem", "CompGetWornGizmosExtra", 1);
                    patched++;
                }

                var carrierCompT = AccessTools.TypeByName("AncotLibrary.CompThingCarrier_Custom");
                var carrierGizT = AccessTools.TypeByName("AncotLibrary.ThingCarrierGizmo");
                if (carrierCompT != null && carrierGizT != null)
                {
                    var fiMax = AccessTools.Field(carrierCompT, "maxToFill");
                    fCarrier = AccessTools.Field(carrierGizT, "carrier");
                    var mGui = AccessTools.DeclaredMethod(carrierGizT, "GizmoOnGUI");
                    if (fiMax != null && fCarrier != null && mGui != null)
                    {
                        fMaxToFill = SharedSyncFields.Get(carrierCompT, "maxToFill").SetBufferChanges();
                        h.Patch(mGui,
                            prefix: new HarmonyMethod(me, nameof(PreCarrierGui)),
                            finalizer: new HarmonyMethod(me, nameof(FinCarrierGui)));
                        patched++;
                    }
                }

                // Turret gun gizmos (Custom & Building)
                turretCustomT = AccessTools.TypeByName("AncotLibrary.CompTurretGun_Custom");
                var gizCustomT = AccessTools.TypeByName("AncotLibrary.Gizmo_TurretGun");
                turretBuildT = AccessTools.TypeByName("AncotLibrary.CompTurretGun_Building");
                var gizBuildT = AccessTools.TypeByName("AncotLibrary.Gizmo_TurretGunBuilding");
                MP.RegisterSyncMethod(me, nameof(SyncTurretState));

                if (turretCustomT != null && gizCustomT != null)
                {
                    fGizCompsCustom = AccessTools.Field(gizCustomT, "comps");
                    fCustomFire = AccessTools.Field(turretCustomT, "fireAtWill");
                    fCustomForced = AccessTools.Field(turretCustomT, "forcedTarget");
                    fCustomCur = AccessTools.Field(turretCustomT, "currentTarget");
                    fCustomDowned = AccessTools.Field(turretCustomT, "isForcetargetDowned");
                    mCustomReset = AccessTools.DeclaredMethod(turretCustomT, "ResetCurrentTarget", Type.EmptyTypes);
                    var mGui = AccessTools.DeclaredMethod(gizCustomT, "GizmoOnGUI");
                    if (fGizCompsCustom != null && fCustomFire != null && fCustomForced != null && mGui != null)
                    {
                        h.Patch(mGui,
                            prefix: new HarmonyMethod(me, nameof(PreCustomTurretGui)),
                            finalizer: new HarmonyMethod(me, nameof(FinCustomTurretGui)));
                        patched++;
                    }
                    var mProc = AccessTools.DeclaredMethod(gizCustomT, "ProcessTargetingInput", Type.EmptyTypes);
                    if (mProc != null && fGizCompsCustom != null)
                    {
                        h.Patch(mProc, prefix: new HarmonyMethod(me, nameof(PreCustomTargeting)) { priority = Priority.First });
                        patched++;
                    }
                }

                if (turretBuildT != null && gizBuildT != null)
                {
                    fGizCompsBuild = AccessTools.Field(gizBuildT, "comps");
                    fBuildFire = AccessTools.Field(turretBuildT, "fireAtWill");
                    fBuildForced = AccessTools.Field(turretBuildT, "forcedTarget");
                    fBuildCur = AccessTools.Field(turretBuildT, "currentTarget");
                    fBuildDowned = AccessTools.Field(turretBuildT, "isForcetargetDowned");
                    mBuildReset = AccessTools.DeclaredMethod(turretBuildT, "ResetCurrentTarget", Type.EmptyTypes);
                    var mGui = AccessTools.DeclaredMethod(gizBuildT, "GizmoOnGUI");
                    if (fGizCompsBuild != null && fBuildFire != null && fBuildForced != null && mGui != null)
                    {
                        h.Patch(mGui,
                            prefix: new HarmonyMethod(me, nameof(PreBuildTurretGui)),
                            finalizer: new HarmonyMethod(me, nameof(FinBuildTurretGui)));
                        patched++;
                    }
                    var mProc = AccessTools.DeclaredMethod(gizBuildT, "ProcessTargetingInput", Type.EmptyTypes);
                    if (mProc != null && fGizCompsBuild != null)
                    {
                        h.Patch(mProc, prefix: new HarmonyMethod(me, nameof(PreBuildTargeting)) { priority = Priority.First });
                        patched++;
                    }
                }

                // Bonus: CompPointDefense switchOn toggle gizmo
                pointDefT = AccessTools.TypeByName("AncotLibrary.CompPointDefense");
                if (pointDefT != null)
                {
                    fPointSwitchOn = AccessTools.Field(pointDefT, "switchOn");
                    var mGiz = AccessTools.DeclaredMethod(pointDefT, "CompGetGizmosExtra") ?? AccessTools.DeclaredMethod(pointDefT, "CompGetWornGizmosExtra");
                    if (fPointSwitchOn != null && mGiz != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncPointDefenseSwitch)).CancelIfAnyArgNull();
                        h.Patch(mGiz, postfix: new HarmonyMethod(me, nameof(PostPointDefenseGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                Log.Message($"{Tag}Patched {patched} AncotLibrary gizmo hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PreCarrierGui(object __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || __instance == null) return;
            var c = fCarrier.GetValue(__instance);
            if (c == null) return;
            MP.WatchBegin();
            fMaxToFill.Watch(c);
            __state = true;
        }

        private static void FinCarrierGui(bool __state)
        {
            if (__state) MP.WatchEnd();
        }

        private static List<TurretSnap> SnapshotTurrets(IList comps, FieldInfo fFire, FieldInfo fForced, FieldInfo fCur, FieldInfo fDown)
        {
            if (comps == null || comps.Count == 0) return null;
            var list = new List<TurretSnap>(comps.Count);
            for (int i = 0; i < comps.Count; i++)
            {
                if (comps[i] is not ThingComp tc) continue;
                list.Add(new TurretSnap
                {
                    Comp = tc,
                    FireAtWill = (bool)fFire.GetValue(tc),
                    Forced = (LocalTargetInfo)fForced.GetValue(tc),
                    Current = fCur != null ? (LocalTargetInfo)fCur.GetValue(tc) : LocalTargetInfo.Invalid,
                    Downed = fDown != null && (bool)fDown.GetValue(tc)
                });
            }
            return list;
        }

        private static void FinishTurretGui(List<TurretSnap> snaps, FieldInfo fFire, FieldInfo fForced, FieldInfo fCur, FieldInfo fDown, bool isBuilding)
        {
            if (snaps == null) return;
            for (int i = 0; i < snaps.Count; i++)
            {
                var s = snaps[i];
                bool curFire = (bool)fFire.GetValue(s.Comp);
                var curForced = (LocalTargetInfo)fForced.GetValue(s.Comp);
                bool curDown = fDown != null && (bool)fDown.GetValue(s.Comp);
                if (curFire != s.FireAtWill || curForced != s.Forced || curDown != s.Downed)
                {
                    fFire.SetValue(s.Comp, s.FireAtWill);
                    fForced.SetValue(s.Comp, s.Forced);
                    fCur?.SetValue(s.Comp, s.Current);
                    fDown?.SetValue(s.Comp, s.Downed);
                    SyncTurretState(s.Comp, curFire, curForced, curDown, isBuilding);
                }
            }
        }

        private static void PreCustomTurretGui(object __instance, out List<TurretSnap> __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return;
            __state = SnapshotTurrets(fGizCompsCustom.GetValue(__instance) as IList, fCustomFire, fCustomForced, fCustomCur, fCustomDowned);
        }

        private static void FinCustomTurretGui(List<TurretSnap> __state) =>
            FinishTurretGui(__state, fCustomFire, fCustomForced, fCustomCur, fCustomDowned, false);

        private static void PreBuildTurretGui(object __instance, out List<TurretSnap> __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return;
            __state = SnapshotTurrets(fGizCompsBuild.GetValue(__instance) as IList, fBuildFire, fBuildForced, fBuildCur, fBuildDowned);
        }

        private static void FinBuildTurretGui(List<TurretSnap> __state) =>
            FinishTurretGui(__state, fBuildFire, fBuildForced, fBuildCur, fBuildDowned, true);

        private static bool PreCustomTargeting(object __instance) => HandleTargeting(__instance, fGizCompsCustom, false);
        private static bool PreBuildTargeting(object __instance) => HandleTargeting(__instance, fGizCompsBuild, true);

        private static bool HandleTargeting(object gizmo, FieldInfo fComps, bool isBuilding)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            var comps = fComps.GetValue(gizmo) as IList;
            if (comps == null || comps.Count == 0) return false;
            var targets = new List<ThingComp>(comps.Count);
            for (int i = 0; i < comps.Count; i++)
                if (comps[i] is ThingComp tc) targets.Add(tc);
            if (targets.Count == 0) return false;

            var tp = TargetingParameters.ForAttackAny();
            Find.Targeter.BeginTargeting(tp, target =>
            {
                bool downed = target.Pawn != null && target.Pawn.Downed;
                for (int i = 0; i < targets.Count; i++)
                {
                    var fFire = isBuilding ? fBuildFire : fCustomFire;
                    bool fire = (bool)fFire.GetValue(targets[i]);
                    SyncTurretState(targets[i], fire, target, downed, isBuilding);
                }
            });
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncTurretState(ThingComp comp, bool fireAtWill, LocalTargetInfo forcedTarget, bool isDowned, bool isBuilding)
        {
            if (comp == null || comp.parent == null || comp.parent.Destroyed) return;
            var fFire = isBuilding ? fBuildFire : fCustomFire;
            var fForced = isBuilding ? fBuildForced : fCustomForced;
            var fCur = isBuilding ? fBuildCur : fCustomCur;
            var fDown = isBuilding ? fBuildDowned : fCustomDowned;
            var mReset = isBuilding ? mBuildReset : mCustomReset;
            var expectedT = isBuilding ? turretBuildT : turretCustomT;
            if (expectedT == null || !expectedT.IsInstanceOfType(comp)) return;

            fFire?.SetValue(comp, fireAtWill);
            fForced?.SetValue(comp, forcedTarget);
            fDown?.SetValue(comp, isDowned);
            if (!forcedTarget.IsValid)
                mReset?.Invoke(comp, null);
            else
                fCur?.SetValue(comp, forcedTarget);
        }

        private static IEnumerable<Gizmo> PostPointDefenseGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || __result == null) return __result;
            var list = __result.ToList();
            var comp = __instance;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is Command_Toggle tog && tog.toggleAction != null)
                {
                    var orig = tog.toggleAction;
                    tog.toggleAction = () =>
                    {
                        if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) { orig(); return; }
                        bool prev = (bool)fPointSwitchOn.GetValue(comp);
                        orig();
                        bool cur = (bool)fPointSwitchOn.GetValue(comp);
                        if (cur != prev)
                        {
                            fPointSwitchOn.SetValue(comp, prev);
                            SyncPointDefenseSwitch(comp, cur);
                        }
                    };
                }
            }
            return list;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncPointDefenseSwitch(ThingComp comp, bool switchOn)
        {
            if (comp == null || comp.parent == null || comp.parent.Destroyed || !pointDefT.IsInstanceOfType(comp)) return;
            fPointSwitchOn.SetValue(comp, switchOn);
        }
    }

    // =========================================================================
    // #8. Milira (Ancot.MiliraRace) — CompFlightControl flight mode FloatMenu
    // =========================================================================
    [MpCompatFor("Ancot.MiliraRace")]
    internal class VladHq_MiliraFlight
    {
        private const string Tag = "[MPCompat - MiliraFlight] ";
        private static Type compT;
        private static FieldInfo fSwitchOn, fOnlyForMove;

        public VladHq_MiliraFlight(ModContentPack mod)
        {
            try
            {
                compT = AccessTools.TypeByName("Milira.CompFlightControl");
                if (compT == null) return;
                fSwitchOn = AccessTools.Field(compT, "switchOn");
                fOnlyForMove = AccessTools.Field(compT, "onlyForMove");
                var mGiz = AccessTools.DeclaredMethod(compT, "CompGetGizmosExtra", Type.EmptyTypes);
                if (fSwitchOn == null || fOnlyForMove == null || mGiz == null) return;

                var me = typeof(VladHq_MiliraFlight);
                MP.RegisterSyncMethod(me, nameof(SyncSetFlightMode));
                MpCompat.harmony.Patch(mGiz, postfix: new HarmonyMethod(me, nameof(PostFlightGizmos)) { priority = Priority.Last });
                Log.Message($"{Tag}Patched CompFlightControl gizmo FloatMenu sync.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static IEnumerable<Gizmo> PostFlightGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || __result == null) return __result;
            var list = __result.ToList();
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is Command_Action cmd && cmd.action != null)
                {
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) { orig(); return; }
                        int winBefore = Find.WindowStack?.Windows?.Count ?? 0;
                        orig();
                        var wins = Find.WindowStack?.Windows;
                        if (wins == null || wins.Count <= winBefore || wins[wins.Count - 1] is not FloatMenu fm || fm.options == null) return;
                        for (int k = 0; k < fm.options.Count; k++)
                        {
                            var opt = fm.options[k];
                            if (opt?.action == null) continue;
                            var origOpt = opt.action;
                            int optIdx = k;
                            opt.action = () =>
                            {
                                var sel = Find.Selector?.SelectedObjectsListForReading;
                                var pawns = new List<Pawn>();
                                if (sel != null)
                                {
                                    for (int j = 0; j < sel.Count; j++)
                                        if (sel[j] is Pawn p && Track2UiLog.FindCompByType(p, compT) != null)
                                            pawns.Add(p);
                                }
                                if (pawns.Count == 0 && __instance.parent is Pawn selfP)
                                    pawns.Add(selfP);
                                // Mode order in CompGetGizmosExtra: 0=Never (false,false), 1=OnlyForMove (true,true), 2=Always (true,false)
                                bool sw = optIdx != 0;
                                bool moveOnly = optIdx == 1;
                                if (pawns.Count > 0)
                                    SyncSetFlightMode(pawns, sw, moveOnly);
                            };
                        }
                    };
                }
            }
            return list;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetFlightMode(List<Pawn> pawns, bool switchOn, bool onlyForMove)
        {
            if (pawns == null || compT == null) return;
            for (int i = 0; i < pawns.Count; i++)
            {
                var p = pawns[i];
                if (p == null || p.Destroyed || p.Faction != Faction.OfPlayer) continue;
                var c = Track2UiLog.FindCompByType(p, compT);
                if (c == null) continue;
                fSwitchOn.SetValue(c, switchOn);
                fOnlyForMove.SetValue(c, onlyForMove);
                if (!switchOn)
                    p.flight?.ForceLand();
                else if (!onlyForMove && p.CurJob != null)
                    p.flight?.Notify_JobStarted(p.CurJob);
            }
        }
    }

    // =========================================================================
    // #9. Mechanoid Upgrades (GoGaTio.MechanoidUpgrades)
    //     - UpgradeComp_MechCarrier.TrySpawnPawns
    //     - Building_MechUpgrader.GetGizmos (cancel = 3, DEV complete = 5)
    // =========================================================================
    [MpCompatFor("GoGaTio.MechanoidUpgrades")]
    internal class VladHq_MechanoidUpgrades
    {
        private const string Tag = "[MPCompat - MechUpgrades HQ] ";
        private static Type compUpgradableT, upgradeWithCompsT, carrierT;
        private static FieldInfo fUpgrades, fComps, fCompParent, fUpgradeHolder;
        private static MethodInfo mTrySpawnPawns;

        public VladHq_MechanoidUpgrades(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladHq_MechanoidUpgrades);
                int patched = 0;

                compUpgradableT = AccessTools.TypeByName("MU.CompUpgradableMechanoid");
                upgradeWithCompsT = AccessTools.TypeByName("MU.MechUpgradeWithComps");
                carrierT = AccessTools.TypeByName("MU.UpgradeComp_MechCarrier");
                if (compUpgradableT != null && upgradeWithCompsT != null && carrierT != null)
                {
                    fUpgrades = AccessTools.Field(compUpgradableT, "upgrades");
                    fComps = AccessTools.Field(upgradeWithCompsT, "comps");
                    fCompParent = AccessTools.Field(carrierT, "parent");
                    fUpgradeHolder = AccessTools.Field(upgradeWithCompsT, "holder");
                    mTrySpawnPawns = AccessTools.DeclaredMethod(carrierT, "TrySpawnPawns", Type.EmptyTypes);
                    if (fUpgrades != null && fComps != null && fCompParent != null && fUpgradeHolder != null && mTrySpawnPawns != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncMechCarrierSpawn)).CancelIfAnyArgNull();
                        h.Patch(mTrySpawnPawns, prefix: new HarmonyMethod(me, nameof(PreTrySpawnPawns)) { priority = Priority.First });
                        patched++;
                    }
                }

                if (AccessTools.TypeByName("MU.Building_MechUpgrader") != null)
                {
                    MpCompat.RegisterLambdaMethod("MU.Building_MechUpgrader", "GetGizmos", 3);
                    MpCompat.RegisterLambdaMethod("MU.Building_MechUpgrader", "GetGizmos", 5).SetDebugOnly();
                    patched++;
                }

                Log.Message($"{Tag}Patched {patched} Mechanoid Upgrades hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreTrySpawnPawns(object __instance)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            var upg = fCompParent?.GetValue(__instance);
            var mech = upg != null ? fUpgradeHolder?.GetValue(upg) as Pawn : null;
            if (mech == null) return true;
            var compUpg = Track2UiLog.FindCompByType(mech, compUpgradableT);
            var upgList = compUpg != null ? fUpgrades.GetValue(compUpg) as IList : null;
            if (upgList == null) return true;
            for (int u = 0; u < upgList.Count; u++)
            {
                if (!ReferenceEquals(upgList[u], upg)) continue;
                var comps = fComps.GetValue(upg) as IList;
                if (comps == null) break;
                for (int c = 0; c < comps.Count; c++)
                {
                    if (ReferenceEquals(comps[c], __instance))
                    {
                        SyncMechCarrierSpawn(mech, u, c);
                        return false;
                    }
                }
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncMechCarrierSpawn(Pawn mech, int uIdx, int cIdx)
        {
            if (mech == null || mech.Destroyed || mech.Faction != Faction.OfPlayer) return;
            var compUpg = Track2UiLog.FindCompByType(mech, compUpgradableT);
            var upgList = compUpg != null ? fUpgrades.GetValue(compUpg) as IList : null;
            if (upgList == null || uIdx < 0 || uIdx >= upgList.Count) return;
            var upg = upgList[uIdx];
            if (upg == null || !upgradeWithCompsT.IsInstanceOfType(upg)) return;
            var comps = fComps.GetValue(upg) as IList;
            if (comps == null || cIdx < 0 || cIdx >= comps.Count) return;
            if (carrierT.IsInstanceOfType(comps[cIdx]))
                mTrySpawnPawns.Invoke(comps[cIdx], null);
        }
    }

    // =========================================================================
    // #10. Hospitality (Orion.Hospitality) — ITab_Pawn_Guest group areas
    // =========================================================================
    [MpCompatFor("Orion.Hospitality")]
    internal class VladHq_HospitalityGroupAreas
    {
        private const string Tag = "[MPCompat - Hospitality GroupAreas] ";
        private static Type compGuestT;
        private static PropertyInfo pSelPawn, pGuestArea, pShoppingArea;

        public VladHq_HospitalityGroupAreas(ModContentPack mod)
        {
            try
            {
                var tabT = AccessTools.TypeByName("Hospitality.ITab_Pawn_Guest");
                compGuestT = AccessTools.TypeByName("Hospitality.CompGuest");
                if (tabT == null || compGuestT == null) return;

                pSelPawn = AccessTools.Property(tabT, "SelPawn");
                pGuestArea = AccessTools.Property(compGuestT, "GuestArea");
                pShoppingArea = AccessTools.Property(compGuestT, "ShoppingArea");
                var mRest = AccessTools.DeclaredMethod(tabT, "SetAreaRestriction", new[] { typeof(Area) });
                var mShop = AccessTools.DeclaredMethod(tabT, "SetAreaShopping", new[] { typeof(Area) });
                if (pSelPawn == null || pGuestArea == null || pShoppingArea == null) return;

                var me = typeof(VladHq_HospitalityGroupAreas);
                int patched = 0;
                if (mRest != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncSetGroupGuestArea));
                    MpCompat.harmony.Patch(mRest, prefix: new HarmonyMethod(me, nameof(PreSetAreaRestriction)) { priority = Priority.First });
                    patched++;
                }
                if (mShop != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncSetGroupShoppingArea));
                    MpCompat.harmony.Patch(mShop, prefix: new HarmonyMethod(me, nameof(PreSetAreaShopping)) { priority = Priority.First });
                    patched++;
                }
                Log.Message($"{Tag}Patched {patched} ITab_Pawn_Guest group-area sync hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreSetAreaRestriction(object __instance, Area area)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            var p = pSelPawn.GetValue(__instance) as Pawn;
            if (p == null) return false;
            SyncSetGroupGuestArea(p, area);
            return false;
        }

        private static bool PreSetAreaShopping(object __instance, Area area)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            var p = pSelPawn.GetValue(__instance) as Pawn;
            if (p == null) return false;
            SyncSetGroupShoppingArea(p, area);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetGroupGuestArea(Pawn selPawn, Area area) => ApplyToLord(selPawn, area, pGuestArea);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetGroupShoppingArea(Pawn selPawn, Area area) => ApplyToLord(selPawn, area, pShoppingArea);

        private static void ApplyToLord(Pawn selPawn, Area area, PropertyInfo prop)
        {
            if (selPawn == null || selPawn.Destroyed) return;
            var lord = Verse.AI.Group.LordUtility.GetLord(selPawn);
            var pawns = lord?.ownedPawns;
            if (pawns != null && pawns.Count > 0)
            {
                for (int i = 0; i < pawns.Count; i++)
                {
                    var c = Track2UiLog.FindCompByType(pawns[i], compGuestT);
                    if (c != null) prop.SetValue(c, area);
                }
            }
            else
            {
                var c = Track2UiLog.FindCompByType(selPawn, compGuestT);
                if (c != null) prop.SetValue(c, area);
            }
        }
    }

    // =========================================================================
    // #11. More Birds - Birds Beyond (11Bullets.BirdsBeyond)
    // =========================================================================
    [MpCompatFor("11Bullets.BirdsBeyond")]
    internal class VladHq_BirdsBeyond
    {
        public VladHq_BirdsBeyond(ModContentPack mod)
        {
            try
            {
                if (AccessTools.TypeByName("_11BulletsBirdAttack.HediffComp_ShoulderBird") != null)
                {
                    MpCompat.RegisterLambdaMethod("_11BulletsBirdAttack.HediffComp_ShoulderBird", "CompGetGizmos", 1, 5);
                    Log.Message("[MPCompat - BirdsBeyond] Synced HediffComp_ShoulderBird.CompGetGizmos (1, 5).");
                }
            }
            catch (Exception ex) { Log.Error("[MPCompat - BirdsBeyond] Init failed: " + ex); }
        }
    }

    // =========================================================================
    // #12. VPE - Deadlife (VPE.Deadlife.Sentinel)
    // =========================================================================
    [MpCompatFor("VPE.Deadlife.Sentinel")]
    internal class VladHq_VpeDeadlife
    {
        public VladHq_VpeDeadlife(ModContentPack mod)
        {
            try
            {
                if (AccessTools.TypeByName("VPE_Deadlife.Hediff_DeadlifeServant") != null)
                {
                    MpCompat.RegisterLambdaMethod("VPE_Deadlife.Hediff_DeadlifeServant", "GetGizmos", 0);
                    Log.Message("[MPCompat - VPEDeadlife] Synced Hediff_DeadlifeServant.GetGizmos (0).");
                }
            }
            catch (Exception ex) { Log.Error("[MPCompat - VPEDeadlife] Init failed: " + ex); }
        }
    }

    // =========================================================================
    // #13 & Rarer #10. MIM - WH40k Core (emitbreaker.MIM.WH40k.Core)
    //     - CompGeneSeedVat.Eject, CompGetGizmosExtra (0 debug, 1), LoadOptions FloatMenu
    //     - FeatureSettings.AfterLoad skip interactive cleanup dialog/save in MP
    // =========================================================================
    [MpCompatFor("emitbreaker.MIM.WH40k.Core")]
    internal class VladHq_MimGeneSeedVat
    {
        private const string Tag = "[MPCompat - MIM40k HQ] ";
        private static Type vatT;
        private static FieldInfo fRequestedDef;

        public VladHq_MimGeneSeedVat(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladHq_MimGeneSeedVat);
                int patched = 0;

                vatT = AccessTools.TypeByName("MIM40kFactions.Geneseed.CompGeneSeedVat");
                if (vatT != null)
                {
                    fRequestedDef = AccessTools.Field(vatT, "requestedGeneSeedDef");
                    var mEject = AccessTools.DeclaredMethod(vatT, "Eject", Type.EmptyTypes);
                    if (mEject != null) { MP.RegisterSyncMethod(mEject); patched++; }

                    MpCompat.RegisterLambdaMethod(vatT, "CompGetGizmosExtra", 1);
                    MpCompat.RegisterLambdaMethod(vatT, "CompGetGizmosExtra", 0).SetDebugOnly();
                    patched++;

                    var mLoadOpts = AccessTools.DeclaredMethod(vatT, "LoadOptions", Type.EmptyTypes);
                    if (mLoadOpts != null && fRequestedDef != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncSetRequestedGeneSeed)).CancelIfAnyArgNull();
                        h.Patch(mLoadOpts, postfix: new HarmonyMethod(me, nameof(PostLoadOptions)));
                        patched++;
                    }
                }

                // Rarer #10: FeatureSettings.AfterLoad interactive cleanup dialog/save
                var featT = AccessTools.TypeByName("MIM40kFactions.FeatureSettings");
                var mAfterLoad = featT == null ? null : AccessTools.DeclaredMethod(featT, "AfterLoad");
                if (mAfterLoad != null)
                {
                    h.Patch(mAfterLoad, prefix: new HarmonyMethod(me, nameof(PreFeatureSettingsAfterLoad)));
                    patched++;
                }

                Log.Message($"{Tag}Patched {patched} MIM GeneSeedVat & FeatureSettings hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PostLoadOptions(ThingComp __instance, List<FloatMenuOption> __result)
        {
            if (!MP.IsInMultiplayer || __instance == null || __result == null) return;
            var vat = __instance;
            for (int i = 0; i < __result.Count; i++)
            {
                var opt = __result[i];
                if (opt?.action == null) continue;
                var orig = opt.action;
                opt.action = () =>
                {
                    if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) { orig(); return; }
                    var prev = fRequestedDef.GetValue(vat) as ThingDef;
                    orig();
                    var next = fRequestedDef.GetValue(vat) as ThingDef;
                    fRequestedDef.SetValue(vat, prev);
                    if (next != null) SyncSetRequestedGeneSeed(vat, next);
                };
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetRequestedGeneSeed(ThingComp vat, ThingDef def)
        {
            if (vat == null || vat.parent == null || vat.parent.Destroyed || !vatT.IsInstanceOfType(vat) || def == null) return;
            fRequestedDef.SetValue(vat, def);
        }

        private static bool PreFeatureSettingsAfterLoad()
        {
            return !MP.IsInMultiplayer;
        }
    }

    // =========================================================================
    // #15. Big and Small (RedMattis.BetterPrerequisites)
    // =========================================================================
    [MpCompatFor("RedMattis.BetterPrerequisites")]
    internal class VladHq_BigAndSmallCancelHediff
    {
        public VladHq_BigAndSmallCancelHediff(ModContentPack mod)
        {
            try
            {
                if (AccessTools.TypeByName("BigAndSmall.Comp_CanCancelHediff") != null)
                {
                    MpCompat.RegisterLambdaMethod("BigAndSmall.Comp_CanCancelHediff", "CompGetGizmos", 0);
                    Log.Message("[MPCompat - BigAndSmall] Synced Comp_CanCancelHediff.CompGetGizmos (0).");
                }
            }
            catch (Exception ex) { Log.Error("[MPCompat - BigAndSmall] Init failed: " + ex); }
        }
    }

    // =========================================================================
    // #16. Genetics! Mushkin (biomesteam.geneticsmushkin)
    //      - Window_PickCaste writes AbilityComp_CasteSwap.pickedCaste unsynced & unscribed
    // =========================================================================
    [MpCompatFor("biomesteam.geneticsmushkin")]
    internal class VladHq_GeneticsMushkin
    {
        private const string Tag = "[MPCompat - GeneticsMushkin] ";
        private static Type casteSwapT, pickWinT;
        private static FieldInfo fPickedCaste, fWinComp, fWinAction;
        private static readonly ConditionalWeakTable<object, XenotypeDef> UiSelection = new();

        public VladHq_GeneticsMushkin(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladHq_GeneticsMushkin);
                casteSwapT = AccessTools.TypeByName("BiomesGeneticsMushkin.AbilityComp_CasteSwap");
                pickWinT = AccessTools.TypeByName("BiomesGeneticsMushkin.Window_PickCaste");
                if (casteSwapT == null || pickWinT == null) return;

                fPickedCaste = AccessTools.Field(casteSwapT, "pickedCaste");
                fWinComp = AccessTools.Field(pickWinT, "comp");
                fWinAction = AccessTools.Field(pickWinT, "action");
                var ctor = pickWinT.GetConstructor(new[] { casteSwapT, typeof(Action) });
                var mDoWin = AccessTools.DeclaredMethod(pickWinT, "DoWindowContents", new[] { typeof(Rect) });
                var mPostExpose = AccessTools.DeclaredMethod(typeof(AbilityComp), nameof(AbilityComp.PostExposeData));
                if (fPickedCaste == null || fWinComp == null || fWinAction == null || ctor == null || mDoWin == null) return;

                MP.RegisterSyncMethod(me, nameof(SyncSetPickedCaste));
                h.Patch(ctor, postfix: new HarmonyMethod(me, nameof(PostPickCtor)));
                h.Patch(mDoWin,
                    prefix: new HarmonyMethod(me, nameof(PrePickDoWin)),
                    finalizer: new HarmonyMethod(me, nameof(FinPickDoWin)));
                if (mPostExpose != null)
                    h.Patch(mPostExpose, postfix: new HarmonyMethod(me, nameof(PostExposeCasteSwap)));
                Log.Message($"{Tag}Patched Window_PickCaste sync & AbilityComp_CasteSwap.pickedCaste scribe.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PostPickCtor(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            var comp = fWinComp.GetValue(__instance) as AbilityComp;
            var origAction = fWinAction.GetValue(__instance) as Action;
            if (comp == null || origAction == null) return;
            var cur = fPickedCaste.GetValue(comp) as XenotypeDef;
            if (cur != null) { UiSelection.Remove(__instance); UiSelection.Add(__instance, cur); }
            var win = __instance;
            fWinAction.SetValue(__instance, (Action)(() =>
            {
                if (MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand)
                {
                    UiSelection.TryGetValue(win, out var chosen);
                    SyncSetPickedCaste(comp, chosen);
                }
                origAction();
            }));
        }

        private static void PrePickDoWin(object __instance, out XenotypeDef __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || __instance == null) return;
            var comp = fWinComp.GetValue(__instance) as AbilityComp;
            if (comp == null) return;
            __state = fPickedCaste.GetValue(comp) as XenotypeDef;
            if (UiSelection.TryGetValue(__instance, out var uiVal))
                fPickedCaste.SetValue(comp, uiVal);
        }

        private static void FinPickDoWin(object __instance, XenotypeDef __state)
        {
            if (!MP.IsInMultiplayer || __instance == null) return;
            var comp = fWinComp.GetValue(__instance) as AbilityComp;
            if (comp == null) return;
            var cur = fPickedCaste.GetValue(comp) as XenotypeDef;
            UiSelection.Remove(__instance);
            if (cur != null) UiSelection.Add(__instance, cur);
            fPickedCaste.SetValue(comp, __state);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetPickedCaste(AbilityComp comp, XenotypeDef caste)
        {
            if (comp == null || !casteSwapT.IsInstanceOfType(comp)) return;
            fPickedCaste.SetValue(comp, caste);
        }

        private static void PostExposeCasteSwap(AbilityComp __instance)
        {
            if (__instance == null || !casteSwapT.IsInstanceOfType(__instance)) return;
            var caste = fPickedCaste.GetValue(__instance) as XenotypeDef;
            Scribe_Defs.Look(ref caste, "mp_pickedCaste");
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                fPickedCaste.SetValue(__instance, caste);
        }
    }

    // =========================================================================
    // #18. Logic Switch (borsh.logicswitches) — Building_TempSensor & Building_TimeSensor
    // =========================================================================
    [MpCompatFor("borsh.logicswitches")]
    internal class VladHq_LogicSwitchesSensors
    {
        private const string Tag = "[MPCompat - LogicSwitches Sensors] ";
        private static Type tempT, timeT;
        private static FieldInfo fTargetTemp, fTriggerHigher, fStartTime, fStopTime;

        public VladHq_LogicSwitchesSensors(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladHq_LogicSwitchesSensors);
                int patched = 0;

                tempT = AccessTools.TypeByName("LogicGatesMod.Building_TempSensor");
                timeT = AccessTools.TypeByName("LogicGatesMod.Building_TimeSensor");

                if (tempT != null)
                {
                    fTargetTemp = AccessTools.Field(tempT, "targetTemp");
                    fTriggerHigher = AccessTools.Field(tempT, "triggerIfHigher");
                    var mGiz = AccessTools.DeclaredMethod(tempT, "GetGizmos", Type.EmptyTypes);
                    if (fTargetTemp != null && fTriggerHigher != null && mGiz != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncTempSensorTarget)).CancelIfAnyArgNull();
                        MP.RegisterSyncMethod(me, nameof(SyncTempSensorToggle)).CancelIfAnyArgNull();
                        h.Patch(mGiz, postfix: new HarmonyMethod(me, nameof(PostTempGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                if (timeT != null)
                {
                    fStartTime = AccessTools.Field(timeT, "startTime");
                    fStopTime = AccessTools.Field(timeT, "stopTime");
                    var mGiz = AccessTools.DeclaredMethod(timeT, "GetGizmos", Type.EmptyTypes);
                    if (fStartTime != null && fStopTime != null && mGiz != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncTimeSensor)).CancelIfAnyArgNull();
                        h.Patch(mGiz, postfix: new HarmonyMethod(me, nameof(PostTimeGizmos)) { priority = Priority.Last });
                        patched++;
                    }
                }

                Log.Message($"{Tag}Patched {patched} TempSensor/TimeSensor gizmo syncs.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static IEnumerable<Gizmo> PostTempGizmos(IEnumerable<Gizmo> __result, Building __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || __result == null) return __result;
            var list = __result.ToList();
            var b = __instance;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is Command_Action cmd && cmd.action != null)
                {
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) { orig(); return; }
                        bool prevTrig = (bool)fTriggerHigher.GetValue(b);
                        int winBefore = Find.WindowStack?.Windows?.Count ?? 0;
                        orig();
                        bool curTrig = (bool)fTriggerHigher.GetValue(b);
                        if (curTrig != prevTrig)
                        {
                            fTriggerHigher.SetValue(b, prevTrig);
                            SyncTempSensorToggle(b, curTrig);
                            return;
                        }
                        var wins = Find.WindowStack?.Windows;
                        if (wins != null && wins.Count > winBefore && wins[wins.Count - 1] is Dialog_Slider slider)
                        {
                            var fConf = AccessTools.Field(typeof(Dialog_Slider), "confirmAction");
                            var origConf = fConf?.GetValue(slider) as Action<int>;
                            if (origConf != null)
                                fConf.SetValue(slider, (Action<int>)(val => SyncTempSensorTarget(b, val)));
                        }
                    };
                }
            }
            return list;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncTempSensorTarget(Thing b, float val)
        {
            if (b == null || b.Destroyed || !tempT.IsInstanceOfType(b)) return;
            fTargetTemp.SetValue(b, val);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncTempSensorToggle(Thing b, bool triggerHigher)
        {
            if (b == null || b.Destroyed || !tempT.IsInstanceOfType(b)) return;
            fTriggerHigher.SetValue(b, triggerHigher);
        }

        private static IEnumerable<Gizmo> PostTimeGizmos(IEnumerable<Gizmo> __result, Building __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || __result == null) return __result;
            var list = __result.ToList();
            var b = __instance;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is Command_Action cmd && cmd.action != null)
                {
                    var orig = cmd.action;
                    cmd.action = () =>
                    {
                        if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) { orig(); return; }
                        int winBefore = Find.WindowStack?.Windows?.Count ?? 0;
                        orig();
                        var wins = Find.WindowStack?.Windows;
                        if (wins != null && wins.Count > winBefore && wins[wins.Count - 1] is Dialog_Slider slider)
                        {
                            var fConf = AccessTools.Field(typeof(Dialog_Slider), "confirmAction");
                            var origConf = fConf?.GetValue(slider) as Action<int>;
                            if (origConf != null)
                            {
                                fConf.SetValue(slider, (Action<int>)(val =>
                                {
                                    float prevS = (float)fStartTime.GetValue(b);
                                    float prevE = (float)fStopTime.GetValue(b);
                                    origConf(val);
                                    float curS = (float)fStartTime.GetValue(b);
                                    float curE = (float)fStopTime.GetValue(b);
                                    fStartTime.SetValue(b, prevS);
                                    fStopTime.SetValue(b, prevE);
                                    if (!Mathf.Approximately(curS, prevS)) SyncTimeSensor(b, false, curS);
                                    else if (!Mathf.Approximately(curE, prevE)) SyncTimeSensor(b, true, curE);
                                }));
                            }
                        }
                    };
                }
            }
            return list;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncTimeSensor(Thing b, bool isStop, float val)
        {
            if (b == null || b.Destroyed || !timeT.IsInstanceOfType(b)) return;
            if (isStop) fStopTime.SetValue(b, val);
            else fStartTime.SetValue(b, val);
        }
    }

    // =========================================================================
    // #19. Asimov (neronix17.asimov) — Comp_Hibernation autoHibernate toggle
    // =========================================================================
    [MpCompatFor("neronix17.asimov")]
    internal class VladHq_AsimovHibernation
    {
        private const string Tag = "[MPCompat - Asimov Hibernation] ";
        private static Type compT;
        private static FieldInfo fAutoHib;

        public VladHq_AsimovHibernation(ModContentPack mod)
        {
            try
            {
                compT = AccessTools.TypeByName("Asimov.Comp_Hibernation");
                if (compT == null) return;
                fAutoHib = AccessTools.Field(compT, "autoHibernate");
                var mGiz = AccessTools.DeclaredMethod(compT, "CompGetGizmosExtra", Type.EmptyTypes);
                if (fAutoHib == null || mGiz == null) return;

                var me = typeof(VladHq_AsimovHibernation);
                MP.RegisterSyncMethod(me, nameof(SyncAutoHibernate)).CancelIfAnyArgNull();
                MpCompat.harmony.Patch(mGiz, postfix: new HarmonyMethod(me, nameof(PostGizmos)) { priority = Priority.Last });
                Log.Message($"{Tag}Patched Comp_Hibernation autoHibernate toggle sync.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static IEnumerable<Gizmo> PostGizmos(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || __result == null) return __result;
            var list = __result.ToList();
            var comp = __instance;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is Command_Toggle tog && tog.toggleAction != null)
                {
                    var orig = tog.toggleAction;
                    tog.toggleAction = () =>
                    {
                        if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) { orig(); return; }
                        bool prev = (bool)fAutoHib.GetValue(comp);
                        orig();
                        bool cur = (bool)fAutoHib.GetValue(comp);
                        if (cur != prev)
                        {
                            fAutoHib.SetValue(comp, prev);
                            SyncAutoHibernate(comp, cur);
                        }
                    };
                }
            }
            return list;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncAutoHibernate(ThingComp comp, bool autoHib)
        {
            if (comp == null || comp.parent == null || comp.parent.Destroyed || !compT.IsInstanceOfType(comp)) return;
            fAutoHib.SetValue(comp, autoHib);
        }
    }

    // =========================================================================
    // #20. Imperial Knights (toxicbuckle565.imperialknightsoftherim) — Ram Jets toggle
    // =========================================================================
    [MpCompatFor("toxicbuckle565.imperialknightsoftherim")]
    internal class VladHq_ImperialKnightsRamJets
    {
        private const string Tag = "[MPCompat - ImperialKnights RamJets] ";
        private static Type headT;
        private static FieldInfo fRamJets;

        public VladHq_ImperialKnightsRamJets(ModContentPack mod)
        {
            try
            {
                headT = AccessTools.TypeByName("LIK.CompKnightHead");
                var patchT = AccessTools.TypeByName("LIK.Patch_RamJetGizmo");
                if (headT == null || patchT == null) return;
                fRamJets = AccessTools.Field(headT, "ramJets");
                var mMake = AccessTools.DeclaredMethod(patchT, "Make", new[] { headT });
                if (fRamJets == null || mMake == null) return;

                var me = typeof(VladHq_ImperialKnightsRamJets);
                MP.RegisterSyncMethod(me, nameof(SyncSetRamJets)).CancelIfAnyArgNull();
                MpCompat.harmony.Patch(mMake, postfix: new HarmonyMethod(me, nameof(PostMakeRamJetGizmo)) { priority = Priority.Last });
                Log.Message($"{Tag}Patched Patch_RamJetGizmo.Make toggle sync.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static IEnumerable<Gizmo> PostMakeRamJetGizmo(IEnumerable<Gizmo> __result, ThingComp __0)
        {
            if (!MP.IsInMultiplayer || __0 == null || __result == null) return __result;
            var list = __result.ToList();
            var comp = __0;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is Command_Toggle tog && tog.toggleAction != null)
                {
                    tog.toggleAction = () =>
                    {
                        bool cur = (bool)fRamJets.GetValue(comp);
                        SyncSetRamJets(comp, !cur);
                    };
                }
            }
            return list;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetRamJets(ThingComp comp, bool ramJets)
        {
            if (comp == null || comp.parent == null || comp.parent.Destroyed || !headT.IsInstanceOfType(comp)) return;
            fRamJets.SetValue(comp, ramJets);
        }
    }

    // =========================================================================
    // #21. Fortified Features Framework (AOBA.Framework) — ITab_MissileAssembly
    //      Suppress local RefundDeliveredIfIdle in MP UI & sync all 5 write paths atomically via concrete defNames
    // =========================================================================
    [MpCompatFor("AOBA.Framework")]
    internal class VladHq_FortifiedMissileTab
    {
        private const string Tag = "[MPCompat - Fortified MissileTab] ";
        private static Type compT, cfgT, tabT, bodyDefT, partDefT;
        private static PropertyInfo pTabComp;
        private static FieldInfo fPending, fConfirmed, fBody, fParts;
        private static MethodInfo mEnsureInit, mPrune, mRefund;

        private struct MissileSnap
        {
            public bool Active;
            public ThingComp Comp;
            public string BodyName;
            public List<string> PartNames;
            public bool Confirmed;
            public int WinBefore;
        }

        public VladHq_FortifiedMissileTab(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladHq_FortifiedMissileTab);
                compT = AccessTools.TypeByName("Fortified.CompMissileConfig");
                cfgT = AccessTools.TypeByName("Fortified.MissileConfig");
                tabT = AccessTools.TypeByName("Fortified.ITab_MissileAssembly");
                bodyDefT = AccessTools.TypeByName("Fortified.MissileBodyDef");
                partDefT = AccessTools.TypeByName("Fortified.MissilePartDef");
                if (compT == null || cfgT == null || tabT == null || bodyDefT == null || partDefT == null) return;

                pTabComp = AccessTools.Property(tabT, "Comp");
                fPending = AccessTools.Field(compT, "pending");
                fConfirmed = AccessTools.Field(compT, "assemblyConfirmed");
                fBody = AccessTools.Field(cfgT, "body");
                fParts = AccessTools.Field(cfgT, "parts");
                mEnsureInit = AccessTools.DeclaredMethod(compT, "EnsureInit", Type.EmptyTypes);
                mPrune = AccessTools.DeclaredMethod(cfgT, "PruneIncompatible", Type.EmptyTypes);
                mRefund = AccessTools.DeclaredMethod(compT, "RefundDeliveredIfIdle", Type.EmptyTypes);
                var mFillTab = AccessTools.DeclaredMethod(tabT, "FillTab", Type.EmptyTypes);
                var mApplyDesign = AccessTools.DeclaredMethod(tabT, "ApplyDesign");
                if (pTabComp == null || fPending == null || fConfirmed == null || fBody == null || fParts == null || mFillTab == null) return;

                MP.RegisterSyncMethod(me, nameof(SyncSetMissilePending));
                if (mRefund != null)
                    h.Patch(mRefund, prefix: new HarmonyMethod(me, nameof(PreRefundSuppressInUi)) { priority = Priority.First });
                h.Patch(mFillTab,
                    prefix: new HarmonyMethod(me, nameof(PreFillTab)),
                    finalizer: new HarmonyMethod(me, nameof(FinFillTab)));
                if (mApplyDesign != null)
                    h.Patch(mApplyDesign, prefix: new HarmonyMethod(me, nameof(PreApplyDesign)) { priority = Priority.First });

                Log.Message($"{Tag}Patched ITab_MissileAssembly (FillTab/DrawSlot/ApplyDesign/Refund) sync.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreRefundSuppressInUi()
        {
            return !(MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand);
        }

        private static (string bodyName, List<string> partNames, bool confirmed) ReadPending(ThingComp comp)
        {
            var pend = fPending.GetValue(comp);
            var body = pend != null ? fBody.GetValue(pend) as Def : null;
            var parts = new List<string>();
            if (pend != null && fParts.GetValue(pend) is IList pl)
            {
                for (int i = 0; i < pl.Count; i++)
                    if (pl[i] is Def d && !string.IsNullOrEmpty(d.defName)) parts.Add(d.defName);
            }
            bool conf = (bool)fConfirmed.GetValue(comp);
            return (body?.defName ?? "", parts, conf);
        }

        private static void WritePending(ThingComp comp, string bodyDefName, List<string> partDefNames, bool confirmed, bool doRefund)
        {
            mEnsureInit?.Invoke(comp, null);
            var pend = fPending.GetValue(comp);
            if (pend == null) return;
            var body = !string.IsNullOrEmpty(bodyDefName) ? GenDefDatabase.GetDef(bodyDefT, bodyDefName, errorOnFail: false) : null;
            fBody.SetValue(pend, body);
            if (fParts.GetValue(pend) is IList pl)
            {
                pl.Clear();
                if (partDefNames != null)
                {
                    for (int i = 0; i < partDefNames.Count; i++)
                    {
                        var pn = partDefNames[i];
                        if (string.IsNullOrEmpty(pn)) continue;
                        var pd = GenDefDatabase.GetDef(partDefT, pn, errorOnFail: false);
                        if (pd != null) pl.Add(pd);
                    }
                }
            }
            mPrune?.Invoke(pend, null);
            fConfirmed.SetValue(comp, confirmed);
            if (doRefund) mRefund?.Invoke(comp, null);
        }

        private static bool SameParts(List<string> a, List<string> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        private static void PreFillTab(object __instance, out MissileSnap __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return;
            var comp = pTabComp.GetValue(__instance) as ThingComp;
            if (comp == null) return;
            var (bodyName, partNames, conf) = ReadPending(comp);
            __state = new MissileSnap
            {
                Active = true,
                Comp = comp,
                BodyName = bodyName,
                PartNames = partNames,
                Confirmed = conf,
                WinBefore = Find.WindowStack?.Windows?.Count ?? 0
            };
        }

        private static void FinFillTab(MissileSnap __state)
        {
            if (!__state.Active || __state.Comp == null) return;
            var (curBody, curParts, curConf) = ReadPending(__state.Comp);
            if (curBody != __state.BodyName || curConf != __state.Confirmed || !SameParts(curParts, __state.PartNames))
            {
                WritePending(__state.Comp, __state.BodyName, __state.PartNames, __state.Confirmed, doRefund: false);
                SyncSetMissilePending(__state.Comp, curBody, curParts, curConf);
            }

            // Wrap any FloatMenu opened during FillTab / DrawSlot (body/part pickers)
            var wins = Find.WindowStack?.Windows;
            if (wins != null && wins.Count > __state.WinBefore && wins[wins.Count - 1] is FloatMenu fm && fm.options != null)
            {
                var comp = __state.Comp;
                for (int i = 0; i < fm.options.Count; i++)
                {
                    var opt = fm.options[i];
                    if (opt?.action == null) continue;
                    var orig = opt.action;
                    opt.action = () =>
                    {
                        if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) { orig(); return; }
                        var (pb, pp, pc) = ReadPending(comp);
                        orig();
                        var (nb, np, nc) = ReadPending(comp);
                        if (nb != pb || nc != pc || !SameParts(np, pp))
                        {
                            WritePending(comp, pb, pp, pc, doRefund: false);
                            SyncSetMissilePending(comp, nb, np, nc);
                        }
                    };
                }
            }
        }

        private static bool PreApplyDesign(ThingComp comp, object design)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            if (comp == null || design == null) return false;
            var body = fBody.GetValue(design) as Def;
            var partNames = new List<string>();
            if (fParts.GetValue(design) is IList pl)
            {
                for (int i = 0; i < pl.Count; i++)
                    if (pl[i] is Def d && !string.IsNullOrEmpty(d.defName)) partNames.Add(d.defName);
            }
            SyncSetMissilePending(comp, body?.defName ?? "", partNames, false);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetMissilePending(ThingComp comp, string bodyDefName, List<string> partDefNames, bool confirmed)
        {
            if (comp == null || comp.parent == null || comp.parent.Destroyed || !compT.IsInstanceOfType(comp)) return;
            WritePending(comp, bodyDefName, partDefNames, confirmed, doRefund: true);
        }
    }

    // =========================================================================
    // #22. VQE - Ancients (vanillaquestsexpanded.ancients)
    //      - Building_PneumaticTubeLaunchPort.Launch
    //      - Dialog_LoadPneumaticTube.TryAccept
    // =========================================================================
    [MpCompatFor("vanillaquestsexpanded.ancients")]
    internal class VladHq_VqeAncientsPneumatic
    {
        private const string Tag = "[MPCompat - VQE Ancients Pneumatic] ";
        private static Type portT, dlgT, compTransT;
        private static FieldInfo fDlgTransporter, fDlgTransferables;
        private static PropertyInfo pMassUsage, pMassCap;
        private static MethodInfo mResetNotified;

        public VladHq_VqeAncientsPneumatic(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladHq_VqeAncientsPneumatic);
                int patched = 0;

                portT = AccessTools.TypeByName("VanillaQuestsExpandedAncients.Building_PneumaticTubeLaunchPort");
                dlgT = AccessTools.TypeByName("VanillaQuestsExpandedAncients.Dialog_LoadPneumaticTube");
                compTransT = AccessTools.TypeByName("VanillaQuestsExpandedAncients.CompPneumaticTransporter");

                if (portT != null)
                {
                    var mLaunch = AccessTools.DeclaredMethod(portT, "Launch", Type.EmptyTypes);
                    if (mLaunch != null) { MP.RegisterSyncMethod(mLaunch); patched++; }
                }

                if (dlgT != null && compTransT != null)
                {
                    fDlgTransporter = AccessTools.Field(dlgT, "transporter");
                    fDlgTransferables = AccessTools.Field(dlgT, "transferables");
                    pMassUsage = AccessTools.Property(dlgT, "MassUsage");
                    pMassCap = AccessTools.Property(dlgT, "MassCapacity");
                    mResetNotified = AccessTools.DeclaredMethod(compTransT, "ResetNotifiedFlag", Type.EmptyTypes);
                    var mAccept = AccessTools.DeclaredMethod(dlgT, "TryAccept", Type.EmptyTypes);
                    if (fDlgTransporter != null && fDlgTransferables != null && mAccept != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncLoadPneumaticTube));
                        h.Patch(mAccept, prefix: new HarmonyMethod(me, nameof(PreTryAccept)) { priority = Priority.First });
                        patched++;
                    }
                }

                Log.Message($"{Tag}Patched {patched} PneumaticTube Launch/Load hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static bool PreTryAccept(object __instance, ref bool __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            if (pMassUsage != null && pMassCap != null && (float)pMassUsage.GetValue(__instance) > (float)pMassCap.GetValue(__instance))
            {
                Messages.Message("TooBigTransportersMassUsage".Translate(), MessageTypeDefOf.RejectInput, historical: false);
                __result = false;
                return false;
            }
            var transporter = fDlgTransporter.GetValue(__instance) as ThingComp;
            var trs = fDlgTransferables.GetValue(__instance) as List<TransferableOneWay>;
            if (transporter == null || trs == null) { __result = false; return false; }

            var groupSizes = new List<int>();
            var flatThings = new List<Thing>();
            var counts = new List<int>();
            for (int i = 0; i < trs.Count; i++)
            {
                var tr = trs[i];
                if (tr.CountToTransfer <= 0 || tr.things == null || tr.things.Count == 0) continue;
                int added = 0;
                for (int j = 0; j < tr.things.Count; j++)
                {
                    if (tr.things[j] != null && !tr.things[j].Destroyed)
                    {
                        flatThings.Add(tr.things[j]);
                        added++;
                    }
                }
                if (added > 0)
                {
                    groupSizes.Add(added);
                    counts.Add(tr.CountToTransfer);
                }
            }
            SyncLoadPneumaticTube(transporter, groupSizes, flatThings, counts);
            __result = true;
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncLoadPneumaticTube(ThingComp transporterComp, List<int> groupSizes, List<Thing> flatThings, List<int> counts)
        {
            if (transporterComp is not CompTransporter ct || ct.parent == null || ct.parent.Destroyed || !compTransT.IsInstanceOfType(ct)) return;
            if (groupSizes == null || flatThings == null || counts == null) return;
            mResetNotified?.Invoke(ct, null);
            TransporterUtility.InitiateLoading(new List<CompTransporter> { ct });
            int offset = 0;
            int gCount = Math.Min(groupSizes.Count, counts.Count);
            for (int g = 0; g < gCount; g++)
            {
                int sz = groupSizes[g];
                int cnt = counts[g];
                var tr = new TransferableOneWay();
                for (int k = 0; k < sz && offset < flatThings.Count; k++, offset++)
                {
                    var t = flatThings[offset];
                    if (t != null && !t.Destroyed) tr.things.Add(t);
                }
                if (tr.HasAnyThing && cnt > 0)
                    ct.AddToTheToLoadList(tr, Math.Min(cnt, tr.MaxCount));
            }
        }
    }

    // =========================================================================
    // #23. Select Attached Mechanoid (hakan.selectattachedmechanoid)
    //      Persisted pending choices across MP join-point reloads via GameComponent_VladHqPending
    // =========================================================================
    [MpCompatFor("hakan.selectattachedmechanoid")]
    internal class VladHq_SelectAttachedMechanoid
    {
        private const string Tag = "[MPCompat - SelectAttachedMech] ";
        private static Type dlgT;
        private static FieldInfo fOnSelected, fMechanitor;
        private static MethodInfo mGenerateQuest, mAvailableChoices;
        private static ConstructorInfo ctorDlg;

        public VladHq_SelectAttachedMechanoid(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladHq_SelectAttachedMechanoid);
                var selT = AccessTools.TypeByName("SelectAttachedMechanoid.StartingMechSelection");
                dlgT = AccessTools.TypeByName("SelectAttachedMechanoid.Dialog_SelectAttachedMechanoid");
                if (selT == null || dlgT == null) return;

                fOnSelected = AccessTools.Field(dlgT, "onSelected");
                fMechanitor = AccessTools.Field(dlgT, "mechanitor");
                mGenerateQuest = AccessTools.DeclaredMethod(selT, "GenerateQuest", new[] { typeof(QuestScriptDef), typeof(Pawn), typeof(bool?), typeof(PawnKindDef) });
                mAvailableChoices = AccessTools.DeclaredMethod(selT, "AvailableMechChoices", Type.EmptyTypes);
                ctorDlg = dlgT.GetConstructor(new[] { typeof(Pawn), typeof(List<PawnKindDef>), typeof(Action<PawnKindDef>) });
                var mOpen = AccessTools.DeclaredMethod(selT, "OpenDialog");
                var mSelect = AccessTools.DeclaredMethod(dlgT, "Select", new[] { typeof(PawnKindDef) });
                if (fOnSelected == null || fMechanitor == null || mGenerateQuest == null || mSelect == null) return;

                MP.RegisterSyncMethod(me, nameof(SyncSelectStartingMech));
                if (mOpen != null)
                    h.Patch(mOpen, postfix: new HarmonyMethod(me, nameof(PostOpenDialog)));
                h.Patch(mSelect, prefix: new HarmonyMethod(me, nameof(PreSelect)) { priority = Priority.First });
                Log.Message($"{Tag}Patched Dialog_SelectAttachedMechanoid sync with reload persistence.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PostOpenDialog(object __0, Pawn __1)
        {
            if (!MP.IsInMultiplayer || __1 == null) return;
            var pend = Current.Game?.GetComponent<GameComponent_VladHqPending>();
            if (pend == null) return;
            // Capture questDef & discovered from CompUseEffect_GiveQuest.Props for reload restoration
            QuestScriptDef qd = null;
            int disc = -1;
            var props = __0 != null ? AccessTools.Property(__0.GetType(), "Props")?.GetValue(__0) : null;
            if (props != null)
            {
                qd = AccessTools.Field(props.GetType(), "quest")?.GetValue(props) as QuestScriptDef;
                var dObj = AccessTools.Field(props.GetType(), "discovered")?.GetValue(props);
                if (dObj is bool b) disc = b ? 1 : 0;
            }
            pend.AddPendingMech(__1, qd, disc);
        }

        internal static void ReopenPendingDialog(PendingStartingMechEntry entry)
        {
            if (entry?.mechanitor == null || entry.questDef == null || ctorDlg == null || mAvailableChoices == null) return;
            var choices = mAvailableChoices.Invoke(null, null) as List<PawnKindDef>;
            if (choices == null || choices.Count == 0) return;
            bool? disc = entry.discoveredState < 0 ? (bool?)null : (entry.discoveredState == 1);
            Action<PawnKindDef> cb = sel => SyncSelectStartingMech(entry.questDef, entry.mechanitor, entry.discoveredState, sel);
            var win = ctorDlg.Invoke(new object[] { entry.mechanitor, choices, cb }) as Window;
            if (win != null) Find.WindowStack?.Add(win);
        }

        private static bool PreSelect(Window __instance, PawnKindDef selectedMech)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            var del = fOnSelected.GetValue(__instance) as Delegate;
            var user = fMechanitor.GetValue(__instance) as Pawn;
            QuestScriptDef questDef = null;
            int discoveredState = -1;
            if (del?.Target != null)
            {
                foreach (var fi in del.Target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (fi.FieldType == typeof(QuestScriptDef)) questDef = fi.GetValue(del.Target) as QuestScriptDef;
                    else if (fi.FieldType == typeof(bool?))
                    {
                        var b = (bool?)fi.GetValue(del.Target);
                        discoveredState = !b.HasValue ? -1 : (b.Value ? 1 : 0);
                    }
                    else if (fi.FieldType == typeof(PendingStartingMechEntry) && fi.GetValue(del.Target) is PendingStartingMechEntry pe)
                    {
                        questDef = pe.questDef;
                        discoveredState = pe.discoveredState;
                    }
                }
            }
            __instance.Close();
            if (questDef != null && user != null)
                SyncSelectStartingMech(questDef, user, discoveredState, selectedMech);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSelectStartingMech(QuestScriptDef questDef, Pawn user, int discoveredState, PawnKindDef selectedMech)
        {
            if (user == null || questDef == null) return;
            var wins = Find.WindowStack?.Windows;
            if (wins != null)
            {
                for (int i = wins.Count - 1; i >= 0; i--)
                {
                    if (dlgT.IsInstanceOfType(wins[i]) && ReferenceEquals(fMechanitor.GetValue(wins[i]), user))
                        Find.WindowStack.TryRemove(wins[i], doCloseSound: false);
                }
            }
            var pend = Current.Game?.GetComponent<GameComponent_VladHqPending>();
            if (pend != null && !pend.ConsumePendingMech(user.thingIDNumber)) return;
            bool? disc = discoveredState < 0 ? (bool?)null : (discoveredState == 1);
            mGenerateQuest.Invoke(null, new object[] { questDef, user, disc, selectedMech });
        }
    }

    // =========================================================================
    // #25. VPE - Pyromancer (vpe.pyromancer.sentinel) — WorldObject_ThermalAscension
    //      Persisted in GameComponent_VladHqPending across MP join-point reloads & reopened in FinalizeInit
    // =========================================================================
    [MpCompatFor("vpe.pyromancer.sentinel")]
    internal class VladHq_VpePyromancer
    {
        private const string Tag = "[MPCompat - VPE Pyromancer] ";
        private static FieldInfo fStoredPawn;
        private static MethodInfo mSpawnPawnInMap;

        public VladHq_VpePyromancer(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladHq_VpePyromancer);
                var woT = AccessTools.TypeByName("VPE_Pyromancer_STNL.WorldObject_ThermalAscension");
                if (woT == null) return;
                fStoredPawn = AccessTools.Field(woT, "storedPawn");
                mSpawnPawnInMap = woT.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                    .FirstOrDefault(m =>
                    {
                        if (!m.Name.Contains("SpawnPawnInMap")) return false;
                        var ps = m.GetParameters();
                        return ps.Length == 3 && ps[0].ParameterType == typeof(Pawn) && ps[1].ParameterType == typeof(IntVec3) && ps[2].ParameterType == typeof(Map);
                    });
                var mJoinMap = woT.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                    .FirstOrDefault(m =>
                    {
                        if (!m.Name.Contains("JoinMap")) return false;
                        var ps = m.GetParameters();
                        return ps.Length == 1 && ps[0].ParameterType == typeof(Map);
                    });
                if (mSpawnPawnInMap == null) return;

                MP.RegisterSyncMethod(me, nameof(SyncThermalAscensionDrop));
                if (mJoinMap != null && fStoredPawn != null)
                    h.Patch(mJoinMap, prefix: new HarmonyMethod(me, nameof(PreJoinMap)));
                h.Patch(mSpawnPawnInMap, prefix: new HarmonyMethod(me, nameof(PreSpawnPawnInMap)) { priority = Priority.First });
                Log.Message($"{Tag}Patched WorldObject_ThermalAscension SpawnPawnInMap sync with reload persistence.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void PreJoinMap(object __instance, Map __0)
        {
            if (!MP.IsInMultiplayer || __instance == null || __0 == null) return;
            if (fStoredPawn.GetValue(__instance) is Pawn p)
                Current.Game?.GetComponent<GameComponent_VladHqPending>()?.AddPendingAscension(p, __0);
        }

        internal static void ReopenPendingTargeting(PendingAscensionEntry entry)
        {
            if (entry?.pawn == null || entry.map == null || entry.pawn.Spawned || entry.pawn.ParentHolder is Skyfaller) return;
            if (!Find.Maps.Contains(entry.map)) return;
            if (entry.pawn.Faction != null && entry.pawn.Faction != MP.RealPlayerFaction) return;
            int pawnId = entry.pawn.thingIDNumber;
            var map = entry.map;
            Find.Targeter?.BeginTargeting(TargetingParameters.ForCell(),
                target => SyncThermalAscensionDrop(pawnId, target.Cell, map));
        }

        private static bool PreSpawnPawnInMap(Pawn __0, IntVec3 __1, Map __2)
        {
            if (!MP.IsInMultiplayer) return true;
            if (!MP.InInterface || MP.IsExecutingSyncCommand)
            {
                if (__0 != null)
                    Current.Game?.GetComponent<GameComponent_VladHqPending>()?.ConsumePendingAscension(__0.thingIDNumber);
                return true;
            }
            if (__0 != null && __2 != null)
            {
                Current.Game?.GetComponent<GameComponent_VladHqPending>()?.AddPendingAscension(__0, __2);
                SyncThermalAscensionDrop(__0.thingIDNumber, __1, __2);
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncThermalAscensionDrop(int pawnId, IntVec3 dropPos, Map map)
        {
            if (map == null || !Find.Maps.Contains(map)) return;
            var pend = Current.Game?.GetComponent<GameComponent_VladHqPending>();
            var entry = pend?.ConsumePendingAscension(pawnId);
            Pawn pawn = entry?.pawn;
            if (pawn == null && Find.WorldPawns?.AllPawnsAliveOrDead != null)
            {
                var wp = Find.WorldPawns.AllPawnsAliveOrDead;
                for (int i = 0; i < wp.Count; i++)
                    if (wp[i]?.thingIDNumber == pawnId) { pawn = wp[i]; break; }
            }
            if (pawn == null || pawn.Spawned || pawn.ParentHolder is Skyfaller) return;
            Find.Targeter?.StopTargeting();
            mSpawnPawnInMap.Invoke(null, new object[] { pawn, dropPos, map });
        }
    }

    // =========================================================================
    // #28. Auto-Cast Specialist Commands (linnun.autocastspecialistcommands)
    //      - Right-click gizmo flips 7 static settings bools unsynced
    // =========================================================================
    [MpCompatFor("linnun.autocastspecialistcommands")]
    internal class VladHq_AutoCastSpecialist
    {
        private const string Tag = "[MPCompat - AutoCastSpecialist] ";
        private static readonly string[] FlagNames =
        {
            "enableAutoCastFarmingCommand",
            "enableAutoCastMiningCommand",
            "enableAutoCastProductionCommand",
            "enableAutoCastResearchCommand",
            "enableAutoCastCookingCommand",
            "enableAutoCastVoidCommand",
            "enableAutoCastMajordomoWorkCommand"
        };

        internal static Type modT;
        internal static FieldInfo fSettings;
        internal static FieldInfo[] FlagFields;
        private static bool[] localBackup;
        private static bool writingSettings;

        public VladHq_AutoCastSpecialist(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladHq_AutoCastSpecialist);
                modT = AccessTools.TypeByName("AutoCastSpecialistCommands.AutoCastSpecialistCommands");
                var settingsT = AccessTools.TypeByName("AutoCastSpecialistCommands.AutoCastSpecialistCommandsSettings");
                var gizPatchT = AccessTools.TypeByName("AutoCastSpecialistCommands.Patch_Pawn_GetGizmos");
                if (modT == null || settingsT == null) return;

                fSettings = AccessTools.Field(modT, "settings");
                FlagFields = FlagNames.Select(n => AccessTools.Field(settingsT, n)).ToArray();
                if (fSettings == null || FlagFields.Any(f => f == null)) return;

                MP.RegisterSyncMethod(me, nameof(SyncSetAutoCastFlag));
                MP.RegisterSyncMethod(me, nameof(SyncAllAutoCastFlags)).SetHostOnly();

                var mGiz = gizPatchT == null ? null : AccessTools.DeclaredMethod(gizPatchT, "GizmoOnGUIPrefix");
                if (mGiz != null)
                {
                    h.Patch(mGiz,
                        prefix: new HarmonyMethod(me, nameof(PreGizmoOnGui)),
                        finalizer: new HarmonyMethod(me, nameof(FinGizmoOnGui)));
                }

                var mDoWin = AccessTools.DeclaredMethod(modT, "DoSettingsWindowContents", new[] { typeof(Rect) });
                if (mDoWin != null)
                {
                    h.Patch(mDoWin,
                        prefix: new HarmonyMethod(me, nameof(PreDoSettings)),
                        finalizer: new HarmonyMethod(me, nameof(FinDoSettings)));
                }

                var mWrite = AccessTools.DeclaredMethod(typeof(Mod), nameof(Mod.WriteSettings));
                if (mWrite != null)
                {
                    h.Patch(mWrite,
                        prefix: new HarmonyMethod(me, nameof(PreWriteSettings)),
                        finalizer: new HarmonyMethod(me, nameof(FinWriteSettings)));
                }

                var mClear = AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
                if (mClear != null) h.Patch(mClear, postfix: new HarmonyMethod(me, nameof(RestoreLocalBackup)));

                Log.Message($"{Tag}Patched 7 Auto-Cast Specialist flags (gizmo right-click + session settings sync).");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        internal static bool[] ReadFlags()
        {
            var s = fSettings?.GetValue(null);
            if (s == null || FlagFields == null) return null;
            var arr = new bool[FlagFields.Length];
            for (int i = 0; i < FlagFields.Length; i++) arr[i] = (bool)FlagFields[i].GetValue(s);
            return arr;
        }

        internal static void ApplyFlags(bool[] arr)
        {
            var s = fSettings?.GetValue(null);
            if (s == null || arr == null || FlagFields == null) return;
            for (int i = 0; i < FlagFields.Length && i < arr.Length; i++)
                FlagFields[i].SetValue(s, arr[i]);
        }

        internal static void CaptureLocalBackup()
        {
            if (localBackup == null) localBackup = ReadFlags();
        }

        internal static void RestoreLocalBackup()
        {
            if (localBackup == null) return;
            ApplyFlags(localBackup);
            localBackup = null;
        }

        private static void PreGizmoOnGui(out bool[] __state)
        {
            __state = MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand ? ReadFlags() : null;
        }

        private static void FinGizmoOnGui(bool[] __state)
        {
            if (__state == null) return;
            var after = ReadFlags();
            if (after == null) return;
            for (int i = 0; i < __state.Length; i++)
            {
                if (after[i] != __state[i])
                {
                    ApplyFlags(__state);
                    SyncSetAutoCastFlag(i, after[i]);
                    return;
                }
            }
        }

        private static void PreDoSettings(out bool[] __state) => __state = MP.IsInMultiplayer ? ReadFlags() : null;

        private static void FinDoSettings(bool[] __state)
        {
            if (__state == null) return;
            var after = ReadFlags();
            if (after == null) return;
            ApplyFlags(__state);
            bool diff = false;
            int mask = 0;
            for (int i = 0; i < after.Length; i++)
            {
                if (after[i] != __state[i]) diff = true;
                if (after[i]) mask |= (1 << i);
            }
            if (diff && MP.IsHosting)
            {
                localBackup = after;
                SyncAllAutoCastFlags(mask);
            }
        }

        private static void PreWriteSettings(Mod __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsHosting || __instance == null || localBackup == null) return;
            if (__instance.GetType() != modT) return;
            writingSettings = true;
            ApplyFlags(localBackup);
        }

        private static void FinWriteSettings()
        {
            if (!writingSettings) return;
            writingSettings = false;
            Current.Game?.GetComponent<GameComponent_AutoCastSpecialistSettings>()?.ApplySessionValues();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSetAutoCastFlag(int index, bool value)
        {
            var comp = Current.Game?.GetComponent<GameComponent_AutoCastSpecialistSettings>();
            if (comp != null) comp.SetFlag(index, value);
            else if (FlagFields != null && index >= 0 && index < FlagFields.Length)
            {
                var s = fSettings?.GetValue(null);
                if (s != null) FlagFields[index].SetValue(s, value);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncAllAutoCastFlags(int mask)
        {
            var arr = new bool[FlagNames.Length];
            for (int i = 0; i < arr.Length; i++) arr[i] = (mask & (1 << i)) != 0;
            var comp = Current.Game?.GetComponent<GameComponent_AutoCastSpecialistSettings>();
            if (comp != null) comp.SetAll(arr);
            else { CaptureLocalBackup(); ApplyFlags(arr); }
        }
    }

    public class GameComponent_AutoCastSpecialistSettings : GameComponent
    {
        private bool initialized;
        private int flagMask = 0x3F; // first 6 true, 7th false (matches mod defaults)

        public GameComponent_AutoCastSpecialistSettings(Game game) { }

        public void SetFlag(int index, bool value)
        {
            if (!initialized) CaptureFromCurrent();
            if (value) flagMask |= (1 << index);
            else flagMask &= ~(1 << index);
            ApplySessionValues();
        }

        public void SetAll(bool[] arr)
        {
            initialized = true;
            int m = 0;
            for (int i = 0; i < arr.Length; i++) if (arr[i]) m |= (1 << i);
            flagMask = m;
            ApplySessionValues();
        }

        public void ApplySessionValues()
        {
            if (!initialized || VladHq_AutoCastSpecialist.FlagFields == null) return;
            VladHq_AutoCastSpecialist.CaptureLocalBackup();
            var arr = new bool[VladHq_AutoCastSpecialist.FlagFields.Length];
            for (int i = 0; i < arr.Length; i++) arr[i] = (flagMask & (1 << i)) != 0;
            VladHq_AutoCastSpecialist.ApplyFlags(arr);
        }

        private void CaptureFromCurrent()
        {
            initialized = true;
            var cur = VladHq_AutoCastSpecialist.ReadFlags();
            if (cur == null) return;
            int m = 0;
            for (int i = 0; i < cur.Length; i++) if (cur[i]) m |= (1 << i);
            flagMask = m;
        }

        public override void ExposeData()
        {
            if (VladHq_AutoCastSpecialist.FlagFields == null) return;
            if (Scribe.mode == LoadSaveMode.Saving && !initialized) CaptureFromCurrent();
            Scribe_Values.Look(ref initialized, "acs_init", false);
            Scribe_Values.Look(ref flagMask, "acs_mask", 0x3F);
            if (Scribe.mode == LoadSaveMode.PostLoadInit && MP.IsInMultiplayer)
            {
                if (!initialized) CaptureFromCurrent();
                ApplySessionValues();
            }
        }
    }

    // =========================================================================
    // #31. Psycasts² (astryl.psycasts) — Block live Window_BalanceEditor in MP
    // =========================================================================
    [MpCompatFor("astryl.psycasts")]
    internal class VladHq_PsycastsBalanceEditor
    {
        private static Type balanceWinT;

        public VladHq_PsycastsBalanceEditor(ModContentPack mod)
        {
            try
            {
                balanceWinT = AccessTools.TypeByName("PsycastSynergies.Window_BalanceEditor");
                var mAdd = AccessTools.DeclaredMethod(typeof(WindowStack), nameof(WindowStack.Add), new[] { typeof(Window) });
                if (balanceWinT != null && mAdd != null)
                {
                    MpCompat.harmony.Patch(mAdd, prefix: new HarmonyMethod(typeof(VladHq_PsycastsBalanceEditor), nameof(PreAddWindow)));
                    Log.Message("[MPCompat - Psycasts2] Blocked live Window_BalanceEditor during multiplayer.");
                }
            }
            catch (Exception ex) { Log.Error("[MPCompat - Psycasts2] BalanceEditor guard failed: " + ex); }
        }

        private static bool PreAddWindow(Window window)
        {
            if (!MP.IsInMultiplayer || window == null || !balanceWinT.IsInstanceOfType(window)) return true;
            Messages.Message("Psycasts Balance Editor is disabled during multiplayer sessions.", MessageTypeDefOf.RejectInput, historical: false);
            return false;
        }
    }

    // =========================================================================
    // #33. Vanilla Psycasts Expanded (vanillaexpanded.vpsycastse)
    //      - GenRadialCached.WealthAround tooltip-polluted cache
    // =========================================================================
    [MpCompatFor("vanillaexpanded.vpsycastse")]
    internal class VladHq_VpeRadialWealth
    {
        private const string Tag = "[MPCompat - VPE RadialWealth] ";
        private static FieldInfo fCache, fMedCache, fWealthCache;

        public VladHq_VpeRadialWealth(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("VanillaPsycastsExpanded.GenRadialCached");
                if (t == null) return;
                fCache = AccessTools.Field(t, "cache");
                fMedCache = AccessTools.Field(t, "meditationFocusCache");
                fWealthCache = AccessTools.Field(t, "wealthCache");
                var mWealth = AccessTools.DeclaredMethod(t, "WealthAround", new[] { typeof(IntVec3), typeof(Map), typeof(float), typeof(bool) });
                if (mWealth != null)
                {
                    MpCompat.harmony.Patch(mWealth, prefix: new HarmonyMethod(typeof(VladHq_VpeRadialWealth), nameof(PreWealthAround)) { priority = Priority.First });
                }
                Track2SMF.RegisterReset(ClearCaches);
                var mClear = AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
                if (mClear != null) MpCompat.harmony.Patch(mClear, postfix: new HarmonyMethod(typeof(VladHq_VpeRadialWealth), nameof(ClearCaches)));
                Log.Message($"{Tag}Patched GenRadialCached.WealthAround direct computation & cache reset.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void ClearCaches()
        {
            (fCache?.GetValue(null) as IDictionary)?.Clear();
            (fMedCache?.GetValue(null) as IDictionary)?.Clear();
            (fWealthCache?.GetValue(null) as IDictionary)?.Clear();
        }

        private static bool PreWealthAround(IntVec3 center, Map map, float radius, bool useCenter, ref float __result)
        {
            if (!MP.IsInMultiplayer) return true;
            float total = 0f;
            if (map != null)
            {
                foreach (var thing in GenRadial.RadialDistinctThingsAround(center, map, radius, useCenter))
                    if (thing != null && !thing.Destroyed)
                        total += thing.MarketValue * thing.stackCount;
            }
            __result = total;
            return false;
        }
    }

    // =========================================================================
    // Rarer #1. Apex Mechanoids (Mortis.ApexMechanoids)
    //           CompRemoteMechCasketAbilities & Building_MechCommandCasket.Finish
    // =========================================================================
    [MpCompatFor("Mortis.ApexMechanoids")]
    internal class VladHq_ApexRemoteCasket
    {
        private const string Tag = "[MPCompat - Apex RemoteCasket] ";
        private static Type compT, casketT;
        private static MethodInfo mStartConnect, mStartDisconnect, mStartRepair, mStartShield, mStartHack;
        private static MethodInfo mAddQued, mAddConnect, mAddDisconnect, mAddRepair, mAddShield, mAddOpen, mEndWithSound, mFinish;

        public VladHq_ApexRemoteCasket(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladHq_ApexRemoteCasket);
                int patched = 0;

                compT = AccessTools.TypeByName("ApexMechanoids.CompRemoteMechCasketAbilities");
                casketT = AccessTools.TypeByName("ApexMechanoids.Building_MechCommandCasket");

                if (compT != null)
                {
                    MP.RegisterSyncMethod(me, nameof(SyncTargetAction));
                    MP.RegisterSyncMethod(me, nameof(SyncAddQuedAction));
                    MP.RegisterSyncMethod(me, nameof(SyncEndActionWithSound)).CancelIfAnyArgNull();

                    mStartConnect = PatchTarget(h, me, "StartToConnect", nameof(PreStartConnect), ref patched);
                    mStartDisconnect = PatchTarget(h, me, "StartToDisconnect", nameof(PreStartDisconnect), ref patched);
                    mStartRepair = PatchTarget(h, me, "StartToRepair", nameof(PreStartRepair), ref patched);
                    mStartShield = PatchTarget(h, me, "StartToShield", nameof(PreStartShield), ref patched);
                    mStartHack = PatchTarget(h, me, "StartToHackStasisContainer", nameof(PreStartHack), ref patched);
                    mAddConnect = PatchTarget(h, me, "AddQuedActionConnect", nameof(PreAddConnect), ref patched);
                    mAddDisconnect = PatchTarget(h, me, "AddQuedActionDisconnect", nameof(PreAddDisconnect), ref patched);
                    mAddRepair = PatchTarget(h, me, "AddQuedActionRepair", nameof(PreAddRepair), ref patched);
                    mAddShield = PatchTarget(h, me, "AddQuedActionShield", nameof(PreAddShield), ref patched);
                    mAddOpen = PatchTarget(h, me, "AddQuedActionOpenStasisContainer", nameof(PreAddOpen), ref patched);

                    mAddQued = AccessTools.DeclaredMethod(compT, "AddQuedAction", new[] { typeof(LocalTargetInfo), typeof(int) });
                    if (mAddQued != null) { h.Patch(mAddQued, prefix: new HarmonyMethod(me, nameof(PreAddQued))); patched++; }

                    mEndWithSound = AccessTools.DeclaredMethod(compT, "EndActionWithSound", Type.EmptyTypes);
                    if (mEndWithSound != null) { h.Patch(mEndWithSound, prefix: new HarmonyMethod(me, nameof(PreEndWithSound))); patched++; }

                    var mForce = AccessTools.DeclaredMethod(compT, "ForceSetTargetPawn", new[] { typeof(Pawn), typeof(LocalTargetInfo).MakeByRefType() });
                    if (mForce != null) { h.Patch(mForce, prefix: new HarmonyMethod(me, nameof(PreForceSetTarget))); patched++; }
                }

                if (casketT != null)
                {
                    mFinish = AccessTools.DeclaredMethod(casketT, "Finish", Type.EmptyTypes);
                    if (mFinish != null)
                    {
                        MP.RegisterSyncMethod(me, nameof(SyncCasketFinish)).CancelIfAnyArgNull();
                        h.Patch(mFinish, prefix: new HarmonyMethod(me, nameof(PreCasketFinish)));
                        patched++;
                    }
                }

                Log.Message($"{Tag}Patched {patched} CompRemoteMechCasketAbilities/Finish UI sync hooks.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static MethodInfo PatchTarget(Harmony h, Type me, string methodName, string preName, ref int count)
        {
            var m = AccessTools.DeclaredMethod(compT, methodName, new[] { typeof(LocalTargetInfo) });
            if (m != null) { h.Patch(m, prefix: new HarmonyMethod(me, preName)); count++; }
            return m;
        }

        private static bool Route(ThingComp comp, LocalTargetInfo t, int op)
        {
            if (!Wave3aUtil.InMpUi()) return true;
            SyncTargetAction(comp, t, op);
            return false;
        }

        private static bool PreStartConnect(ThingComp __instance, LocalTargetInfo target) => Route(__instance, target, 0);
        private static bool PreStartDisconnect(ThingComp __instance, LocalTargetInfo target) => Route(__instance, target, 1);
        private static bool PreStartRepair(ThingComp __instance, LocalTargetInfo target) => Route(__instance, target, 2);
        private static bool PreStartShield(ThingComp __instance, LocalTargetInfo target) => Route(__instance, target, 3);
        private static bool PreStartHack(ThingComp __instance, LocalTargetInfo target) => Route(__instance, target, 4);
        private static bool PreAddConnect(ThingComp __instance, LocalTargetInfo curLocalTargetInfo) => Route(__instance, curLocalTargetInfo, 5);
        private static bool PreAddDisconnect(ThingComp __instance, LocalTargetInfo curLocalTargetInfo) => Route(__instance, curLocalTargetInfo, 6);
        private static bool PreAddRepair(ThingComp __instance, LocalTargetInfo curLocalTargetInfo) => Route(__instance, curLocalTargetInfo, 7);
        private static bool PreAddShield(ThingComp __instance, LocalTargetInfo curLocalTargetInfo) => Route(__instance, curLocalTargetInfo, 8);
        private static bool PreAddOpen(ThingComp __instance, LocalTargetInfo curLocalTargetInfo) => Route(__instance, curLocalTargetInfo, 9);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncTargetAction(ThingComp comp, LocalTargetInfo target, int op)
        {
            if (comp == null || comp.parent == null || comp.parent.Destroyed || !compT.IsInstanceOfType(comp)) return;
            MethodInfo m = op switch
            {
                0 => mStartConnect, 1 => mStartDisconnect, 2 => mStartRepair, 3 => mStartShield, 4 => mStartHack,
                5 => mAddConnect, 6 => mAddDisconnect, 7 => mAddRepair, 8 => mAddShield, 9 => mAddOpen,
                _ => null
            };
            m?.Invoke(comp, new object[] { target });
        }

        private static bool PreAddQued(ThingComp __instance, LocalTargetInfo curLocalTargetInfo, int action)
        {
            if (!Wave3aUtil.InMpUi()) return true;
            SyncAddQuedAction(__instance, curLocalTargetInfo, action);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncAddQuedAction(ThingComp comp, LocalTargetInfo target, int action)
        {
            if (comp == null || comp.parent == null || comp.parent.Destroyed || !compT.IsInstanceOfType(comp)) return;
            mAddQued?.Invoke(comp, new object[] { target, action });
        }

        private static bool PreEndWithSound(ThingComp __instance)
        {
            if (!Wave3aUtil.InMpUi()) return true;
            SyncEndActionWithSound(__instance);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncEndActionWithSound(ThingComp comp)
        {
            if (comp == null || comp.parent == null || comp.parent.Destroyed || !compT.IsInstanceOfType(comp)) return;
            mEndWithSound?.Invoke(comp, null);
        }

        private static bool PreForceSetTarget(Pawn __0, ref LocalTargetInfo __1)
        {
            if (!Wave3aUtil.InMpUi()) return true;
            __1 = __0 != null ? new LocalTargetInfo(__0) : LocalTargetInfo.Invalid;
            return false;
        }

        private static bool PreCasketFinish(Thing __instance)
        {
            if (!Wave3aUtil.InMpUi()) return true;
            SyncCasketFinish(__instance);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncCasketFinish(Thing casket)
        {
            if (casket == null || casket.Destroyed || !casketT.IsInstanceOfType(casket)) return;
            mFinish?.Invoke(casket, null);
        }
    }

    // =========================================================================
    // Rarer #2. GlitterNet (K.GlitterNet) — CompGlitterNetIntegrator & PowerIntegrator
    // =========================================================================
    [MpCompatFor("K.GlitterNet")]
    internal class VladHq_GlitterNet
    {
        public VladHq_GlitterNet(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                if (AccessTools.TypeByName("GlitterNet.CompGlitterNetIntegrator") != null)
                {
                    MpCompat.RegisterLambdaMethod("GlitterNet.CompGlitterNetIntegrator", "CompGetGizmosExtra", 0);
                    patched++;
                }
                if (AccessTools.TypeByName("GlitterNet.CompGlitterNetPowerIntegrator") != null)
                {
                    MpCompat.RegisterLambdaMethod("GlitterNet.CompGlitterNetPowerIntegrator", "CompGetGizmosExtra", 0);
                    patched++;
                }
                Log.Message($"[MPCompat - GlitterNet] Synced {patched} integrator CompGetGizmosExtra(0) hooks.");
            }
            catch (Exception ex) { Log.Error("[MPCompat - GlitterNet] Init failed: " + ex); }
        }
    }

    // =========================================================================
    // Rarer #3. MyDogsHouse (drilledhead.MyDogsHouse) — CompHumanlikeToggle.SwitchNow
    // =========================================================================
    [MpCompatFor("drilledhead.MyDogsHouse")]
    internal class VladHq_MyDogsHouse
    {
        public VladHq_MyDogsHouse(ModContentPack mod)
        {
            try
            {
                var t = AccessTools.TypeByName("DrilledHead.MyDogsHouse.CompHumanlikeToggle");
                var m = t == null ? null : AccessTools.DeclaredMethod(t, "SwitchNow", Type.EmptyTypes);
                if (m != null)
                {
                    MP.RegisterSyncMethod(m);
                    Log.Message("[MPCompat - MyDogsHouse] Synced CompHumanlikeToggle.SwitchNow.");
                }
            }
            catch (Exception ex) { Log.Error("[MPCompat - MyDogsHouse] Init failed: " + ex); }
        }
    }

    // =========================================================================
    // Rarer #4. VFE - Spacer Module (VanillaExpanded.VFESpacer) — CompRepairStored
    // =========================================================================
    [MpCompatFor("VanillaExpanded.VFESpacer")]
    internal class VladHq_VfeSpacerRepair
    {
        public VladHq_VfeSpacerRepair(ModContentPack mod)
        {
            try
            {
                if (AccessTools.TypeByName("MFSpacer.CompRepairStored") != null)
                {
                    MpCompat.RegisterLambdaMethod("MFSpacer.CompRepairStored", "CompGetGizmosExtra", 1);
                    Log.Message("[MPCompat - VFESpacer] Synced CompRepairStored.CompGetGizmosExtra (1).");
                }
            }
            catch (Exception ex) { Log.Error("[MPCompat - VFESpacer] Init failed: " + ex); }
        }
    }

    // =========================================================================
    // Rarer #6. Holograms And Projectors (Vesper.HologramsAndProjectors)
    // =========================================================================
    [MpCompatFor("Vesper.HologramsAndProjectors")]
    internal class VladHq_HologramsProjector
    {
        public VladHq_HologramsProjector(ModContentPack mod)
        {
            try
            {
                if (AccessTools.TypeByName("HologramsAndProjectors.CompProjectorPawnEffects") != null)
                {
                    MpCompat.RegisterLambdaMethod("HologramsAndProjectors.CompProjectorPawnEffects", "CompGetGizmosExtra", 0);
                    Log.Message("[MPCompat - HologramsAndProjectors] Synced CompProjectorPawnEffects.CompGetGizmosExtra (0).");
                }
            }
            catch (Exception ex) { Log.Error("[MPCompat - HologramsAndProjectors] Init failed: " + ex); }
        }
    }

    // =========================================================================
    // Rarer #7. Hospital (Adamas.Hospital) — Dialog_MapSettings.PostClose friendly care
    // =========================================================================
    [MpCompatFor("Adamas.Hospital")]
    internal class VladHq_HospitalCare
    {
        public VladHq_HospitalCare(ModContentPack mod)
        {
            try
            {
                var dlgT = AccessTools.TypeByName("Hospital.MainTab.Dialog_MapSettings");
                var mPostClose = dlgT == null ? null : AccessTools.DeclaredMethod(dlgT, "PostClose", Type.EmptyTypes);
                if (mPostClose != null)
                {
                    var me = typeof(VladHq_HospitalCare);
                    MP.RegisterSyncMethod(me, nameof(SyncSetFriendlyCare));
                    MpCompat.harmony.Patch(mPostClose, prefix: new HarmonyMethod(me, nameof(PrePostClose)) { priority = Priority.First });
                    Log.Message("[MPCompat - Hospital] Synced Dialog_MapSettings.PostClose defaultCareForFriendlyFaction.");
                }
            }
            catch (Exception ex) { Log.Error("[MPCompat - Hospital] Init failed: " + ex); }
        }

        private static bool PrePostClose()
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            if (Find.PlaySettings != null)
                SyncSetFriendlyCare((int)Find.PlaySettings.defaultCareForNeutralFaction);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncSetFriendlyCare(int careVal)
        {
            if (Find.PlaySettings != null)
                Find.PlaySettings.defaultCareForFriendlyFaction = (MedicalCareCategory)careVal;
        }
    }

    // =========================================================================
    // Rarer #8. Victor Veto (ferny.VictorVeto) — Dialog_VictorVeto sync
    //           Persisted across MP join-point reloads + target Map faction context + owner guard
    // =========================================================================
    [MpCompatFor("ferny.VictorVeto")]
    internal class VladHq_VictorVeto
    {
        private const string Tag = "[MPCompat - VictorVeto] ";
        private static Type dlgT;
        private static FieldInfo fFi, fIsRevenge, fPassed, fExecuting;
        private static MethodInfo mCanEverFire, mCanActuallyFire;
        private static ConstructorInfo ctorDlg;
        private static readonly Dictionary<int, Window> OpenWindowsById = new();
        private static readonly Dictionary<Window, int> IdByWindow = new();
        private static bool restoringDialog;

        public VladHq_VictorVeto(ModContentPack mod)
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(VladHq_VictorVeto);
                dlgT = AccessTools.TypeByName("VictorVeto.Dialog_VictorVeto");
                var stateT = AccessTools.TypeByName("VictorVeto.State");
                var raidUtilT = AccessTools.TypeByName("VictorVeto.RaidExecutionUtility");
                var viabUtilT = AccessTools.TypeByName("VictorVeto.EventViabilityUtility");
                if (dlgT == null || stateT == null || raidUtilT == null || viabUtilT == null) return;

                fFi = AccessTools.Field(dlgT, "fi");
                fIsRevenge = AccessTools.Field(dlgT, "isRevenge");
                fPassed = AccessTools.Field(stateT, "passedEvents");
                fExecuting = AccessTools.Field(stateT, "executingEvents");
                mCanEverFire = AccessTools.DeclaredMethod(raidUtilT, "CanEverFire", new[] { typeof(FiringIncident) });
                mCanActuallyFire = AccessTools.DeclaredMethod(viabUtilT, "CanActuallyFire", new[] { typeof(FiringIncident) });
                ctorDlg = dlgT.GetConstructor(new[] { typeof(FiringIncident), typeof(bool) });
                var mDoWin = AccessTools.DeclaredMethod(dlgT, "DoWindowContents", new[] { typeof(Rect) });
                if (fFi == null || fPassed == null || fExecuting == null || mCanEverFire == null || mCanActuallyFire == null || ctorDlg == null || mDoWin == null) return;

                MP.RegisterSyncMethod(me, nameof(SyncVictorVetoChoice));
                h.Patch(ctorDlg, postfix: new HarmonyMethod(me, nameof(PostCtor)));
                h.Patch(mDoWin, transpiler: new HarmonyMethod(me, nameof(TranspileDoWindowContents)));
                var mClear = AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
                if (mClear != null) h.Patch(mClear, postfix: new HarmonyMethod(me, nameof(ClearOpenWindows)));
                var mStateClear = AccessTools.DeclaredMethod(stateT, "Clear", Type.EmptyTypes);
                if (mStateClear != null) h.Patch(mStateClear, postfix: new HarmonyMethod(me, nameof(ClearOpenWindows)));

                Log.Message($"{Tag}Patched Dialog_VictorVeto synchronized Pass / Go On handling with reload persistence.");
            }
            catch (Exception ex) { Log.Error($"{Tag}Init failed: {ex}"); }
        }

        private static void ClearOpenWindows()
        {
            OpenWindowsById.Clear();
            IdByWindow.Clear();
        }

        private static void PostCtor(Window __instance)
        {
            if (!MP.IsInMultiplayer || MP.InInterface || restoringDialog || __instance == null) return;
            var pend = Current.Game?.GetComponent<GameComponent_VladHqPending>();
            if (pend == null) return;
            var fi = fFi.GetValue(__instance) as FiringIncident;
            bool isRev = fIsRevenge != null && (bool)fIsRevenge.GetValue(__instance);
            int id = pend.AddPendingVictorVeto(fi, isRev);
            OpenWindowsById[id] = __instance;
            IdByWindow[__instance] = id;
        }

        internal static void ReopenPendingDialog(PendingVictorVetoEntry entry)
        {
            if (entry?.fi == null || ctorDlg == null || OpenWindowsById.ContainsKey(entry.id)) return;
            restoringDialog = true;
            try
            {
                if (ctorDlg.Invoke(new object[] { entry.fi, entry.isRevenge }) is Window win)
                {
                    OpenWindowsById[entry.id] = win;
                    IdByWindow[win] = entry.id;
                    Find.WindowStack?.Add(win);
                }
            }
            finally { restoringDialog = false; }
        }

        private static IEnumerable<CodeInstruction> TranspileDoWindowContents(IEnumerable<CodeInstruction> instructions)
        {
            var helper = AccessTools.Method(typeof(VladHq_VictorVeto), nameof(InterceptVetoButton));
            int buttonIdx = 0;
            foreach (var ci in instructions)
            {
                yield return ci;
                if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) &&
                    ci.operand is MethodInfo mi && mi.DeclaringType == typeof(Widgets) && mi.Name == nameof(Widgets.ButtonText))
                {
                    bool isAccept = buttonIdx > 0;
                    buttonIdx++;
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    yield return new CodeInstruction(isAccept ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                    yield return new CodeInstruction(OpCodes.Call, helper);
                }
            }
        }

        private static bool InterceptVetoButton(bool clicked, Window dlg, bool accept)
        {
            if (!clicked || !MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return clicked;
            var fi = fFi.GetValue(dlg) as FiringIncident;
            var targetMap = fi?.parms?.target as Map;
            if (targetMap != null && SpiderWorldUtil.IsRealPlayer(targetMap.ParentFaction) && targetMap.ParentFaction != MP.RealPlayerFaction)
            {
                Messages.Message("Only the target colony's owner can answer this Victor Veto prompt.", MessageTypeDefOf.RejectInput, historical: false);
                return false;
            }
            if (IdByWindow.TryGetValue(dlg, out int id))
                SyncVictorVetoChoice(id, accept, targetMap);
            dlg.Close();
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncVictorVetoChoice(int dialogId, bool accept, Map targetMap)
        {
            if (OpenWindowsById.TryGetValue(dialogId, out var openDlg))
            {
                OpenWindowsById.Remove(dialogId);
                IdByWindow.Remove(openDlg);
                Find.WindowStack?.TryRemove(openDlg, doCloseSound: false);
            }

            var pend = Current.Game?.GetComponent<GameComponent_VladHqPending>();
            var entry = pend?.ConsumePendingVictorVeto(dialogId);
            var fi = entry?.fi ?? (openDlg != null ? fFi.GetValue(openDlg) as FiringIncident : null);
            if (fi == null) return;

            var map = targetMap ?? (fi.parms?.target as Map);
            if (map != null && SpiderWorldUtil.IsRealPlayer(map.ParentFaction) && map.ParentFaction != Faction.OfPlayer)
                return;

            bool pushed = map != null && SpiderWorldUtil.TryPush(map, map.ParentFaction);
            try
            {
                if (accept)
                {
                    if ((bool)mCanActuallyFire.Invoke(null, new object[] { fi }))
                    {
                        (fExecuting.GetValue(null) as HashSet<FiringIncident>)?.Add(fi);
                        Find.Storyteller?.TryFire(fi);
                    }
                }
                else
                {
                    if ((bool)mCanEverFire.Invoke(null, new object[] { fi }))
                        (fPassed.GetValue(null) as List<FiringIncident>)?.Add(fi);
                }
            }
            finally { SpiderWorldUtil.PopIf(map, pushed); }
        }
    }

    // =========================================================================
    // Reload-persistent state for pending MP modal dialogs (SelectAttachedMechanoid, VictorVeto)
    // =========================================================================
    public class PendingStartingMechEntry : IExposable
    {
        public Pawn mechanitor;
        public QuestScriptDef questDef;
        public int discoveredState = -1;

        public void ExposeData()
        {
            Scribe_References.Look(ref mechanitor, "mechanitor");
            Scribe_Defs.Look(ref questDef, "questDef");
            Scribe_Values.Look(ref discoveredState, "discoveredState", -1);
        }
    }

    public class PendingVictorVetoEntry : IExposable
    {
        public int id;
        public FiringIncident fi;
        public bool isRevenge;

        public void ExposeData()
        {
            Scribe_Values.Look(ref id, "id", 0);
            Scribe_Deep.Look(ref fi, "fi");
            Scribe_Values.Look(ref isRevenge, "isRevenge", false);
        }
    }

    public class PendingAscensionEntry : IExposable
    {
        public Pawn pawn;
        public Map map;
        public bool isWorldPawn;

        public void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.Saving)
                isWorldPawn = pawn != null && Find.WorldPawns != null && Find.WorldPawns.Contains(pawn);
            Scribe_Values.Look(ref isWorldPawn, "isWorldPawn", false);
            if (isWorldPawn)
                Scribe_References.Look(ref pawn, "pawnRef");
            else
                Scribe_Deep.Look(ref pawn, "pawnDeep");
            Scribe_References.Look(ref map, "map");
        }
    }

    public class GameComponent_VladHqPending : GameComponent
    {
        private int nextVictorId = 1;
        private List<PendingStartingMechEntry> pendingMechs = new();
        private List<PendingVictorVetoEntry> pendingVetos = new();
        private List<PendingAscensionEntry> pendingAscensions = new();

        public GameComponent_VladHqPending(Game game) { }

        public void AddPendingMech(Pawn mechanitor, QuestScriptDef questDef, int discoveredState)
        {
            pendingMechs ??= new List<PendingStartingMechEntry>();
            for (int i = 0; i < pendingMechs.Count; i++)
                if (pendingMechs[i]?.mechanitor == mechanitor) return;
            pendingMechs.Add(new PendingStartingMechEntry { mechanitor = mechanitor, questDef = questDef, discoveredState = discoveredState });
        }

        public bool ConsumePendingMech(int mechanitorThingId)
        {
            if (pendingMechs == null) return false;
            for (int i = 0; i < pendingMechs.Count; i++)
            {
                if (pendingMechs[i]?.mechanitor != null && pendingMechs[i].mechanitor.thingIDNumber == mechanitorThingId)
                {
                    pendingMechs.RemoveAt(i);
                    return true;
                }
            }
            return false;
        }

        public int AddPendingVictorVeto(FiringIncident fi, bool isRevenge)
        {
            pendingVetos ??= new List<PendingVictorVetoEntry>();
            int id = nextVictorId++;
            pendingVetos.Add(new PendingVictorVetoEntry { id = id, fi = fi, isRevenge = isRevenge });
            return id;
        }

        public PendingVictorVetoEntry ConsumePendingVictorVeto(int id)
        {
            if (pendingVetos == null) return null;
            for (int i = 0; i < pendingVetos.Count; i++)
            {
                if (pendingVetos[i]?.id == id)
                {
                    var e = pendingVetos[i];
                    pendingVetos.RemoveAt(i);
                    return e;
                }
            }
            return null;
        }

        public void AddPendingAscension(Pawn pawn, Map map)
        {
            if (pawn == null || map == null) return;
            pendingAscensions ??= new List<PendingAscensionEntry>();
            for (int i = 0; i < pendingAscensions.Count; i++)
                if (pendingAscensions[i]?.pawn == pawn) return;
            pendingAscensions.Add(new PendingAscensionEntry { pawn = pawn, map = map });
        }

        public PendingAscensionEntry ConsumePendingAscension(int pawnId)
        {
            if (pendingAscensions == null) return null;
            for (int i = 0; i < pendingAscensions.Count; i++)
            {
                if (pendingAscensions[i]?.pawn != null && pendingAscensions[i].pawn.thingIDNumber == pawnId)
                {
                    var e = pendingAscensions[i];
                    pendingAscensions.RemoveAt(i);
                    return e;
                }
            }
            return null;
        }

        public override void FinalizeInit()
        {
            base.FinalizeInit();
            if (!MP.IsInMultiplayer) return;
            if (pendingMechs != null)
            {
                for (int i = 0; i < pendingMechs.Count; i++)
                    VladHq_SelectAttachedMechanoid.ReopenPendingDialog(pendingMechs[i]);
            }
            if (pendingVetos != null)
            {
                for (int i = 0; i < pendingVetos.Count; i++)
                    VladHq_VictorVeto.ReopenPendingDialog(pendingVetos[i]);
            }
            if (pendingAscensions != null)
            {
                for (int i = 0; i < pendingAscensions.Count; i++)
                    VladHq_VpePyromancer.ReopenPendingTargeting(pendingAscensions[i]);
            }
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Scribe_Values.Look(ref nextVictorId, "vhq_nextVictorId", 1);
            Scribe_Collections.Look(ref pendingMechs, "vhq_pendingMechs", LookMode.Deep);
            Scribe_Collections.Look(ref pendingVetos, "vhq_pendingVetos", LookMode.Deep);
            Scribe_Collections.Look(ref pendingAscensions, "vhq_pendingAscensions", LookMode.Deep);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                pendingMechs ??= new List<PendingStartingMechEntry>();
                pendingVetos ??= new List<PendingVictorVetoEntry>();
                pendingAscensions ??= new List<PendingAscensionEntry>();
            }
        }
    }
}
