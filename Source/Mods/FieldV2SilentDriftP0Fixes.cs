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
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.AI.Group;
using Verse.Sound;

namespace Multiplayer.Compat
{
    // =========================================================================
    // Field v2 Wave B2 — Class 1 Silent-Drift P0 & High-Value P1 Fixes
    // Covers 26 verified mod groups across Class 1 batches 1A-1D (+ CE P0-13).
    // Strictly isolated to MP.IsInMultiplayer (single-player no-op).
    // =========================================================================
    public static class FieldV2SilentDriftUtil
    {
        internal const string Tag = "[MPCompat - FieldV2SilentDrift] ";

        internal static readonly MethodInfo MThingDrawPos =
            AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.DrawPos));
        internal static readonly MethodInfo MThingFaction =
            AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Faction));
        internal static readonly MethodInfo MOfPlayer =
            AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
        internal static readonly MethodInfo MDeterministicDrawPos =
            AccessTools.Method(typeof(FieldV2SilentDriftUtil), nameof(DeterministicDrawPos), new[] { typeof(Thing) });
        internal static readonly MethodInfo MIsRealPlayerOrOfPlayer =
            AccessTools.Method(typeof(FieldV2SilentDriftUtil), nameof(IsRealPlayerOrOfPlayer), new[] { typeof(Faction) });
        internal static readonly MethodInfo MResolveThingFaction =
            AccessTools.Method(typeof(FieldV2SilentDriftUtil), nameof(ResolveThingFaction), new[] { typeof(Thing) });
        internal static readonly MethodInfo MResolvePawnRealPlayerFaction =
            AccessTools.Method(typeof(FieldV2SilentDriftUtil), nameof(ResolvePawnRealPlayerFaction), new[] { typeof(Pawn) });

        private static FieldInfo fUseLocalIdsOverride;
        private static bool localIdsLookedUp;

        internal static void PushLocalIds(out bool prev, out bool active)
        {
            prev = false;
            active = false;
            if (!MP.IsInMultiplayer)
                return;
            if (!localIdsLookedUp)
            {
                localIdsLookedUp = true;
                fUseLocalIdsOverride = AccessTools.Field("Multiplayer.Client.Patches.UniqueIdsPatch:useLocalIdsOverride");
                if (fUseLocalIdsOverride == null)
                    Log.Warning(Tag + "UniqueIdsPatch.useLocalIdsOverride not found; local ID isolation inactive.");
            }
            if (fUseLocalIdsOverride == null)
                return;
            prev = (bool)fUseLocalIdsOverride.GetValue(null);
            fUseLocalIdsOverride.SetValue(null, true);
            active = true;
        }

        internal static void PopLocalIds(bool prev, bool active)
        {
            if (active && fUseLocalIdsOverride != null)
                fUseLocalIdsOverride.SetValue(null, prev);
        }

        public static Vector3 DeterministicDrawPos(Thing t)
        {
            if (t == null)
                return Vector3.zero;
            return MP.IsInMultiplayer ? t.Position.ToVector3Shifted() : t.DrawPos;
        }

        public static bool IsRealPlayerOrOfPlayer(Faction f)
        {
            if (!MP.IsInMultiplayer)
                return f == Faction.OfPlayer;
            return FieldV2NewModsUtil.IsRealPlayer(f);
        }

        public static Faction ResolveThingFaction(Thing t)
        {
            if (!MP.IsInMultiplayer)
                return Faction.OfPlayer;
            if (t != null && FieldV2NewModsUtil.IsRealPlayer(t.Faction))
                return t.Faction;
            if (t?.Map != null && FieldV2NewModsUtil.IsRealPlayer(t.Map.ParentFaction))
                return t.Map.ParentFaction;
            return FullCust3.LowestRealPlayer() ?? Faction.OfPlayer;
        }

        public static Faction ResolvePawnRealPlayerFaction(Pawn p)
        {
            if (!MP.IsInMultiplayer)
                return Faction.OfPlayer;
            if (p != null && FieldV2NewModsUtil.IsRealPlayer(p.Faction))
                return p.Faction;
            return FullCust3.LowestRealPlayer() ?? Faction.OfPlayer;
        }

        internal static IEnumerable<CodeInstruction> ReplaceDrawPos(IEnumerable<CodeInstruction> instructions, string label)
        {
            int count = 0;
            foreach (var ci in instructions)
            {
                if (MThingDrawPos != null && ci.Calls(MThingDrawPos))
                {
                    count++;
                    yield return new CodeInstruction(OpCodes.Call, MDeterministicDrawPos) { labels = ci.labels, blocks = ci.blocks };
                }
                else
                {
                    yield return ci;
                }
            }
            if (count == 0)
                Log.Warning($"{Tag}{label}: transpiler matched 0 get_DrawPos calls.");
        }

        internal static int RewriteAfterThingFactionComparisons(List<CodeInstruction> list)
        {
            if (MOfPlayer == null || MThingFaction == null || MIsRealPlayerOrOfPlayer == null)
                return 0;
            int count = 0;
            for (int i = 1; i < list.Count - 1; i++)
            {
                if (!list[i].Calls(MOfPlayer) || !list[i - 1].Calls(MThingFaction))
                    continue;
                var next = list[i + 1];
                if (next.opcode == OpCodes.Ceq)
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = MIsRealPlayerOrOfPlayer;
                    next.opcode = OpCodes.Nop;
                    next.operand = null;
                    count++;
                }
                else if (next.opcode == OpCodes.Beq || next.opcode == OpCodes.Beq_S)
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = MIsRealPlayerOrOfPlayer;
                    next.opcode = next.opcode == OpCodes.Beq ? OpCodes.Brtrue : OpCodes.Brtrue_S;
                    count++;
                }
                else if (next.opcode == OpCodes.Bne_Un || next.opcode == OpCodes.Bne_Un_S)
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = MIsRealPlayerOrOfPlayer;
                    next.opcode = next.opcode == OpCodes.Bne_Un ? OpCodes.Brfalse : OpCodes.Brfalse_S;
                    count++;
                }
            }
            return count;
        }

        internal static IEnumerable<CodeInstruction> ReplaceAfterThingFaction(IEnumerable<CodeInstruction> instructions, string label)
        {
            var list = new List<CodeInstruction>(instructions);
            int count = RewriteAfterThingFactionComparisons(list);
            if (count == 0)
                Log.Warning($"{Tag}{label}: transpiler matched 0 Thing.get_Faction + Faction.get_OfPlayer comparison patterns.");
            return list;
        }

        internal static IEnumerable<CodeInstruction> ReplaceOfPlayerWithThisThingFaction(IEnumerable<CodeInstruction> instructions, string label)
        {
            int count = 0;
            foreach (var ci in instructions)
            {
                if (MOfPlayer != null && ci.Calls(MOfPlayer))
                {
                    count++;
                    var ld0 = new CodeInstruction(OpCodes.Ldarg_0) { labels = ci.labels, blocks = ci.blocks };
                    yield return ld0;
                    yield return new CodeInstruction(OpCodes.Call, MResolveThingFaction);
                }
                else
                {
                    yield return ci;
                }
            }
            if (count == 0)
                Log.Warning($"{Tag}{label}: transpiler matched 0 Faction.get_OfPlayer calls.");
        }

        internal static void ScribeInt(object inst, FieldInfo field, string tag, int defVal = 0)
        {
            if (inst == null || field == null)
                return;
            int v = Scribe.mode == LoadSaveMode.Saving ? (int)field.GetValue(inst) : defVal;
            Scribe_Values.Look(ref v, tag, defVal);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                field.SetValue(inst, v);
        }

        internal static void ScribeBool(object inst, FieldInfo field, string tag, bool defVal = false)
        {
            if (inst == null || field == null)
                return;
            bool v = Scribe.mode == LoadSaveMode.Saving ? (bool)field.GetValue(inst) : defVal;
            Scribe_Values.Look(ref v, tag, defVal);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                field.SetValue(inst, v);
        }

        internal static void ScribeFloat(object inst, FieldInfo field, string tag, float defVal = 0f)
        {
            if (inst == null || field == null)
                return;
            float v = Scribe.mode == LoadSaveMode.Saving ? (float)field.GetValue(inst) : defVal;
            Scribe_Values.Look(ref v, tag, defVal);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                field.SetValue(inst, v);
        }

        internal static void ScribeVector3(object inst, FieldInfo field, string tag)
        {
            if (inst == null || field == null)
                return;
            Vector3 v = Scribe.mode == LoadSaveMode.Saving ? (Vector3)field.GetValue(inst) : Vector3.zero;
            Scribe_Values.Look(ref v, tag, Vector3.zero);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                field.SetValue(inst, v);
        }

        internal static void ScribeIntVec3(object inst, FieldInfo field, string tag, IntVec3 defVal)
        {
            if (inst == null || field == null)
                return;
            IntVec3 v = Scribe.mode == LoadSaveMode.Saving ? (IntVec3)field.GetValue(inst) : defVal;
            Scribe_Values.Look(ref v, tag, defVal);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
                field.SetValue(inst, v);
        }

        internal static void ScribeIntVec3HashSet(object inst, FieldInfo field, string tag)
        {
            if (inst == null || field == null)
                return;
            var set = field.GetValue(inst) as HashSet<IntVec3>;
            if (Scribe.mode == LoadSaveMode.Saving || Scribe.mode == LoadSaveMode.LoadingVars)
            {
                Scribe_Collections.Look(ref set, tag, LookMode.Value);
                if (Scribe.mode == LoadSaveMode.LoadingVars)
                    field.SetValue(inst, set ?? new HashSet<IntVec3>());
            }
            else if (Scribe.mode == LoadSaveMode.PostLoadInit && set == null)
            {
                field.SetValue(inst, new HashSet<IntVec3>());
            }
        }

        internal static void ScribeIncineratorSprayRef(object inst, FieldInfo field, string tag)
        {
            if (inst == null || field == null)
                return;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                var spray = field.GetValue(inst) as IncineratorSpray;
                Scribe_References.Look(ref spray, tag);
            }
            else if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                IncineratorSpray tmp = null;
                Scribe_References.Look(ref tmp, tag);
            }
            else if (Scribe.mode == LoadSaveMode.ResolvingCrossRefs)
            {
                IncineratorSpray tmp = null;
                Scribe_References.Look(ref tmp, tag);
                field.SetValue(inst, tmp);
            }
        }

        internal static void RebuildPathCellsFromPath(object inst, FieldInfo fPath, FieldInfo fPathCells)
        {
            if (inst == null || fPath == null || fPathCells == null)
                return;
            var path = fPath.GetValue(inst) as List<Vector3>;
            var cells = fPathCells.GetValue(inst) as HashSet<IntVec3>;
            if (cells == null)
            {
                cells = new HashSet<IntVec3>();
                fPathCells.SetValue(inst, cells);
            }
            cells.Clear();
            if (path == null)
                return;
            for (int i = 0; i < path.Count; i++)
                cells.Add(path[i].ToIntVec3());
        }
    }

    // =========================================================================
    // 1. ceteam.combatextended — WorkGiver_ModifyWeapon.ShouldSkip UI/forced
    //    throttle pollution + CompSuppressable 30-tick mood/breakThreshold bypass
    // =========================================================================
    [MpCompatFor("ceteam.combatextended")]
    public class FieldV2SilentDriftCE
    {
        private static FieldInfo fThrottleByPawn;

        private struct ThrottleSnapshot
        {
            public bool Active;
            public int PawnId;
            public bool HadPrev;
            public int PrevTick;
        }

        public FieldV2SilentDriftCE(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2SilentDriftCE);
                int patched = 0;

                var wgType = AccessTools.TypeByName("CombatExtended.WorkGiver_ModifyWeapon");
                if (wgType != null)
                {
                    fThrottleByPawn = AccessTools.DeclaredField(wgType, "_throttleByPawn");
                    var mShouldSkip = AccessTools.DeclaredMethod(wgType, "ShouldSkip", new[] { typeof(Pawn), typeof(bool) });
                    if (fThrottleByPawn != null && Track2SMF.Patch(mShouldSkip, me,
                        prefix: nameof(PreModifyWeaponShouldSkip),
                        finalizer: nameof(FinModifyWeaponShouldSkip),
                        prefixPriority: Priority.First,
                        label: "CE WorkGiver_ModifyWeapon.ShouldSkip throttle guard"))
                    {
                        patched++;
                    }
                }

                var csType = AccessTools.TypeByName("CombatExtended.CompSuppressable");
                if (csType != null)
                {
                    var mBreak = AccessTools.DeclaredMethod(csType, "BreakThresholdMajorCached", new[] { typeof(Pawn) });
                    var mMood = AccessTools.DeclaredMethod(csType, "CurrentMoodCached", new[] { typeof(Pawn) });
                    if (Track2SMF.Patch(mBreak, me, prefix: nameof(PreBreakThresholdMajorCached), prefixPriority: Priority.First,
                        label: "CE CompSuppressable.BreakThresholdMajorCached bypass"))
                        patched++;
                    if (Track2SMF.Patch(mMood, me, prefix: nameof(PreCurrentMoodCached), prefixPriority: Priority.First,
                        label: "CE CompSuppressable.CurrentMoodCached bypass"))
                        patched++;
                }

                Log.Message($"{FieldV2SilentDriftUtil.Tag}ceteam.combatextended: patched {patched}/3 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "ceteam.combatextended init failed: " + ex);
            }
        }

        private static void PreModifyWeaponShouldSkip(Pawn pawn, bool forced, out ThrottleSnapshot __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || pawn == null || fThrottleByPawn == null)
                return;
            if (!MP.InInterface && !forced)
                return;
            if (fThrottleByPawn.GetValue(null) is not Dictionary<int, int> dict)
                return;
            int id = pawn.thingIDNumber;
            __state.Active = true;
            __state.PawnId = id;
            __state.HadPrev = dict.TryGetValue(id, out __state.PrevTick);
            if (forced)
                dict.Remove(id);
        }

        private static Exception FinModifyWeaponShouldSkip(ThrottleSnapshot __state, Exception __exception)
        {
            if (__state.Active && fThrottleByPawn?.GetValue(null) is Dictionary<int, int> dict)
            {
                if (__state.HadPrev)
                    dict[__state.PawnId] = __state.PrevTick;
                else
                    dict.Remove(__state.PawnId);
            }
            return __exception;
        }

        private static bool PreBreakThresholdMajorCached(Pawn pawn, ref float __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            __result = (pawn?.mindState?.mentalBreaker?.BreakThresholdMajor).GetValueOrDefault();
            return false;
        }

        private static bool PreCurrentMoodCached(Pawn pawn, ref float __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            __result = pawn?.needs?.mood?.CurLevel ?? 0.5f;
            return false;
        }
    }

    // =========================================================================
    // 2. emitbreaker.mim.wh40k.core — Verb_ShootLasBeam.DrawHighlight Rand +
    //    VehicleFootprintGoals reset on load and MP save
    // =========================================================================
    [MpCompatFor("emitbreaker.mim.wh40k.core")]
    public class FieldV2SilentDriftMimCore
    {
        private static FieldInfo fGivenUp;
        private static FieldInfo fLastUntil;

        public FieldV2SilentDriftMimCore(ModContentPack mod)
        {
            try
            {
                int patched = 0;

                var mDraw = AccessTools.DeclaredMethod("MIM40kFactions.Verb_ShootLasBeam:DrawHighlight", new[] { typeof(LocalTargetInfo) });
                if (Track2SMF.PatchPushPopRandMp(mDraw, "MIM Verb_ShootLasBeam.DrawHighlight"))
                    patched++;

                var vfgType = AccessTools.TypeByName("MIM40kFactions.VehiclePawn.VehicleFootprintGoals");
                if (vfgType != null)
                {
                    fGivenUp = AccessTools.DeclaredField(vfgType, "givenUp");
                    fLastUntil = AccessTools.DeclaredField(vfgType, "lastUntil");
                    if (fGivenUp != null || fLastUntil != null)
                    {
                        Track2SMF.RegisterReset(ResetVehicleFootprintGoals);
                        patched++;
                    }
                }

                Log.Message($"{FieldV2SilentDriftUtil.Tag}emitbreaker.mim.wh40k.core: patched {patched}/2 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "emitbreaker.mim.wh40k.core init failed: " + ex);
            }
        }

        private static void ResetVehicleFootprintGoals()
        {
            if (fLastUntil != null)
                fLastUntil.SetValue(null, -1);
            Track2SMF.ClearFieldCollection(fGivenUp, null);
        }
    }

    // =========================================================================
    // 3. emitbreaker.mim.wh40k.weapons — Verb_ShootMIMLasBeam.ExposeData
    //    rebuilds pathCells from path on PostLoadInit
    // =========================================================================
    [MpCompatFor("emitbreaker.mim.wh40k.weapons")]
    public class FieldV2SilentDriftMimWeapons
    {
        private static FieldInfo fPath;
        private static FieldInfo fPathCells;

        public FieldV2SilentDriftMimWeapons(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var verbType = AccessTools.TypeByName("MIM40kFactions.Weapons.Verb_ShootMIMLasBeam");
                if (verbType != null)
                {
                    fPath = AccessTools.Field(verbType, "path");
                    fPathCells = AccessTools.Field(verbType, "pathCells");
                    var mExpose = AccessTools.DeclaredMethod(verbType, "ExposeData", Type.EmptyTypes);
                    if (fPath != null && fPathCells != null && Track2SMF.Patch(mExpose, typeof(FieldV2SilentDriftMimWeapons),
                        postfix: nameof(PostExposeData), label: "MIM Weapons Verb_ShootMIMLasBeam.ExposeData"))
                    {
                        patched++;
                    }
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}emitbreaker.mim.wh40k.weapons: patched {patched}/1 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "emitbreaker.mim.wh40k.weapons init failed: " + ex);
            }
        }

        private static void PostExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
                FieldV2SilentDriftUtil.RebuildPathCellsFromPath(__instance, fPath, fPathCells);
        }
    }

    // =========================================================================
    // 4. vanillaexpanded.vwebf — Verb_CastAbility_ArcSprayIncinerator
    //    DrawHighlight Rand + ExposeData hitCells/sprayer/pathCells
    // =========================================================================
    [MpCompatFor("vanillaexpanded.vwebf")]
    public class FieldV2SilentDriftVweBioferrite
    {
        private static FieldInfo fPath;
        private static FieldInfo fPathCells;
        private static FieldInfo fHitCells;
        private static FieldInfo fSprayer;

        public FieldV2SilentDriftVweBioferrite(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var verbType = AccessTools.TypeByName("VanillaWeaponsExpanded_Bioferrite.Verb_CastAbility_ArcSprayIncinerator");
                if (verbType != null)
                {
                    var mDraw = AccessTools.DeclaredMethod(verbType, "DrawHighlight", new[] { typeof(LocalTargetInfo) });
                    if (Track2SMF.PatchPushPopRandMp(mDraw, "VWE Bioferrite ArcSprayIncinerator.DrawHighlight"))
                        patched++;

                    fPath = AccessTools.DeclaredField(verbType, "path");
                    fPathCells = AccessTools.DeclaredField(verbType, "pathCells");
                    fHitCells = AccessTools.DeclaredField(verbType, "hitCells");
                    fSprayer = AccessTools.DeclaredField(verbType, "sprayer");
                    var mExpose = AccessTools.DeclaredMethod(verbType, "ExposeData", Type.EmptyTypes);
                    if (Track2SMF.Patch(mExpose, typeof(FieldV2SilentDriftVweBioferrite),
                        postfix: nameof(PostExposeData), label: "VWE Bioferrite ArcSprayIncinerator.ExposeData"))
                        patched++;
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}vanillaexpanded.vwebf: patched {patched}/2 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "vanillaexpanded.vwebf init failed: " + ex);
            }
        }

        private static void PostExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            FieldV2SilentDriftUtil.ScribeIntVec3HashSet(__instance, fHitCells, "mp_vwebfHitCells");
            FieldV2SilentDriftUtil.ScribeIncineratorSprayRef(__instance, fSprayer, "mp_vwebfSprayer");
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
                FieldV2SilentDriftUtil.RebuildPathCellsFromPath(__instance, fPath, fPathCells);
        }
    }

    // =========================================================================
    // 5. lts.ag — LTS_Verb_ArcSprayAstroflamer DrawHighlight Rand + ExposeData
    // =========================================================================
    [MpCompatFor("lts.ag")]
    public class FieldV2SilentDriftAstrofuelGear
    {
        private static FieldInfo fPath;
        private static FieldInfo fPathCells;
        private static FieldInfo fHitCells;
        private static FieldInfo fSprayer;

        public FieldV2SilentDriftAstrofuelGear(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var verbType = AccessTools.TypeByName("AstrofuelGear.LTS_Verb_ArcSprayAstroflamer");
                if (verbType != null)
                {
                    var mDraw = AccessTools.DeclaredMethod(verbType, "DrawHighlight", new[] { typeof(LocalTargetInfo) });
                    if (Track2SMF.PatchPushPopRandMp(mDraw, "AstrofuelGear ArcSprayAstroflamer.DrawHighlight"))
                        patched++;

                    fPath = AccessTools.DeclaredField(verbType, "path");
                    fPathCells = AccessTools.DeclaredField(verbType, "pathCells");
                    fHitCells = AccessTools.DeclaredField(verbType, "hitCells");
                    fSprayer = AccessTools.DeclaredField(verbType, "sprayer");
                    var mExpose = AccessTools.DeclaredMethod(verbType, "ExposeData", Type.EmptyTypes);
                    if (Track2SMF.Patch(mExpose, typeof(FieldV2SilentDriftAstrofuelGear),
                        postfix: nameof(PostExposeData), label: "AstrofuelGear ArcSprayAstroflamer.ExposeData"))
                        patched++;
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}lts.ag: patched {patched}/2 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "lts.ag init failed: " + ex);
            }
        }

        private static void PostExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            FieldV2SilentDriftUtil.ScribeIntVec3HashSet(__instance, fHitCells, "mp_agHitCells");
            FieldV2SilentDriftUtil.ScribeIncineratorSprayRef(__instance, fSprayer, "mp_agSprayer");
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
                FieldV2SilentDriftUtil.RebuildPathCellsFromPath(__instance, fPath, fPathCells);
        }
    }

    // =========================================================================
    // 6. meathax.showmeyourtools — disable viewport-dependent work/fishing mote
    //    suppression in MP so SubEffecter_Sprayer.MakeMote Rand matches across peers
    // =========================================================================
    [MpCompatFor("meathax.showmeyourtools")]
    public class FieldV2SilentDriftShowMeYourTools
    {
        public FieldV2SilentDriftShowMeYourTools(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2SilentDriftShowMeYourTools);
                int patched = 0;
                var animType = AccessTools.TypeByName("JobEffects.ToolAnimator");
                if (animType != null)
                {
                    var mWork = AccessTools.DeclaredMethod(animType, "IsSuppressingWorkMotes", new[] { typeof(Pawn) });
                    var mFish = AccessTools.DeclaredMethod(animType, "IsSuppressingFishingMote", new[] { typeof(Pawn), typeof(ThingDef) });
                    if (Track2SMF.Patch(mWork, me, prefix: nameof(PreReturnFalseInMp), prefixPriority: Priority.First,
                        label: "JobEffects ToolAnimator.IsSuppressingWorkMotes"))
                        patched++;
                    if (Track2SMF.Patch(mFish, me, prefix: nameof(PreReturnFalseInMp), prefixPriority: Priority.First,
                        label: "JobEffects ToolAnimator.IsSuppressingFishingMote"))
                        patched++;
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}meathax.showmeyourtools: patched {patched}/2 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "meathax.showmeyourtools init failed: " + ex);
            }
        }

        private static bool PreReturnFalseInMp(ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            __result = false;
            return false;
        }
    }

    // =========================================================================
    // 7. andromeda.nicehealthtab — OperationSimulation.ApplyOperationToSim
    //    Rand.PushState(0) + UniqueIdsPatch.useLocalIdsOverride in Prefix/Finalizer
    // =========================================================================
    [MpCompatFor("andromeda.nicehealthtab")]
    public class FieldV2SilentDriftNiceHealthTab
    {
        private struct SimGuardState
        {
            public bool RandPushed;
            public bool LocalIdsActive;
            public bool PrevLocalIds;
        }

        public FieldV2SilentDriftNiceHealthTab(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var mApply = AccessTools.DeclaredMethod("NiceHealthTab.OperationSimulation:ApplyOperationToSim",
                    new[] { typeof(HediffSet), typeof(Pawn), typeof(RecipeDef), typeof(BodyPartRecord) });
                if (Track2SMF.Patch(mApply, typeof(FieldV2SilentDriftNiceHealthTab),
                    prefix: nameof(PreApplyOperationToSim),
                    finalizer: nameof(FinApplyOperationToSim),
                    prefixPriority: Priority.First,
                    label: "NiceHealthTab OperationSimulation.ApplyOperationToSim"))
                {
                    patched++;
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}andromeda.nicehealthtab: patched {patched}/1 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "andromeda.nicehealthtab init failed: " + ex);
            }
        }

        private static void PreApplyOperationToSim(out SimGuardState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer)
                return;
            if (UnityData.IsInMainThread)
            {
                Rand.PushState(0);
                __state.RandPushed = true;
            }
            FieldV2SilentDriftUtil.PushLocalIds(out __state.PrevLocalIds, out __state.LocalIdsActive);
        }

        private static Exception FinApplyOperationToSim(SimGuardState __state, Exception __exception)
        {
            FieldV2SilentDriftUtil.PopLocalIds(__state.PrevLocalIds, __state.LocalIdsActive);
            if (__state.RandPushed)
                Rand.PopState();
            return __exception;
        }
    }

    // =========================================================================
    // 8. hicon.nicebilltabexpansion — MissingIngredientIconSlashes
    //    CreateTemporaryBill useLocalIdsOverride + ResetForGameLoad on reset
    // =========================================================================
    [MpCompatFor("hicon.nicebilltabexpansion")]
    public class FieldV2SilentDriftNiceBillTabExpansion
    {
        private struct LocalIdsState
        {
            public bool Active;
            public bool Prev;
        }

        public FieldV2SilentDriftNiceBillTabExpansion(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var slashesType = AccessTools.TypeByName("NiceBillTabExpansion.NiceBillTab.MissingIngredientIconSlashes");
                if (slashesType != null)
                {
                    var mCreate = AccessTools.DeclaredMethod(slashesType, "CreateTemporaryBill",
                        new[] { typeof(RecipeDef), typeof(Precept_ThingStyle), typeof(ThingDef) });
                    if (Track2SMF.Patch(mCreate, typeof(FieldV2SilentDriftNiceBillTabExpansion),
                        prefix: nameof(PreCreateTemporaryBill),
                        finalizer: nameof(FinCreateTemporaryBill),
                        prefixPriority: Priority.First,
                        label: "NiceBillTabExpansion CreateTemporaryBill local IDs"))
                    {
                        patched++;
                    }
                    if (Wave2ResetUtil.RegisterClearMethod("NiceBillTabExpansion",
                        "NiceBillTabExpansion.NiceBillTab.MissingIngredientIconSlashes", "ResetForGameLoad"))
                    {
                        patched++;
                    }
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}hicon.nicebilltabexpansion: patched {patched}/2 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "hicon.nicebilltabexpansion init failed: " + ex);
            }
        }

        private static void PreCreateTemporaryBill(out LocalIdsState __state)
        {
            FieldV2SilentDriftUtil.PushLocalIds(out __state.Prev, out __state.Active);
        }

        private static Exception FinCreateTemporaryBill(LocalIdsState __state, Exception __exception)
        {
            FieldV2SilentDriftUtil.PopLocalIds(__state.Prev, __state.Active);
            return __exception;
        }
    }

    // =========================================================================
    // 9. chezhou.chezhoulib.lib — HealthMultiplierCache.GetMultiplier MP-safe
    //    sim same-tick cache + isolated UI 60-tick cache + Invalidate/Clear reset
    // =========================================================================
    [MpCompatFor("chezhou.chezhoulib.lib")]
    public class FieldV2SilentDriftChezhouLib
    {
        private struct UiCacheEntry
        {
            public float Multiplier;
            public int Tick;
        }

        private static FieldInfo fHealthMultiplierStat;
        private static MethodInfo mClear;
        private static Func<bool> getSimGuardsInSim;

        // Lock-free cross-thread clear generation (Council H3): InvokeClear() may run on LongEventHandler.eventThread
        // during async Joiner ClearAllMapsAndWorld, so worker threads only bump mpClearVersion and never touch Dictionaries.
        private static int mpClearVersion;
        private static int mpObservedClearVersion;

        // Sim-only same-tick cache (main thread, positive SimGuards.InSim gate, ProgramState.Playing):
        // cleared on clear version bump, every tick change, and HealthMultiplierCache.Invalidate(pawn).
        private static int mpSimCacheTick = int.MinValue;
        private static readonly Dictionary<Pawn, float> mpSimTickCache =
            new Dictionary<Pawn, float>(ReferenceEqualityComparer.Instance);

        // UI-only 60-tick cache (main thread, MP.InInterface): never read by simulation.
        private static readonly Dictionary<Pawn, UiCacheEntry> mpUiCache =
            new Dictionary<Pawn, UiCacheEntry>(ReferenceEqualityComparer.Instance);

        [ThreadStatic]
        private static HashSet<Pawn> mpCalculatingPawns;

        public FieldV2SilentDriftChezhouLib(ModContentPack mod)
        {
            try
            {
                var simGuardsType = AccessTools.TypeByName("Multiplayer.Client.Patches.SimGuards");
                var mInSim = simGuardsType == null ? null : AccessTools.PropertyGetter(simGuardsType, "InSim");
                if (mInSim != null)
                    getSimGuardsInSim = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), mInSim);

                int patched = 0;
                var cacheType = AccessTools.TypeByName("ChezhouLib.Utils.HealthMultiplierCache");
                var defOfType = AccessTools.TypeByName("ChezhouLib.Utils.ClDefof");
                if (cacheType != null && defOfType != null)
                {
                    fHealthMultiplierStat = AccessTools.DeclaredField(defOfType, "HealthMultiplier");
                    mClear = AccessTools.DeclaredMethod(cacheType, "Clear", Type.EmptyTypes);
                    var mGet = AccessTools.DeclaredMethod(cacheType, "GetMultiplier", new[] { typeof(Pawn) });
                    var mInv = AccessTools.DeclaredMethod(cacheType, "Invalidate", new[] { typeof(Pawn) });
                    if (fHealthMultiplierStat != null && Track2SMF.Patch(mGet, typeof(FieldV2SilentDriftChezhouLib),
                        prefix: nameof(PreGetMultiplier), prefixPriority: Priority.First,
                        label: "ChezhouLib HealthMultiplierCache.GetMultiplier MP cache"))
                    {
                        patched++;
                    }
                    if (mInv != null && Track2SMF.Patch(mInv, typeof(FieldV2SilentDriftChezhouLib),
                        postfix: nameof(PostInvalidate),
                        label: "ChezhouLib HealthMultiplierCache.Invalidate MP cache"))
                    {
                        patched++;
                    }
                    if (mClear != null)
                    {
                        Track2SMF.RegisterReset(InvokeClear);
                        patched++;
                    }
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}chezhou.chezhoulib.lib: patched {patched}/3 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "chezhou.chezhoulib.lib init failed: " + ex);
            }
        }

        private static void InvokeClear()
        {
            mClear?.Invoke(null, null);
            System.Threading.Interlocked.Increment(ref mpClearVersion);
        }

        private static void FlushMainThreadCachesIfCleared()
        {
            int ver = System.Threading.Volatile.Read(ref mpClearVersion);
            if (mpObservedClearVersion != ver)
            {
                mpSimTickCache.Clear();
                mpSimCacheTick = int.MinValue;
                mpUiCache.Clear();
                mpObservedClearVersion = ver;
            }
        }

        private static bool IsTrueSimulation()
            => getSimGuardsInSim != null ? getSimGuardsInSim() : FullCust3.InSimulation();

        private static void PostInvalidate(Pawn pawn)
        {
            if (!MP.IsInMultiplayer || pawn == null || !UnityData.IsInMainThread)
                return;
            FlushMainThreadCachesIfCleared();
            mpSimTickCache.Remove(pawn);
            mpUiCache.Remove(pawn);
        }

        private static bool PreGetMultiplier(Pawn pawn, ref float __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            if (pawn == null || pawn.Destroyed || pawn.health == null || pawn.Dead)
            {
                __result = 1f;
                return false;
            }
            if (mpCalculatingPawns != null && mpCalculatingPawns.Contains(pawn))
            {
                __result = 1f;
                return false;
            }
            var stat = fHealthMultiplierStat?.GetValue(null) as StatDef;
            if (stat == null)
            {
                __result = 1f;
                return false;
            }

            bool mainThread = UnityData.IsInMainThread;
            if (mainThread)
                FlushMainThreadCachesIfCleared();
            var tm = mainThread ? Find.TickManager : null;
            bool canSimCache = tm != null && Current.ProgramState == ProgramState.Playing && IsTrueSimulation();
            bool canUiCache = tm != null && !canSimCache && MP.InInterface;
            int tick = tm != null ? tm.TicksGame : 0;

            if (canSimCache)
            {
                if (tick != mpSimCacheTick)
                {
                    mpSimTickCache.Clear();
                    mpSimCacheTick = tick;
                }
                else if (mpSimTickCache.TryGetValue(pawn, out float cached))
                {
                    __result = cached;
                    return false;
                }
            }
            else if (canUiCache)
            {
                if (mpUiCache.TryGetValue(pawn, out var entry) && Math.Abs(tick - entry.Tick) <= 60)
                {
                    __result = entry.Multiplier;
                    return false;
                }
            }

            if (mpCalculatingPawns == null)
                mpCalculatingPawns = new HashSet<Pawn>(ReferenceEqualityComparer.Instance);
            mpCalculatingPawns.Add(pawn);
            try
            {
                float val = pawn.GetStatValue(stat);
                __result = val;
                if (canSimCache && Find.TickManager != null && Find.TickManager.TicksGame == mpSimCacheTick)
                {
                    mpSimTickCache[pawn] = val;
                }
                else if (canUiCache)
                {
                    if (mpUiCache.Count > 4096)
                        mpUiCache.Clear();
                    mpUiCache[pawn] = new UiCacheEntry { Multiplier = val, Tick = tick };
                }
            }
            finally
            {
                mpCalculatingPawns.Remove(pawn);
            }
            return false;
        }
    }

    // =========================================================================
    // 10. dcszar.skipdoorpathing — SkipdoorPathingUtil DecisionCache reset &
    //     MP bypass + deterministic thingIDNumber sort of DoorTeleporters
    // =========================================================================
    [MpCompatFor("dcszar.skipdoorpathing")]
    public class FieldV2SilentDriftSkipdoorPathing
    {
        private static FieldInfo fDecisionCache;
        private static MethodInfo mGetDoorTeleporters;
        private static MethodInfo mSortDoorTeleporters;

        public FieldV2SilentDriftSkipdoorPathing(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var utilType = AccessTools.TypeByName("SkipdoorPathing.SkipdoorPathingUtil");
                var mgrType = AccessTools.TypeByName("VEF.Buildings.WorldComponent_DoorTeleporterManager");
                var doorType = AccessTools.TypeByName("VEF.Buildings.DoorTeleporter");
                if (utilType != null)
                {
                    fDecisionCache = AccessTools.DeclaredField(utilType, "DecisionCache");
                    if (fDecisionCache != null)
                    {
                        Track2SMF.RegisterReset(ClearDecisionCache);
                        patched++;
                    }

                    mGetDoorTeleporters = mgrType == null ? null : AccessTools.PropertyGetter(mgrType, "DoorTeleporters");
                    if (doorType != null && typeof(Thing).IsAssignableFrom(doorType))
                    {
                        var openSort = AccessTools.DeclaredMethod(typeof(FieldV2SilentDriftSkipdoorPathing), nameof(SortHashSetByThingId));
                        mSortDoorTeleporters = openSort?.MakeGenericMethod(doorType);
                    }

                    var mFind = AccessTools.DeclaredMethod(utilType, "FindPathToTeleporter");
                    if (mFind != null)
                    {
                        bool hasTranspiler = mGetDoorTeleporters != null && mSortDoorTeleporters != null;
                        if (Track2SMF.Patch(mFind, typeof(FieldV2SilentDriftSkipdoorPathing),
                            prefix: nameof(PreFindPathToTeleporter),
                            transpiler: hasTranspiler ? nameof(TranspileFindPathToTeleporter) : null,
                            prefixPriority: Priority.First,
                            label: "SkipdoorPathingUtil.FindPathToTeleporter"))
                        {
                            patched++;
                        }
                    }
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}dcszar.skipdoorpathing: patched {patched}/2 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "dcszar.skipdoorpathing init failed: " + ex);
            }
        }

        private static void ClearDecisionCache()
        {
            Track2SMF.ClearFieldCollection(fDecisionCache, null);
        }

        private static void PreFindPathToTeleporter()
        {
            if (MP.IsInMultiplayer)
                ClearDecisionCache();
        }

        public static HashSet<T> SortHashSetByThingId<T>(HashSet<T> raw) where T : Thing
        {
            if (!MP.IsInMultiplayer || raw == null || raw.Count <= 1)
                return raw;
            var ordered = new List<T>(raw);
            ordered.Sort((a, b) => (a?.thingIDNumber ?? int.MinValue).CompareTo(b?.thingIDNumber ?? int.MinValue));
            return new HashSet<T>(ordered);
        }

        private static IEnumerable<CodeInstruction> TranspileFindPathToTeleporter(IEnumerable<CodeInstruction> instructions)
        {
            int count = 0;
            foreach (var ci in instructions)
            {
                yield return ci;
                if (mGetDoorTeleporters != null && mSortDoorTeleporters != null && ci.Calls(mGetDoorTeleporters))
                {
                    count++;
                    yield return new CodeInstruction(OpCodes.Call, mSortDoorTeleporters);
                }
            }
            if (count == 0)
                Log.Warning(FieldV2SilentDriftUtil.Tag + "SkipdoorPathingUtil.FindPathToTeleporter: transpiler matched 0 get_DoorTeleporters calls.");
        }
    }

    // =========================================================================
    // 11. phonicmas.rimdark.frameworkcore — UpgradeCostUtility availability
    //     invalidation + VoidfaringUtility crewStatCache MP bypass & reset
    // =========================================================================
    [MpCompatFor("phonicmas.rimdark.frameworkcore")]
    public class FieldV2SilentDriftRimDarkCore
    {
        private static MethodInfo mInvalidateAvailability;
        private static MethodInfo mClearVoidfaringCache;

        public FieldV2SilentDriftRimDarkCore(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2SilentDriftRimDarkCore);
                int patched = 0;

                var upgradeType = AccessTools.TypeByName("Core40k.UpgradeCostUtility");
                if (upgradeType != null)
                {
                    mInvalidateAvailability = AccessTools.DeclaredMethod(upgradeType, "InvalidateAvailability", Type.EmptyTypes);
                    if (Wave2ResetUtil.RegisterClearMethod("Core40k", "Core40k.UpgradeCostUtility", "InvalidateAvailability"))
                        patched++;
                    var mAvail = AccessTools.DeclaredMethod(upgradeType, "AvailableCount", new[] { typeof(Pawn), typeof(ThingDef) });
                    var mCanAffordOut = AccessTools.DeclaredMethod(upgradeType, "CanAfford",
                        new[] { typeof(Pawn), typeof(List<ThingDefCountClass>), typeof(ThingDefCountClass).MakeByRefType() });
                    if (mInvalidateAvailability != null)
                    {
                        if (Track2SMF.Patch(mAvail, me, prefix: nameof(PreUpgradeAvailability), prefixPriority: Priority.First,
                            label: "Core40k UpgradeCostUtility.AvailableCount"))
                            patched++;
                        if (Track2SMF.Patch(mCanAffordOut, me, prefix: nameof(PreUpgradeAvailability), prefixPriority: Priority.First,
                            label: "Core40k UpgradeCostUtility.CanAfford"))
                            patched++;
                    }
                }

                var voidType = AccessTools.TypeByName("Core40k.VoidfaringUtility");
                if (voidType != null)
                {
                    mClearVoidfaringCache = AccessTools.DeclaredMethod(voidType, "ClearCache", Type.EmptyTypes);
                    var mGrav = AccessTools.DeclaredMethod(voidType, "BestGravshipCrewStat",
                        new[] { typeof(Building_GravEngine), typeof(StatDef), typeof(float), typeof(bool) });
                    var mMap = AccessTools.DeclaredMethod(voidType, "BestMapCrewStat",
                        new[] { typeof(Map), typeof(StatDef), typeof(float), typeof(bool) });
                    if (mClearVoidfaringCache != null)
                    {
                        Track2SMF.RegisterReset(InvokeClearVoidfaringCache);
                        patched++;
                        if (Track2SMF.Patch(mGrav, me, prefix: nameof(PreVoidfaringCrewStat), prefixPriority: Priority.First,
                            label: "Core40k VoidfaringUtility.BestGravshipCrewStat"))
                            patched++;
                        if (Track2SMF.Patch(mMap, me, prefix: nameof(PreVoidfaringCrewStat), prefixPriority: Priority.First,
                            label: "Core40k VoidfaringUtility.BestMapCrewStat"))
                            patched++;
                    }
                }

                Log.Message($"{FieldV2SilentDriftUtil.Tag}phonicmas.rimdark.frameworkcore: patched {patched}/6 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "phonicmas.rimdark.frameworkcore init failed: " + ex);
            }
        }

        private static void InvokeClearVoidfaringCache() => mClearVoidfaringCache?.Invoke(null, null);

        private static void PreUpgradeAvailability()
        {
            if (MP.IsInMultiplayer && (!MP.InInterface || MP.IsExecutingSyncCommand))
                mInvalidateAvailability?.Invoke(null, null);
        }

        private static void PreVoidfaringCrewStat()
        {
            if (MP.IsInMultiplayer)
                mClearVoidfaringCache?.Invoke(null, null);
        }
    }

    // =========================================================================
    // 12. goji.thesimstraits — Map_MapPostTick_Patch.GetPawns multifaction +
    //     memories reset + TraitsManager_TryInterruptForcedJobs_Patch pawn sort
    // =========================================================================
    [MpCompatFor("goji.thesimstraits")]
    public class FieldV2SilentDriftSimsTraits
    {
        private static readonly MethodInfo MListPawnGetEnumerator =
            AccessTools.Method(typeof(List<Pawn>), nameof(List<Pawn>.GetEnumerator), Type.EmptyTypes);
        private static readonly MethodInfo MSortAndGetEnumerator =
            AccessTools.Method(typeof(FieldV2SilentDriftSimsTraits), nameof(SortAndGetEnumerator), new[] { typeof(List<Pawn>) });

        public FieldV2SilentDriftSimsTraits(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2SilentDriftSimsTraits);
                int patched = 0;

                var postTickType = AccessTools.TypeByName("SimsTraits.Map_MapPostTick_Patch");
                if (postTickType != null)
                {
                    if (Wave2ResetUtil.RegisterCollectionClear("SimsTraits", "SimsTraits.Map_MapPostTick_Patch", "memories"))
                    {
                        patched++;
                    }
                    var mGetPawns = AccessTools.DeclaredMethod(postTickType, "GetPawns", new[] { typeof(Map), typeof(TraitDef) });
                    if (Track2SMF.Patch(mGetPawns, me, prefix: nameof(PreGetPawns), prefixPriority: Priority.First,
                        label: "SimsTraits Map_MapPostTick_Patch.GetPawns multifaction"))
                    {
                        patched++;
                    }
                }

                var interruptType = AccessTools.TypeByName("SimsTraits.TraitsManager_TryInterruptForcedJobs_Patch");
                if (interruptType != null)
                {
                    var mPostfix = AccessTools.DeclaredMethod(interruptType, "Postfix", new[] { typeof(Dictionary<Pawn, int>) });
                    if (Track2SMF.Patch(mPostfix, me, transpiler: nameof(TranspileInterruptPostfix),
                        label: "SimsTraits TraitsManager_TryInterruptForcedJobs_Patch.Postfix sort"))
                    {
                        patched++;
                    }
                }

                Log.Message($"{FieldV2SilentDriftUtil.Tag}goji.thesimstraits: patched {patched}/3 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "goji.thesimstraits init failed: " + ex);
            }
        }

        private static bool PreGetPawns(Map __0, TraitDef __1, ref List<Pawn> __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            var list = new List<Pawn>();
            if (__0?.mapPawns != null && __1 != null)
            {
                if (__1.defName == "ST_PartyAnimal")
                {
                    // Council H4: keep party organizers scoped to the map's owning player faction so visiting
                    // allies cannot start cross-faction parties that exclude and block the host's colonists.
                    var owner = __0.ParentFaction;
                    if (owner != null && owner.IsPlayer && !FullCust3.IsSpectator(owner))
                    {
                        var spawned = __0.mapPawns.SpawnedPawnsInFaction(owner);
                        if (spawned != null)
                        {
                            for (int i = 0; i < spawned.Count; i++)
                            {
                                var p = spawned[i];
                                if (p?.story?.traits != null && p.story.traits.HasTrait(__1))
                                    list.Add(p);
                            }
                        }
                    }
                }
                else
                {
                    var allSpawned = __0.mapPawns.AllPawnsSpawned;
                    if (allSpawned != null)
                    {
                        for (int i = 0; i < allSpawned.Count; i++)
                        {
                            var p = allSpawned[i];
                            var f = p?.Faction;
                            if (f != null && f.IsPlayer && !FullCust3.IsSpectator(f)
                                && p.story?.traits != null && p.story.traits.HasTrait(__1))
                            {
                                list.Add(p);
                            }
                        }
                    }
                }
                if (list.Count > 1)
                    list.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));
            }
            __result = list;
            return false;
        }

        public static List<Pawn>.Enumerator SortAndGetEnumerator(List<Pawn> list)
        {
            if (MP.IsInMultiplayer && list != null && list.Count > 1)
                list.Sort((a, b) => (a?.thingIDNumber ?? int.MinValue).CompareTo(b?.thingIDNumber ?? int.MinValue));
            return list.GetEnumerator();
        }

        private static IEnumerable<CodeInstruction> TranspileInterruptPostfix(IEnumerable<CodeInstruction> instructions)
        {
            int count = 0;
            foreach (var ci in instructions)
            {
                if (MListPawnGetEnumerator != null && MSortAndGetEnumerator != null && ci.Calls(MListPawnGetEnumerator))
                {
                    count++;
                    yield return new CodeInstruction(OpCodes.Call, MSortAndGetEnumerator) { labels = ci.labels, blocks = ci.blocks };
                }
                else
                {
                    yield return ci;
                }
            }
            if (count == 0)
                Log.Warning(FieldV2SilentDriftUtil.Tag + "SimsTraits.TraitsManager_TryInterruptForcedJobs_Patch.Postfix: transpiler matched 0 List<Pawn>.GetEnumerator calls.");
        }
    }

    // =========================================================================
    // 13. lts.i — Pawn_MechanitorTracker_CanCommandTo_Patch.GetCommandRadius
    //     bypass CachedPawnMechRemoteControlDistanceOffset in MP + reset
    // =========================================================================
    [MpCompatFor("lts.i")]
    public class FieldV2SilentDriftLtsImplants
    {
        private static FieldInfo fMechRemoteStat;

        public FieldV2SilentDriftLtsImplants(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var patchType = AccessTools.TypeByName("LTS_Implants.Pawn_MechanitorTracker_CanCommandTo_Patch");
                var defOfType = AccessTools.TypeByName("LTS_Implants.I_DefOf");
                if (patchType != null && defOfType != null)
                {
                    fMechRemoteStat = AccessTools.DeclaredField(defOfType, "MechRemoteControlDistanceOffset");
                    var mGetRadius = AccessTools.DeclaredMethod(patchType, "GetCommandRadius", new[] { typeof(Pawn) });
                    if (fMechRemoteStat != null && Track2SMF.Patch(mGetRadius, typeof(FieldV2SilentDriftLtsImplants),
                        prefix: nameof(PreGetCommandRadius), prefixPriority: Priority.First,
                        label: "LTS_Implants CanCommandTo.GetCommandRadius bypass"))
                    {
                        patched++;
                    }
                    if (Wave2ResetUtil.RegisterCollectionClear("LTS_Implants",
                        "LTS_Implants.Pawn_MechanitorTracker_CanCommandTo_Patch",
                        "CachedPawnMechRemoteControlDistanceOffset"))
                    {
                        patched++;
                    }
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}lts.i: patched {patched}/2 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "lts.i init failed: " + ex);
            }
        }

        private static bool PreGetCommandRadius(Pawn pawn, ref float __result)
        {
            if (!MP.IsInMultiplayer)
                return true;
            var stat = fMechRemoteStat?.GetValue(null) as StatDef;
            float offset = (pawn != null && stat != null) ? pawn.GetStatValue(stat) : 0f;
            __result = 24.9f + offset;
            return false;
        }
    }

    // =========================================================================
    // 14. sov.det.surrogatemech & nalzurin.moremechanitormechs20 — Multi-assembly
    //     ThinkTreeDef walker clearing SpecificWorkJobGiver.JobGiver_SpecificWork
    //     minNextJobTicks on reset and MP save
    // =========================================================================
    [MpCompatFor("sov.det.surrogatemech")]
    [MpCompatFor("nalzurin.moremechanitormechs20")]
    public class FieldV2SilentDriftSpecificWorkJobGiver
    {
        private const string TargetFullName = "SpecificWorkJobGiver.JobGiver_SpecificWork";
        private static bool registered;
        private static readonly Dictionary<Type, FieldInfo> FieldCache = new Dictionary<Type, FieldInfo>();

        public FieldV2SilentDriftSpecificWorkJobGiver(ModContentPack mod)
        {
            if (registered)
                return;
            registered = true;
            try
            {
                Track2SMF.RegisterReset(ClearAllMinNextJobTicks);
                Log.Message(FieldV2SilentDriftUtil.Tag + "SpecificWorkJobGiver: registered multi-assembly ThinkTreeDef minNextJobTicks reset.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "SpecificWorkJobGiver init failed: " + ex);
            }
        }

        private static void ClearAllMinNextJobTicks()
        {
            var defs = DefDatabase<ThinkTreeDef>.AllDefsListForReading;
            if (defs == null || defs.Count == 0)
                return;
            var visited = new HashSet<ThinkNode>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < defs.Count; i++)
            {
                var root = defs[i]?.thinkRoot;
                if (root != null)
                    WalkAndClear(root, visited);
            }
        }

        private static void WalkAndClear(ThinkNode node, HashSet<ThinkNode> visited)
        {
            if (node == null || !visited.Add(node))
                return;
            var t = node.GetType();
            if (t.FullName == TargetFullName)
            {
                if (!FieldCache.TryGetValue(t, out var f))
                {
                    f = AccessTools.Field(t, "minNextJobTicks");
                    FieldCache[t] = f;
                }
                Track2SMF.ClearFieldCollection(f, node);
            }
            var subNodes = node.subNodes;
            if (subNodes != null)
            {
                for (int i = 0; i < subNodes.Count; i++)
                    WalkAndClear(subNodes[i], visited);
            }
        }
    }

    // =========================================================================
    // 15. natsuki.manipulatorbeam — MB_BeamScanCacheMapComponent UI guards,
    //     GetStorageProbe local IDs, deterministic StoragePolicyVersion, static
    //     resets + Building_BeamManipulator ExposeData / pendingPostLoadReset fix
    // =========================================================================
    [MpCompatFor("natsuki.manipulatorbeam")]
    public class FieldV2SilentDriftManipulatorBeam
    {
        private struct LocalIdsState
        {
            public bool Active;
            public bool Prev;
        }

        private sealed class LoadedManipulatorFlags
        {
            public bool ScribedInMp;
            public bool HadActiveRuntime;
            public bool LoadedPendingReset;
        }

        private static FieldInfo fCachedForMap;
        private static FieldInfo fCachedForComponent;
        private static FieldInfo fNextStoragePolicyCheckTick;
        private static FieldInfo fStoragePolicyHash;
        private static FieldInfo fStoragePolicyVersion;
        private static FieldInfo fNoStorageRetryUntilByThing;
        private static FieldInfo fHaulWorkAvail;

        private static FieldInfo fInTransitThings;
        private static FieldInfo fPendingPostLoadReset;
        private static FieldInfo fTicksUntilNextPulse;
        private static FieldInfo fIdlePulseCount;
        private static FieldInfo fLastOperatedTick;
        private static FieldInfo fLastInstantTransferTick;
        private static FieldInfo fNextOrdinaryHaulTick;
        private static FieldInfo fQueueSchedule;
        private static PropertyInfo pHasPendingBeamWork;

        private static FieldInfo fSchedNextRefresh;
        private static FieldInfo fSchedLastRefresh;
        private static FieldInfo fSchedIdleInterval;
        private static FieldInfo fSchedLastHaulables;
        private static FieldInfo fSchedLastPolicyVer;
        private static FieldInfo fSchedNextSupplyScan;
        private static FieldInfo fSchedPendingWake;
        private static PropertyInfo pSchedLastRefreshFoundWork;

        private static readonly ConditionalWeakTable<object, LoadedManipulatorFlags> LoadedFlags =
            new ConditionalWeakTable<object, LoadedManipulatorFlags>();

        public FieldV2SilentDriftManipulatorBeam(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2SilentDriftManipulatorBeam);
                int patched = 0;

                var cacheType = AccessTools.TypeByName("ManipulatorBeam.MB_BeamScanCacheMapComponent");
                if (cacheType != null)
                {
                    fCachedForMap = AccessTools.DeclaredField(cacheType, "cachedForMap");
                    fCachedForComponent = AccessTools.DeclaredField(cacheType, "cachedForComponent");
                    fNextStoragePolicyCheckTick = AccessTools.DeclaredField(cacheType, "nextStoragePolicyCheckTick");
                    fStoragePolicyHash = AccessTools.DeclaredField(cacheType, "storagePolicyHash");
                    fStoragePolicyVersion = AccessTools.DeclaredField(cacheType, "storagePolicyVersion");
                    fNoStorageRetryUntilByThing = AccessTools.DeclaredField(cacheType, "noStorageRetryUntilByThing");
                    fHaulWorkAvail = AccessTools.DeclaredField(cacheType, "haulWorkAvailabilityByPawnAndManipulator");

                    Track2SMF.RegisterReset(ResetStaticCache);
                    patched++;

                    var mTryGet = AccessTools.DeclaredMethod(cacheType, "TryGetHaulWorkAvailability");
                    var mCache = AccessTools.DeclaredMethod(cacheType, "CacheHaulWorkAvailability");
                    var mMark = AccessTools.DeclaredMethod(cacheType, "MarkStorageRetryCooldown", new[] { typeof(Thing) });
                    var mClear = AccessTools.DeclaredMethod(cacheType, "ClearStorageRetryCooldown", new[] { typeof(Thing) });
                    var mProbe = AccessTools.DeclaredMethod(cacheType, "GetStorageProbe", new[] { typeof(ThingDef) });
                    var mPolicyVer = AccessTools.PropertyGetter(cacheType, "StoragePolicyVersion");

                    if (Track2SMF.Patch(mTryGet, me, prefix: nameof(PreTryGetHaulWorkAvailability), prefixPriority: Priority.First,
                        label: "ManipulatorBeam TryGetHaulWorkAvailability UI guard"))
                        patched++;
                    if (Track2SMF.Patch(mCache, me, prefix: nameof(PreSkipInMpUi), prefixPriority: Priority.First,
                        label: "ManipulatorBeam CacheHaulWorkAvailability UI guard"))
                        patched++;
                    if (Track2SMF.Patch(mMark, me, prefix: nameof(PreSkipInMpUi), prefixPriority: Priority.First,
                        label: "ManipulatorBeam MarkStorageRetryCooldown UI guard"))
                        patched++;
                    if (Track2SMF.Patch(mClear, me, prefix: nameof(PreSkipInMpUi), prefixPriority: Priority.First,
                        label: "ManipulatorBeam ClearStorageRetryCooldown UI guard"))
                        patched++;
                    if (Track2SMF.Patch(mProbe, me, prefix: nameof(PreGetStorageProbe), finalizer: nameof(FinGetStorageProbe),
                        prefixPriority: Priority.First, label: "ManipulatorBeam GetStorageProbe local IDs"))
                        patched++;
                    if (fNextStoragePolicyCheckTick != null && fStoragePolicyHash != null && fStoragePolicyVersion != null
                        && Track2SMF.Patch(mPolicyVer, me, prefix: nameof(PreStoragePolicyVersion), prefixPriority: Priority.First,
                        label: "ManipulatorBeam StoragePolicyVersion deterministic hash"))
                        patched++;
                }

                var manipType = AccessTools.TypeByName("ManipulatorBeam.Building_BeamManipulator");
                if (manipType != null)
                {
                    fInTransitThings = AccessTools.DeclaredField(manipType, "inTransitThings");
                    fPendingPostLoadReset = AccessTools.DeclaredField(manipType, "pendingPostLoadReset");
                    fTicksUntilNextPulse = AccessTools.DeclaredField(manipType, "ticksUntilNextPulse");
                    fIdlePulseCount = AccessTools.DeclaredField(manipType, "idlePulseCount");
                    fLastOperatedTick = AccessTools.DeclaredField(manipType, "lastOperatedTick");
                    fLastInstantTransferTick = AccessTools.DeclaredField(manipType, "lastInstantTransferTick");
                    fNextOrdinaryHaulTick = AccessTools.DeclaredField(manipType, "NextOrdinaryHaulOpportunityTick");
                    fQueueSchedule = AccessTools.DeclaredField(manipType, "QueueSchedule");
                    pHasPendingBeamWork = AccessTools.Property(manipType, "HasPendingBeamWork");

                    if (fQueueSchedule != null)
                    {
                        var st = fQueueSchedule.FieldType;
                        fSchedNextRefresh = AccessTools.DeclaredField(st, "nextRefreshTick");
                        fSchedLastRefresh = AccessTools.DeclaredField(st, "lastRefreshTick");
                        fSchedIdleInterval = AccessTools.DeclaredField(st, "idleRefreshIntervalTicks");
                        fSchedLastHaulables = AccessTools.DeclaredField(st, "lastHaulablesCount");
                        fSchedLastPolicyVer = AccessTools.DeclaredField(st, "lastStoragePolicyVersion");
                        fSchedNextSupplyScan = AccessTools.DeclaredField(st, "nextSupplyScanTick");
                        fSchedPendingWake = AccessTools.DeclaredField(st, "pendingWake");
                        pSchedLastRefreshFoundWork = AccessTools.Property(st, "LastRefreshFoundWork");
                    }

                    var mExpose = AccessTools.DeclaredMethod(manipType, "ExposeData", Type.EmptyTypes);
                    var mSpawn = AccessTools.DeclaredMethod(manipType, "SpawnSetup", new[] { typeof(Map), typeof(bool) });
                    if (Track2SMF.Patch(mExpose, me, postfix: nameof(PostManipulatorExposeData),
                        label: "ManipulatorBeam Building_BeamManipulator.ExposeData"))
                        patched++;
                    if (Track2SMF.Patch(mSpawn, me, postfix: nameof(PostManipulatorSpawnSetup),
                        label: "ManipulatorBeam Building_BeamManipulator.SpawnSetup"))
                        patched++;
                }

                Log.Message($"{FieldV2SilentDriftUtil.Tag}natsuki.manipulatorbeam: patched {patched}/9 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "natsuki.manipulatorbeam init failed: " + ex);
            }
        }

        private static void ResetStaticCache()
        {
            fCachedForMap?.SetValue(null, null);
            fCachedForComponent?.SetValue(null, null);
        }

        private static bool PreTryGetHaulWorkAvailability(ref bool hasWork, ref bool __result)
        {
            if (MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand)
            {
                hasWork = false;
                __result = false;
                return false;
            }
            return true;
        }

        private static bool PreSkipInMpUi()
        {
            return !(MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand);
        }

        private static void PreGetStorageProbe(out LocalIdsState __state)
        {
            FieldV2SilentDriftUtil.PushLocalIds(out __state.Prev, out __state.Active);
        }

        private static Exception FinGetStorageProbe(LocalIdsState __state, Exception __exception)
        {
            FieldV2SilentDriftUtil.PopLocalIds(__state.Prev, __state.Active);
            return __exception;
        }

        private static bool PreStoragePolicyVersion(MapComponent __instance, ref int __result)
        {
            if (!MP.IsInMultiplayer || __instance?.map == null)
                return true;

            int curVer = (int)fStoragePolicyVersion.GetValue(__instance);
            if (MP.InInterface && !MP.IsExecutingSyncCommand)
            {
                __result = curVer;
                return false;
            }

            int nowTick = Find.TickManager?.TicksGame ?? 0;
            int nextCheck = (int)fNextStoragePolicyCheckTick.GetValue(__instance);
            if (nowTick < nextCheck)
            {
                __result = curVer;
                return false;
            }

            fNextStoragePolicyCheckTick.SetValue(__instance, nowTick + 30);
            int hash = 17;
            var groups = __instance.map.haulDestinationManager?.AllGroupsListInPriorityOrder;
            if (groups != null)
            {
                for (int i = 0; i < groups.Count; i++)
                {
                    var sg = groups[i];
                    if (sg == null)
                        continue;
                    int parentId = sg.parent is Thing pt ? pt.thingIDNumber : (sg.parent is Zone z ? (z.ID ^ 0x40000000) : 0);
                    hash = hash * 31 + parentId;
                    hash = hash * 31 + (sg.Settings != null ? (int)sg.Settings.Priority : 0);
                    hash = hash * 31 + (sg.CellsList != null ? sg.CellsList.Count : 0);
                    hash = hash * 31 + (sg.parent != null && sg.parent.HaulDestinationEnabled ? 1 : 0);
                }
            }
            int prevHash = (int)fStoragePolicyHash.GetValue(__instance);
            if (hash != prevHash)
            {
                fStoragePolicyHash.SetValue(__instance, hash);
                curVer++;
                fStoragePolicyVersion.SetValue(__instance, curVer);
                Track2SMF.ClearFieldCollection(fNoStorageRetryUntilByThing, __instance);
                Track2SMF.ClearFieldCollection(fHaulWorkAvail, __instance);
            }
            __result = curVer;
            return false;
        }

        private static void PostManipulatorExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;

            FieldV2SilentDriftUtil.ScribeInt(__instance, fTicksUntilNextPulse, "mp_mbTicksUntilNextPulse", 0);
            FieldV2SilentDriftUtil.ScribeInt(__instance, fIdlePulseCount, "mp_mbIdlePulseCount", 0);
            FieldV2SilentDriftUtil.ScribeInt(__instance, fLastOperatedTick, "mp_mbLastOperatedTick", -9999);
            FieldV2SilentDriftUtil.ScribeInt(__instance, fLastInstantTransferTick, "mp_mbLastInstantTransferTick", -9999);
            FieldV2SilentDriftUtil.ScribeInt(__instance, fNextOrdinaryHaulTick, "mp_mbNextOrdinaryHaulTick", 0);
            FieldV2SilentDriftUtil.ScribeBool(__instance, fPendingPostLoadReset, "mp_mbPendingPostLoadReset", false);

            var sched = fQueueSchedule?.GetValue(__instance);
            if (sched != null)
            {
                FieldV2SilentDriftUtil.ScribeInt(sched, fSchedNextRefresh, "mp_mbSchedNextRefresh", 0);
                FieldV2SilentDriftUtil.ScribeInt(sched, fSchedLastRefresh, "mp_mbSchedLastRefresh", -9999);
                FieldV2SilentDriftUtil.ScribeInt(sched, fSchedIdleInterval, "mp_mbSchedIdleInterval", 30);
                FieldV2SilentDriftUtil.ScribeInt(sched, fSchedLastHaulables, "mp_mbSchedLastHaulables", -1);
                FieldV2SilentDriftUtil.ScribeInt(sched, fSchedLastPolicyVer, "mp_mbSchedLastPolicyVer", -1);
                FieldV2SilentDriftUtil.ScribeInt(sched, fSchedNextSupplyScan, "mp_mbSchedNextSupplyScan", 0);
                FieldV2SilentDriftUtil.ScribeBool(sched, fSchedPendingWake, "mp_mbSchedPendingWake", false);
                if (pSchedLastRefreshFoundWork != null && pSchedLastRefreshFoundWork.CanWrite)
                {
                    bool found = Scribe.mode == LoadSaveMode.Saving && (bool)pSchedLastRefreshFoundWork.GetValue(sched);
                    Scribe_Values.Look(ref found, "mp_mbSchedFoundWork", false);
                    if (Scribe.mode == LoadSaveMode.LoadingVars)
                        pSchedLastRefreshFoundWork.SetValue(sched, found);
                }
            }

            bool scribedInMp = true;
            Scribe_Values.Look(ref scribedInMp, "mp_mbScribedV1", false);

            bool hadActive = false;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                int inTransitCount = (fInTransitThings?.GetValue(__instance) as ThingOwner)?.Count ?? 0;
                bool hasPending = pHasPendingBeamWork != null && (bool)pHasPendingBeamWork.GetValue(__instance);
                hadActive = inTransitCount > 0 || hasPending;
            }
            Scribe_Values.Look(ref hadActive, "mp_mbHadActiveRuntime", true);

            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                bool loadedPending = fPendingPostLoadReset != null && (bool)fPendingPostLoadReset.GetValue(__instance);
                var box = LoadedFlags.GetOrCreateValue(__instance);
                box.ScribedInMp = scribedInMp;
                box.HadActiveRuntime = hadActive;
                box.LoadedPendingReset = loadedPending;
            }
        }

        private static void PostManipulatorSpawnSetup(object __instance, bool respawningAfterLoad)
        {
            if (!MP.IsInMultiplayer || !respawningAfterLoad || __instance == null || fPendingPostLoadReset == null)
                return;
            if (!LoadedFlags.TryGetValue(__instance, out var box))
                return;
            LoadedFlags.Remove(__instance);
            int inTransitCount = (fInTransitThings?.GetValue(__instance) as ThingOwner)?.Count ?? 0;
            if (box.ScribedInMp && !box.HadActiveRuntime && !box.LoadedPendingReset && inTransitCount == 0)
            {
                fPendingPostLoadReset.SetValue(__instance, false);
            }
        }
    }

    // =========================================================================
    // 16. astryl.modernsocialtab — SocialTabDrawer SetPregnancyApproach sync
    // =========================================================================
    [MpCompatFor("astryl.modernsocialtab")]
    public class FieldV2SilentDriftModernSocialTab
    {
        private static readonly MethodInfo MSetPregnancyApproach =
            AccessTools.Method(typeof(Pawn_RelationsTracker), nameof(Pawn_RelationsTracker.SetPregnancyApproach),
                new[] { typeof(Pawn), typeof(PregnancyApproach) });
        private static readonly MethodInfo MReplacedSetPregnancyApproach =
            AccessTools.Method(typeof(FieldV2SilentDriftModernSocialTab), nameof(ReplacedSetPregnancyApproach),
                new[] { typeof(Pawn_RelationsTracker), typeof(Pawn), typeof(PregnancyApproach) });
        private static readonly AccessTools.FieldRef<Pawn_RelationsTracker, Pawn> RelationsPawnRef =
            AccessTools.FieldRefAccess<Pawn_RelationsTracker, Pawn>("pawn");

        public FieldV2SilentDriftModernSocialTab(ModContentPack mod)
        {
            try
            {
                MP.RegisterSyncMethod(typeof(FieldV2SilentDriftModernSocialTab), nameof(SyncSetPregnancyApproach));
                int patched = 0;
                var drawerType = AccessTools.TypeByName("ModernSocialTab.SocialTabDrawer");
                if (drawerType != null && MSetPregnancyApproach != null)
                {
                    var transpiler = new HarmonyMethod(typeof(FieldV2SilentDriftModernSocialTab), nameof(TranspileSetPregnancyApproach));
                    var stack = new Stack<Type>();
                    stack.Push(drawerType);
                    const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
                    while (stack.Count > 0)
                    {
                        var t = stack.Pop();
                        foreach (var nt in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                            stack.Push(nt);
                        foreach (var m in t.GetMethods(flags))
                        {
                            if (m.IsAbstract || m.ContainsGenericParameters || m.GetMethodBody() == null)
                                continue;
                            try
                            {
                                var instrs = PatchProcessor.GetCurrentInstructions(m);
                                if (instrs.Any(ci => ci.Calls(MSetPregnancyApproach)))
                                {
                                    MpCompat.harmony.Patch(m, transpiler: transpiler);
                                    patched++;
                                }
                            }
                            catch { }
                        }
                    }
                }
                if (patched == 0)
                    Log.Warning(FieldV2SilentDriftUtil.Tag + "astryl.modernsocialtab: 0 SetPregnancyApproach call sites matched in SocialTabDrawer.");
                else
                    Log.Message($"{FieldV2SilentDriftUtil.Tag}astryl.modernsocialtab: patched {patched} SetPregnancyApproach call sites.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "astryl.modernsocialtab init failed: " + ex);
            }
        }

        private static IEnumerable<CodeInstruction> TranspileSetPregnancyApproach(IEnumerable<CodeInstruction> instructions)
        {
            int count = 0;
            foreach (var ci in instructions)
            {
                if (MSetPregnancyApproach != null && MReplacedSetPregnancyApproach != null && ci.Calls(MSetPregnancyApproach))
                {
                    count++;
                    yield return new CodeInstruction(OpCodes.Call, MReplacedSetPregnancyApproach) { labels = ci.labels, blocks = ci.blocks };
                }
                else
                {
                    yield return ci;
                }
            }
            if (count == 0)
                Log.Warning(FieldV2SilentDriftUtil.Tag + "ModernSocialTab.SocialTabDrawer: transpiler matched 0 SetPregnancyApproach calls.");
        }

        public static void ReplacedSetPregnancyApproach(Pawn_RelationsTracker tracker, Pawn partner, PregnancyApproach mode)
        {
            if (tracker == null || partner == null)
                return;
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
            {
                tracker.SetPregnancyApproach(partner, mode);
                return;
            }
            Pawn target = RelationsPawnRef(tracker);
            if (target == null)
                return;
            var rels = tracker.DirectRelations;
            for (int i = 0; i < rels.Count; i++)
            {
                if (rels[i].otherPawn == partner)
                {
                    SyncSetPregnancyApproach(target, i, mode);
                    return;
                }
            }
            Log.Error($"{FieldV2SilentDriftUtil.Tag}ModernSocialTab: failed syncing SetPregnancyApproach for {target} and {partner}: no direct relation found.");
        }

        private static void SyncSetPregnancyApproach(Pawn target, int index, PregnancyApproach mode)
        {
            var rels = target?.relations?.DirectRelations;
            if (rels == null || index < 0 || index >= rels.Count)
                return;
            var partner = rels[index].otherPawn;
            if (partner == null)
                return;
            target.relations.SetPregnancyApproach(partner, mode);
        }
    }

    // =========================================================================
    // 17. lazyfridaystudio.uirethemed.inspectortabs — GearTab.AskToStore
    //     sync SetAllow + CarryGear order atomically on confirm
    // =========================================================================
    [MpCompatFor("lazyfridaystudio.uirethemed.inspectortabs")]
    public class FieldV2SilentDriftLfsGearTab
    {
        private const int GearPlaceInventory = 2;
        private const int GearMoveKindStore = 6;

        private static MethodInfo mWhereHeld;
        private static MethodInfo mMapMove;
        private static FieldInfo fMoveKind;
        private static FieldInfo fMoveAsk;
        private static FieldInfo fMoveAskStorage;
        private static FieldInfo fMoveTarget;
        private static FieldInfo fMoveCount;
        private static FieldInfo fCarryGearDef;

        public FieldV2SilentDriftLfsGearTab(ModContentPack mod)
        {
            try
            {
                MP.RegisterSyncMethod(typeof(FieldV2SilentDriftLfsGearTab), nameof(SyncConfirmAskToStore));
                int patched = 0;

                var gearTabType = AccessTools.TypeByName("UIRethemed.InspectorTabs.GearTab");
                var gearPlaceType = AccessTools.TypeByName("UIRethemed.InspectorTabs.GearPlace");
                var jobDefOfType = AccessTools.TypeByName("UIRethemed.InspectorTabs.GearJobDefOf");
                var gearMoveType = gearTabType == null ? null : AccessTools.Inner(gearTabType, "GearMove");

                if (gearTabType != null && gearPlaceType != null && gearMoveType != null && jobDefOfType != null)
                {
                    mWhereHeld = AccessTools.DeclaredMethod(gearTabType, "WhereHeld", new[] { typeof(Pawn), typeof(Thing) });
                    mMapMove = AccessTools.DeclaredMethod(gearTabType, "MapMove", new[] { typeof(Pawn), typeof(Thing), typeof(IntVec3) });
                    fMoveKind = AccessTools.DeclaredField(gearMoveType, "kind");
                    fMoveAsk = AccessTools.DeclaredField(gearMoveType, "ask");
                    fMoveAskStorage = AccessTools.DeclaredField(gearMoveType, "askStorage");
                    fMoveTarget = AccessTools.DeclaredField(gearMoveType, "target");
                    fMoveCount = AccessTools.DeclaredField(gearMoveType, "count");
                    fCarryGearDef = AccessTools.DeclaredField(jobDefOfType, "UIRethemedInspectorTabs_CarryGear");

                    var mAskToStore = AccessTools.DeclaredMethod(gearTabType, "AskToStore",
                        new[] { typeof(Pawn), typeof(Thing), gearPlaceType, gearMoveType, typeof(bool) });
                    if (mWhereHeld != null && mMapMove != null && fMoveKind != null && fMoveAsk != null
                        && fMoveAskStorage != null && fMoveTarget != null && fMoveCount != null && fCarryGearDef != null
                        && Track2SMF.Patch(mAskToStore, typeof(FieldV2SilentDriftLfsGearTab),
                            prefix: nameof(PreAskToStore), prefixPriority: Priority.First,
                            label: "LFS InspectorTabs GearTab.AskToStore sync"))
                    {
                        patched++;
                    }
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}lazyfridaystudio.uirethemed.inspectortabs: patched {patched}/1 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "lazyfridaystudio.uirethemed.inspectortabs init failed: " + ex);
            }
        }

        private static bool PreAskToStore(Pawn __0, Thing __1, object __2, object __3, bool __4)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand)
                return true;
            if (__0 == null || __1 == null || __3 == null)
                return false;

            Pawn pawn = __0;
            Thing thing = __1;
            int fromInt = __2 != null ? Convert.ToInt32(__2) : GearPlaceInventory;
            string ask = fMoveAsk.GetValue(__3) as string;
            var askStorage = fMoveAskStorage.GetValue(__3) as ISlotGroupParent;
            var target = (LocalTargetInfo)fMoveTarget.GetValue(__3);
            IntVec3 cell = target.Cell;
            bool queue = __4;

            Find.WindowStack.Add(new Dialog_MessageBox(ask, "Yes".Translate(), () =>
            {
                Map map = pawn.Map;
                if (map == null || mWhereHeld.Invoke(null, new object[] { pawn, thing }) == null)
                    return;
                if (map.haulDestinationManager?.SlotGroupAt(cell)?.parent != askStorage)
                    return;

                Action dispatch = () => SyncConfirmAskToStore(pawn, thing, cell, queue);
                if (fromInt == GearPlaceInventory || !ModsConfig.BiotechActive
                    || !MechanitorUtility.TryConfirmBandwidthLossFromDroppingThing(pawn, thing, dispatch))
                {
                    dispatch();
                }
            }, "No".Translate()));
            return false;
        }

        private static void SyncConfirmAskToStore(Pawn pawn, Thing thing, IntVec3 cell, bool queue)
        {
            if (pawn == null || thing == null || pawn.Destroyed || thing.Destroyed || !pawn.Spawned)
                return;
            Map map = pawn.Map;
            if (map == null)
                return;
            if (mWhereHeld?.Invoke(null, new object[] { pawn, thing }) == null)
                return;
            var storage = map.haulDestinationManager?.SlotGroupAt(cell)?.parent;
            var filter = storage?.GetStoreSettings()?.filter;
            if (filter == null)
                return;
            var def = thing.GetInnerIfMinified()?.def;
            if (def != null)
                filter.SetAllow(def, allow: true);

            object move2 = mMapMove?.Invoke(null, new object[] { pawn, thing, cell });
            if (move2 == null)
                return;
            int kind = Convert.ToInt32(fMoveKind.GetValue(move2));
            if (kind != GearMoveKindStore)
                return;
            var carryDef = fCarryGearDef?.GetValue(null) as JobDef;
            if (carryDef == null)
                return;
            var tgt = (LocalTargetInfo)fMoveTarget.GetValue(move2);
            int cnt = (int)fMoveCount.GetValue(move2);
            Job job = JobMaker.MakeJob(carryDef, thing, tgt);
            job.count = Mathf.Max(1, cnt);
            job.haulMode = HaulMode.ToCellStorage;
            pawn.jobs?.TryTakeOrderedJob(job, JobTag.Misc, queue);
        }
    }

    // =========================================================================
    // 18. wailor.jettisoncorpses — WorkGiver_Jettison.TryFindEdge bypasses
    //     edgeCache in MP and calls JettisonUtility.TryFindEdgeCell directly
    // =========================================================================
    [MpCompatFor("wailor.jettisoncorpses")]
    public class FieldV2SilentDriftJettisonCorpses
    {
        private delegate bool TryFindEdgeCellDel(Pawn pawn, IntVec3 start, Danger maxDanger, out IntVec3 edge, out IntVec3 space);
        private static TryFindEdgeCellDel tryFindEdgeCell;

        public FieldV2SilentDriftJettisonCorpses(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var wgType = AccessTools.TypeByName("JettisonCorpses.WorkGiver_Jettison");
                var utilType = AccessTools.TypeByName("JettisonCorpses.JettisonUtility");
                if (wgType != null && utilType != null)
                {
                    var mDirect = AccessTools.DeclaredMethod(utilType, "TryFindEdgeCell",
                        new[] { typeof(Pawn), typeof(IntVec3), typeof(Danger), typeof(IntVec3).MakeByRefType(), typeof(IntVec3).MakeByRefType() });
                    var mTryFindEdge = AccessTools.DeclaredMethod(wgType, "TryFindEdge",
                        new[] { typeof(Pawn), typeof(Thing), typeof(IntVec3).MakeByRefType(), typeof(IntVec3).MakeByRefType() });
                    if (mDirect != null && mTryFindEdge != null)
                    {
                        tryFindEdgeCell = (TryFindEdgeCellDel)Delegate.CreateDelegate(typeof(TryFindEdgeCellDel), mDirect);
                        if (Track2SMF.Patch(mTryFindEdge, typeof(FieldV2SilentDriftJettisonCorpses),
                            prefix: nameof(PreTryFindEdge), prefixPriority: Priority.First,
                            label: "JettisonCorpses WorkGiver_Jettison.TryFindEdge bypass"))
                        {
                            patched++;
                        }
                    }
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}wailor.jettisoncorpses: patched {patched}/1 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "wailor.jettisoncorpses init failed: " + ex);
            }
        }

        private static bool PreTryFindEdge(Pawn pawn, Thing corpse, ref IntVec3 edge, ref IntVec3 space, ref bool __result)
        {
            if (!MP.IsInMultiplayer || tryFindEdgeCell == null)
                return true;
            if (pawn == null || corpse == null)
            {
                edge = IntVec3.Invalid;
                space = IntVec3.Invalid;
                __result = false;
                return false;
            }
            __result = tryFindEdgeCell(pawn, corpse.Position, pawn.NormalMaxDanger(), out edge, out space);
            return false;
        }
    }

    // =========================================================================
    // 19. chaotic.rvinterior — LordJob_PrepareInteriorCaravan Start & Send
    //     multifaction Faction.OfPlayer fix + ExposeData lastSourceRefresh
    // =========================================================================
    [MpCompatFor("chaotic.rvinterior")]
    public class FieldV2SilentDriftRvInterior
    {
        private static FieldInfo fVehicles;
        private static FieldInfo fLastSourceRefresh;

        private static readonly MethodInfo MResolveStartFaction =
            AccessTools.Method(typeof(FieldV2SilentDriftRvInterior), nameof(ResolveStartFaction), new[] { typeof(IList) });
        private static readonly MethodInfo MResolveSendFaction =
            AccessTools.Method(typeof(FieldV2SilentDriftRvInterior), nameof(ResolveSendFaction), new[] { typeof(LordJob) });

        public FieldV2SilentDriftRvInterior(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2SilentDriftRvInterior);
                int patched = 0;
                var ljType = AccessTools.TypeByName("VehicleInteriorFramework.LordJob_PrepareInteriorCaravan");
                if (ljType != null)
                {
                    fVehicles = AccessTools.DeclaredField(ljType, "vehicles");
                    fLastSourceRefresh = AccessTools.DeclaredField(ljType, "lastSourceRefresh");

                    var mStart = AccessTools.DeclaredMethod(ljType, "Start");
                    var mSend = AccessTools.DeclaredMethod(ljType, "Send", Type.EmptyTypes);
                    var mExpose = AccessTools.DeclaredMethod(ljType, "ExposeData", Type.EmptyTypes);

                    if (Track2SMF.Patch(mStart, me, transpiler: nameof(TranspileStart),
                        label: "RVInterior LordJob_PrepareInteriorCaravan.Start faction"))
                        patched++;
                    if (Track2SMF.Patch(mSend, me, transpiler: nameof(TranspileSend),
                        label: "RVInterior LordJob_PrepareInteriorCaravan.Send faction"))
                        patched++;
                    if (fLastSourceRefresh != null && Track2SMF.Patch(mExpose, me, postfix: nameof(PostExposeData),
                        label: "RVInterior LordJob_PrepareInteriorCaravan.ExposeData lastSourceRefresh"))
                        patched++;
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}chaotic.rvinterior: patched {patched}/3 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "chaotic.rvinterior init failed: " + ex);
            }
        }

        public static Faction ResolveStartFaction(IList vehicles)
        {
            if (MP.IsInMultiplayer && vehicles != null && vehicles.Count > 0 && vehicles[0] is Thing t && t.Faction != null)
                return t.Faction;
            return Faction.OfPlayer;
        }

        public static Faction ResolveSendFaction(LordJob job)
        {
            if (!MP.IsInMultiplayer || job == null)
                return Faction.OfPlayer;
            if (job.lord?.faction != null)
                return job.lord.faction;
            if (fVehicles?.GetValue(job) is IList vehicles && vehicles.Count > 0 && vehicles[0] is Thing t && t.Faction != null)
                return t.Faction;
            return Faction.OfPlayer;
        }

        private static IEnumerable<CodeInstruction> TranspileStart(IEnumerable<CodeInstruction> instructions)
        {
            int count = 0;
            foreach (var ci in instructions)
            {
                if (FieldV2SilentDriftUtil.MOfPlayer != null && ci.Calls(FieldV2SilentDriftUtil.MOfPlayer))
                {
                    count++;
                    yield return new CodeInstruction(OpCodes.Ldarg_1) { labels = ci.labels, blocks = ci.blocks };
                    yield return new CodeInstruction(OpCodes.Call, MResolveStartFaction);
                }
                else
                {
                    yield return ci;
                }
            }
            if (count == 0)
                Log.Warning(FieldV2SilentDriftUtil.Tag + "LordJob_PrepareInteriorCaravan.Start: transpiler matched 0 Faction.get_OfPlayer calls.");
        }

        private static IEnumerable<CodeInstruction> TranspileSend(IEnumerable<CodeInstruction> instructions)
        {
            int count = 0;
            foreach (var ci in instructions)
            {
                if (FieldV2SilentDriftUtil.MOfPlayer != null && ci.Calls(FieldV2SilentDriftUtil.MOfPlayer))
                {
                    count++;
                    yield return new CodeInstruction(OpCodes.Ldarg_0) { labels = ci.labels, blocks = ci.blocks };
                    yield return new CodeInstruction(OpCodes.Call, MResolveSendFaction);
                }
                else
                {
                    yield return ci;
                }
            }
            if (count == 0)
                Log.Warning(FieldV2SilentDriftUtil.Tag + "LordJob_PrepareInteriorCaravan.Send: transpiler matched 0 Faction.get_OfPlayer calls.");
        }

        private static void PostExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            FieldV2SilentDriftUtil.ScribeInt(__instance, fLastSourceRefresh, "mp_vifLastSourceRefresh", -999);
        }
    }

    // =========================================================================
    // 20. oels.vehiclemapframework — CompVehicleSeat boarding float-menu action
    //     and disembark gizmo action synced cleanly
    // =========================================================================
    [MpCompatFor("oels.vehiclemapframework")]
    public class FieldV2SilentDriftVmfSeat
    {
        private static Type tVehicleRoleHandler;
        private static Type tVehicleResMgr;
        private static Type tCmdActionPawnDrawer;
        private static MethodInfo mIsVehicleMapOf;
        private static FieldInfo fVehicleHandlers;
        private static FieldInfo fHandlerUniqueId;
        private static FieldInfo fHandlerThingOwner;
        private static FieldInfo fBoardAcrossMapsJobDef;
        private static FieldInfo fCmdPawn;
        private static MethodInfo mGiveLoadJob;
        private static MethodInfo mDisembarkPawn;
        private static MethodInfo mReserveHandler;

        public FieldV2SilentDriftVmfSeat(ModContentPack mod)
        {
            try
            {
                MP.RegisterSyncMethod(typeof(FieldV2SilentDriftVmfSeat), nameof(SyncBoardSeat));
                MP.RegisterSyncMethod(typeof(FieldV2SilentDriftVmfSeat), nameof(SyncDisembarkSeatPawn));

                var me = typeof(FieldV2SilentDriftVmfSeat);
                int patched = 0;

                var tCompVehicleSeat = AccessTools.TypeByName("VehicleMapFramework.CompVehicleSeat");
                var tVmu = AccessTools.TypeByName("VehicleMapFramework.VehicleMapUtility");
                var tVpm = AccessTools.TypeByName("VehicleMapFramework.VehiclePawnWithMap");
                var tVmfDefOf = AccessTools.TypeByName("VehicleMapFramework.VMF_DefOf");
                var tVehiclePawn = AccessTools.TypeByName("Vehicles.VehiclePawn");
                tVehicleRoleHandler = AccessTools.TypeByName("Vehicles.VehicleRoleHandler");
                tVehicleResMgr = AccessTools.TypeByName("Vehicles.VehicleReservationManager");
                var tHandlerRes = AccessTools.TypeByName("Vehicles.VehicleHandlerReservation");
                tCmdActionPawnDrawer = AccessTools.TypeByName("Vehicles.Command_ActionPawnDrawer");

                if (tCompVehicleSeat != null && tVmu != null && tVpm != null && tVmfDefOf != null
                    && tVehiclePawn != null && tVehicleRoleHandler != null)
                {
                    mIsVehicleMapOf = AccessTools.DeclaredMethod(tVmu, "IsVehicleMapOf", new[] { typeof(Map), tVpm.MakeByRefType() });
                    fVehicleHandlers = AccessTools.Field(tVehiclePawn, "handlers");
                    fHandlerUniqueId = AccessTools.Field(tVehicleRoleHandler, "uniqueID");
                    fHandlerThingOwner = AccessTools.Field(tVehicleRoleHandler, "thingOwner");
                    fBoardAcrossMapsJobDef = AccessTools.Field(tVmfDefOf, "VMF_BoardAcrossMaps");
                    mGiveLoadJob = AccessTools.DeclaredMethod(tVehiclePawn, "GiveLoadJob", new[] { typeof(Pawn), tVehicleRoleHandler });
                    mDisembarkPawn = AccessTools.DeclaredMethod(tVehiclePawn, "DisembarkPawn", new[] { typeof(Pawn) });

                    if (tVehicleResMgr != null && tHandlerRes != null)
                    {
                        var openReserve = tVehicleResMgr.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                            .FirstOrDefault(m => m.Name == "Reserve" && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 2);
                        if (openReserve != null)
                            mReserveHandler = openReserve.MakeGenericMethod(tVehicleRoleHandler, tHandlerRes);
                    }

                    if (tCmdActionPawnDrawer != null)
                        fCmdPawn = AccessTools.Field(tCmdActionPawnDrawer, "pawn");

                    var mFloatMenu = AccessTools.DeclaredMethod(tCompVehicleSeat, "CompFloatMenuOptions", new[] { typeof(Pawn) });
                    if (mIsVehicleMapOf != null && fVehicleHandlers != null && fHandlerUniqueId != null
                        && fBoardAcrossMapsJobDef != null && mGiveLoadJob != null
                        && Track2SMF.Patch(mFloatMenu, me, postfix: nameof(PostCompFloatMenuOptions),
                            label: "VMF CompVehicleSeat.CompFloatMenuOptions sync"))
                    {
                        patched++;
                    }

                    var mGizmos = AccessTools.DeclaredMethod(tCompVehicleSeat, "CompGetGizmosExtra", Type.EmptyTypes);
                    if (mIsVehicleMapOf != null && mDisembarkPawn != null && tCmdActionPawnDrawer != null && fCmdPawn != null
                        && Track2SMF.Patch(mGizmos, me, postfix: nameof(PostCompGetGizmosExtra),
                            label: "VMF CompVehicleSeat.CompGetGizmosExtra sync"))
                    {
                        patched++;
                    }
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}oels.vehiclemapframework: patched {patched}/2 CompVehicleSeat targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "oels.vehiclemapframework init failed: " + ex);
            }
        }

        private static object ResolveVehicleFromMap(Map map)
        {
            if (map == null || mIsVehicleMapOf == null)
                return null;
            object[] args = new object[] { map, null };
            bool ok = (bool)mIsVehicleMapOf.Invoke(null, args);
            return ok ? args[1] : null;
        }

        private static object FindCapturedRoleHandler(object root, int depth = 0)
        {
            if (root == null || depth > 6 || tVehicleRoleHandler == null)
                return null;
            var t = root.GetType();
            if (tVehicleRoleHandler.IsAssignableFrom(t))
                return root;
            if (t.IsPrimitive || t == typeof(string) || t.IsEnum)
                return null;
            var fields = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < fields.Length; i++)
            {
                var ft = fields[i].FieldType;
                if (ft.IsPrimitive || ft == typeof(string) || ft.IsEnum)
                    continue;
                if (tVehicleRoleHandler.IsAssignableFrom(ft))
                {
                    var val = fields[i].GetValue(root);
                    if (val != null)
                        return val;
                }
                else if (ft.Name.Contains("<>") || ft.Name.Contains("DisplayClass") || ft.Name.Contains("AnonymousType"))
                {
                    var nested = fields[i].GetValue(root);
                    var found = FindCapturedRoleHandler(nested, depth + 1);
                    if (found != null)
                        return found;
                }
            }
            return null;
        }

        private static IEnumerable<FloatMenuOption> PostCompFloatMenuOptions(IEnumerable<FloatMenuOption> __result, ThingComp __instance, Pawn selPawn)
        {
            if (!MP.IsInMultiplayer || __result == null || __instance?.parent == null || selPawn == null)
                return __result;

            var list = __result.ToList();
            Thing seatParent = __instance.parent;
            for (int i = 0; i < list.Count; i++)
            {
                var opt = list[i];
                if (opt == null || opt.Disabled || opt.action == null)
                    continue;
                var handler = FindCapturedRoleHandler(opt.action.Target);
                if (handler == null)
                    continue;
                int handlerId = (int)fHandlerUniqueId.GetValue(handler);
                int selPawnId = selPawn.thingIDNumber;
                opt.action = () => SyncBoardSeat(seatParent, selPawnId, handlerId);
            }
            return list;
        }

        private static IEnumerable<Gizmo> PostCompGetGizmosExtra(IEnumerable<Gizmo> __result, ThingComp __instance)
        {
            if (!MP.IsInMultiplayer || __result == null || __instance?.parent == null)
                return __result;

            var list = __result.ToList();
            Thing seatParent = __instance.parent;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is Command_Action ca && tCmdActionPawnDrawer.IsInstanceOfType(ca) && ca.action != null)
                {
                    var pawn = fCmdPawn.GetValue(ca) as Pawn;
                    if (pawn != null)
                    {
                        int pawnId = pawn.thingIDNumber;
                        ca.action = () => SyncDisembarkSeatPawn(seatParent, pawnId);
                    }
                }
            }
            return list;
        }

        private static void SyncBoardSeat(Thing seatParent, int selPawnId, int handlerUniqueId)
        {
            if (seatParent == null || seatParent.Destroyed || !seatParent.Spawned || selPawnId < 0)
                return;
            var vehicle = ResolveVehicleFromMap(seatParent.Map);
            if (vehicle == null)
                return;
            // Council Seat 2 MEDIUM: locate selPawn by thingIDNumber across both interior (seatParent.Map)
            // and exterior (vehicle.Map) maps so cross-map boarding from the ground never throws SyncMethod map mismatch.
            Pawn selPawn = FindSpawnedPawnById(seatParent.Map, selPawnId);
            if (selPawn == null && vehicle is Thing vThing && vThing.Map != null && vThing.Map != seatParent.Map)
                selPawn = FindSpawnedPawnById(vThing.Map, selPawnId);
            if (selPawn == null || selPawn.Destroyed || !selPawn.Spawned)
                return;
            var handlers = fVehicleHandlers?.GetValue(vehicle) as IList;
            if (handlers == null)
                return;
            object matchedHandler = null;
            for (int i = 0; i < handlers.Count; i++)
            {
                var h = handlers[i];
                if (h != null && (int)fHandlerUniqueId.GetValue(h) == handlerUniqueId)
                {
                    matchedHandler = h;
                    break;
                }
            }
            if (matchedHandler == null)
                return;
            var jobDef = fBoardAcrossMapsJobDef?.GetValue(null) as JobDef;
            if (jobDef == null)
                return;

            Job job = JobMaker.MakeJob(jobDef, seatParent);
            mGiveLoadJob.Invoke(vehicle, new object[] { selPawn, matchedHandler });
            selPawn.jobs?.TryTakeOrderedJob(job, JobTag.DraftedOrder);
            if (selPawn.Spawned && mReserveHandler != null && tVehicleResMgr != null && vehicle is Thing vt && vt.Map != null)
            {
                var resMgr = vt.Map.GetComponent(tVehicleResMgr);
                if (resMgr != null && selPawn.CurJob != null)
                    mReserveHandler.Invoke(resMgr, new object[] { vehicle, selPawn, selPawn.CurJob, matchedHandler });
            }
        }

        private static Pawn FindSpawnedPawnById(Map map, int pawnId)
        {
            var list = map?.mapPawns?.AllPawnsSpawned;
            if (list == null)
                return null;
            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (p != null && !p.Destroyed && p.thingIDNumber == pawnId)
                    return p;
            }
            return null;
        }

        private static void SyncDisembarkSeatPawn(Thing seatParent, int pawnThingId)
        {
            if (seatParent == null || seatParent.Destroyed || !seatParent.Spawned || pawnThingId < 0)
                return;
            var vehicle = ResolveVehicleFromMap(seatParent.Map);
            if (vehicle == null)
                return;
            // Locate pawn by thingIDNumber inside this vehicle's handlers so SyncMethod never sees cross-map Thing args.
            Pawn pawn = null;
            if (fVehicleHandlers?.GetValue(vehicle) is IList handlers && fHandlerThingOwner != null)
            {
                for (int i = 0; i < handlers.Count && pawn == null; i++)
                {
                    if (handlers[i] != null && fHandlerThingOwner.GetValue(handlers[i]) is ThingOwner<Pawn> owner)
                    {
                        for (int j = 0; j < owner.Count; j++)
                        {
                            var p = owner[j];
                            if (p != null && !p.Destroyed && p.thingIDNumber == pawnThingId)
                            {
                                pawn = p;
                                break;
                            }
                        }
                    }
                }
            }
            if (pawn == null)
                return;
            pawn.GetCaravan()?.RemovePawn(pawn);
            if (Find.WorldPawns != null && Find.WorldPawns.Contains(pawn))
                Find.WorldPawns.RemovePawn(pawn);
            mDisembarkPawn.Invoke(vehicle, new object[] { pawn });
        }
    }

    // =========================================================================
    // 21. lee4733.tyranid — CompTyrannofexRuptureCannon deterministic DrawPos
    //     in all 6 aiming/muzzle methods + PostExposeData nextThinDamageTickByThingId
    // =========================================================================
    [MpCompatFor("lee4733.tyranid")]
    public class FieldV2SilentDriftTyranidRuptureCannon
    {
        private static FieldInfo fNextThinDamageTick;
        private static readonly ConditionalWeakTable<object, Dictionary<int, int>> LoadedThinDamage =
            new ConditionalWeakTable<object, Dictionary<int, int>>();

        public FieldV2SilentDriftTyranidRuptureCannon(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2SilentDriftTyranidRuptureCannon);
                int patched = 0;
                var compType = AccessTools.TypeByName("Tyranid_Tyrannofex.CompTyrannofexRuptureCannon");
                var propsType = AccessTools.TypeByName("Tyranid_Tyrannofex.CompProperties_TyrannofexRuptureCannon");
                if (compType != null)
                {
                    fNextThinDamageTick = AccessTools.DeclaredField(compType, "nextThinDamageTickByThingId");

                    var mTracked = AccessTools.DeclaredMethod(compType, "TryGetTrackedTargetPosition", new[] { typeof(Vector3).MakeByRefType() });
                    var mRoll = AccessTools.DeclaredMethod(compType, "RollGuidedAimOffset", new[] { typeof(Pawn), typeof(Vector3), typeof(Verb) });
                    var mBeam = AccessTools.DeclaredMethod(compType, "UpdateBeamGeometryTowardWorldPosition", new[] { typeof(Pawn), typeof(Vector3) });
                    var mWarmup = AccessTools.DeclaredMethod(compType, "UpdateWarmupFacing", new[] { typeof(Pawn) });
                    var mMuzzle = AccessTools.DeclaredMethod(compType, "GetMuzzlePos", new[] { typeof(Pawn), typeof(Rot4) });
                    var mMuzzleFor = propsType == null ? null : AccessTools.DeclaredMethod(compType, "GetMuzzlePosFor", new[] { typeof(Pawn), propsType, typeof(Rot4) });
                    var mExpose = AccessTools.DeclaredMethod(compType, "PostExposeData", Type.EmptyTypes);

                    if (Track2SMF.Patch(mTracked, me, transpiler: nameof(TranspileDrawPosTracked), label: "Tyrannofex TryGetTrackedTargetPosition")) patched++;
                    if (Track2SMF.Patch(mRoll, me, transpiler: nameof(TranspileDrawPosRoll), label: "Tyrannofex RollGuidedAimOffset")) patched++;
                    if (Track2SMF.Patch(mBeam, me, transpiler: nameof(TranspileDrawPosBeam), label: "Tyrannofex UpdateBeamGeometryTowardWorldPosition")) patched++;
                    if (Track2SMF.Patch(mWarmup, me, transpiler: nameof(TranspileDrawPosWarmup), label: "Tyrannofex UpdateWarmupFacing")) patched++;
                    if (Track2SMF.Patch(mMuzzle, me, transpiler: nameof(TranspileDrawPosMuzzle), label: "Tyrannofex GetMuzzlePos")) patched++;
                    if (Track2SMF.Patch(mMuzzleFor, me, transpiler: nameof(TranspileDrawPosMuzzleFor), label: "Tyrannofex GetMuzzlePosFor")) patched++;
                    if (fNextThinDamageTick != null && Track2SMF.Patch(mExpose, me, postfix: nameof(PostExposeData),
                        label: "Tyrannofex PostExposeData nextThinDamageTickByThingId")) patched++;
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}lee4733.tyranid (RuptureCannon): patched {patched}/7 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "lee4733.tyranid (RuptureCannon) init failed: " + ex);
            }
        }

        private static IEnumerable<CodeInstruction> TranspileDrawPosTracked(IEnumerable<CodeInstruction> instr)
            => FieldV2SilentDriftUtil.ReplaceDrawPos(instr, "Tyrannofex.TryGetTrackedTargetPosition");
        private static IEnumerable<CodeInstruction> TranspileDrawPosRoll(IEnumerable<CodeInstruction> instr)
            => FieldV2SilentDriftUtil.ReplaceDrawPos(instr, "Tyrannofex.RollGuidedAimOffset");
        private static IEnumerable<CodeInstruction> TranspileDrawPosBeam(IEnumerable<CodeInstruction> instr)
            => FieldV2SilentDriftUtil.ReplaceDrawPos(instr, "Tyrannofex.UpdateBeamGeometryTowardWorldPosition");
        private static IEnumerable<CodeInstruction> TranspileDrawPosWarmup(IEnumerable<CodeInstruction> instr)
            => FieldV2SilentDriftUtil.ReplaceDrawPos(instr, "Tyrannofex.UpdateWarmupFacing");
        private static IEnumerable<CodeInstruction> TranspileDrawPosMuzzle(IEnumerable<CodeInstruction> instr)
            => FieldV2SilentDriftUtil.ReplaceDrawPos(instr, "Tyrannofex.GetMuzzlePos");
        private static IEnumerable<CodeInstruction> TranspileDrawPosMuzzleFor(IEnumerable<CodeInstruction> instr)
            => FieldV2SilentDriftUtil.ReplaceDrawPos(instr, "Tyrannofex.GetMuzzlePosFor");

        private static void PostExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || fNextThinDamageTick == null)
                return;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                var dict = fNextThinDamageTick.GetValue(__instance) as Dictionary<int, int>;
                Scribe_Collections.Look(ref dict, "mp_tyrNextThinDamageTick", LookMode.Value, LookMode.Value);
            }
            else if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                Dictionary<int, int> loaded = null;
                Scribe_Collections.Look(ref loaded, "mp_tyrNextThinDamageTick", LookMode.Value, LookMode.Value);
                if (loaded != null)
                {
                    LoadedThinDamage.Remove(__instance);
                    LoadedThinDamage.Add(__instance, loaded);
                }
            }
            else if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                // Original PostExposeData unconditionally wipes nextThinDamageTickByThingId in PostLoadInit; restore saved entries here.
                if (LoadedThinDamage.TryGetValue(__instance, out var loaded))
                {
                    LoadedThinDamage.Remove(__instance);
                    fNextThinDamageTick.SetValue(__instance, loaded);
                }
            }
        }
    }

    // =========================================================================
    // 22. shengchipangxieyaotuke.vehiclesatwork — WOR.Commute / WOR.Claims reset,
    //     WOR.Wheels.ExposeData timers, multifaction fixes in Wheels & Together
    // =========================================================================
    [MpCompatFor("shengchipangxieyaotuke.vehiclesatwork")]
    public class FieldV2SilentDriftVehiclesAtWork
    {
        private static FieldInfo fTransitMaps;
        private static FieldInfo fSeen;
        private static FieldInfo fHeld;
        private static FieldInfo fCooldown;
        private static FieldInfo fNextHaulPlan;
        private static FieldInfo fNextParkPlan;

        public FieldV2SilentDriftVehiclesAtWork(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2SilentDriftVehiclesAtWork);
                int patched = 0;

                var commuteType = AccessTools.TypeByName("WOR.Commute");
                var claimsType = AccessTools.TypeByName("WOR.Claims");
                var wheelsType = AccessTools.TypeByName("WOR.Wheels");
                var togetherType = AccessTools.TypeByName("WOR.Together");

                if (commuteType != null)
                {
                    fTransitMaps = AccessTools.DeclaredField(commuteType, "TransitMaps");
                    fSeen = AccessTools.DeclaredField(commuteType, "seen");
                    var mSaw = AccessTools.DeclaredMethod(commuteType, "Saw", new[] { typeof(Pawn), typeof(LocalTargetInfo) });
                    if (Track2SMF.Patch(mSaw, me, transpiler: nameof(TranspileCommuteSaw), label: "WOR Commute.Saw multifaction"))
                        patched++;
                }
                if (claimsType != null)
                    fHeld = AccessTools.DeclaredField(claimsType, "held");

                if (fTransitMaps != null || fSeen != null || fHeld != null)
                {
                    Track2SMF.RegisterReset(ResetStatics);
                    patched++;
                }

                if (wheelsType != null)
                {
                    fCooldown = AccessTools.DeclaredField(wheelsType, "cooldown");
                    fNextHaulPlan = AccessTools.DeclaredField(wheelsType, "nextHaulPlan");
                    fNextParkPlan = AccessTools.DeclaredField(wheelsType, "nextParkPlan");

                    var mExpose = AccessTools.DeclaredMethod(wheelsType, "ExposeData", Type.EmptyTypes);
                    if (Track2SMF.Patch(mExpose, me, postfix: nameof(PostWheelsExposeData), label: "WOR Wheels.ExposeData timers"))
                        patched++;

                    var mReady = AccessTools.DeclaredMethod(wheelsType, "Ready", new[] { typeof(Pawn) });
                    if (Track2SMF.Patch(mReady, me, transpiler: nameof(TranspileWheelsReady), label: "WOR Wheels.Ready multifaction"))
                        patched++;

                    var mNextLoad = AccessTools.DeclaredMethod(wheelsType, "NextLoad");
                    if (Track2SMF.Patch(mNextLoad, me, transpiler: nameof(TranspileWheelsNextLoad), label: "WOR Wheels.NextLoad multifaction"))
                        patched++;

                    // Refresh() uses a static lambda `(Pawn d) => ... || d.Faction != Faction.OfPlayer` in nested <>c.
                    int refreshPatched = 0;
                    var refreshTranspiler = new HarmonyMethod(me, nameof(TranspileWheelsRefreshLambda));
                    foreach (var nt in wheelsType.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        foreach (var m in nt.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                        {
                            if (m.IsAbstract || m.ContainsGenericParameters || m.GetMethodBody() == null)
                                continue;
                            var parms = m.GetParameters();
                            if (parms.Length != 1 || parms[0].ParameterType != typeof(Pawn) || m.ReturnType != typeof(bool))
                                continue;
                            try
                            {
                                var instrs = PatchProcessor.GetCurrentInstructions(m);
                                if (instrs.Any(ci => FieldV2SilentDriftUtil.MOfPlayer != null && ci.Calls(FieldV2SilentDriftUtil.MOfPlayer)))
                                {
                                    MpCompat.harmony.Patch(m, transpiler: refreshTranspiler);
                                    refreshPatched++;
                                }
                            }
                            catch { }
                        }
                    }
                    if (refreshPatched > 0)
                        patched += refreshPatched;
                    else
                        Log.Warning(FieldV2SilentDriftUtil.Tag + "WOR.Wheels.Refresh: could not locate drivers predicate lambda.");
                }

                if (togetherType != null)
                {
                    var mColonists = AccessTools.DeclaredMethod(togetherType, "Colonists", new[] { typeof(Map) });
                    if (Track2SMF.Patch(mColonists, me, prefix: nameof(PreTogetherColonists), prefixPriority: Priority.First,
                        label: "WOR Together.Colonists multifaction"))
                        patched++;
                }

                Log.Message($"{FieldV2SilentDriftUtil.Tag}shengchipangxieyaotuke.vehiclesatwork: patched {patched} targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "shengchipangxieyaotuke.vehiclesatwork init failed: " + ex);
            }
        }

        private static void ResetStatics()
        {
            Track2SMF.ClearFieldCollection(fTransitMaps, null);
            Track2SMF.ClearFieldCollection(fSeen, null);
            Track2SMF.ClearFieldCollection(fHeld, null);
        }

        private static void PostWheelsExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            FieldV2SilentDriftUtil.ScribeInt(__instance, fNextHaulPlan, "mp_worNextHaulPlan", 0);
            FieldV2SilentDriftUtil.ScribeInt(__instance, fNextParkPlan, "mp_worNextParkPlan", 0);
            if (fCooldown != null && fCooldown.GetValue(__instance) is Dictionary<int, int> cd)
            {
                if (Scribe.mode == LoadSaveMode.Saving)
                {
                    var copy = new Dictionary<int, int>(cd);
                    Scribe_Collections.Look(ref copy, "mp_worCooldown", LookMode.Value, LookMode.Value);
                }
                else if (Scribe.mode == LoadSaveMode.LoadingVars)
                {
                    Dictionary<int, int> loaded = null;
                    Scribe_Collections.Look(ref loaded, "mp_worCooldown", LookMode.Value, LookMode.Value);
                    cd.Clear();
                    if (loaded != null)
                    {
                        foreach (var kv in loaded)
                            cd[kv.Key] = kv.Value;
                    }
                }
            }
        }

        private static IEnumerable<CodeInstruction> TranspileCommuteSaw(IEnumerable<CodeInstruction> instr)
            => FieldV2SilentDriftUtil.ReplaceAfterThingFaction(instr, "WOR.Commute.Saw");

        private static IEnumerable<CodeInstruction> TranspileWheelsRefreshLambda(IEnumerable<CodeInstruction> instr)
            => FieldV2SilentDriftUtil.ReplaceAfterThingFaction(instr, "WOR.Wheels.Refresh.driversLambda");

        private static IEnumerable<CodeInstruction> TranspileWheelsReady(IEnumerable<CodeInstruction> instructions)
        {
            var list = new List<CodeInstruction>(instructions);
            int cmpCount = FieldV2SilentDriftUtil.RewriteAfterThingFactionComparisons(list);
            int argCount = 0;
            var result = new List<CodeInstruction>(list.Count + 2);
            for (int i = 0; i < list.Count; i++)
            {
                var ci = list[i];
                if (FieldV2SilentDriftUtil.MOfPlayer != null && ci.Calls(FieldV2SilentDriftUtil.MOfPlayer))
                {
                    argCount++;
                    result.Add(new CodeInstruction(OpCodes.Ldarg_1) { labels = ci.labels, blocks = ci.blocks });
                    result.Add(new CodeInstruction(OpCodes.Call, FieldV2SilentDriftUtil.MResolvePawnRealPlayerFaction));
                }
                else
                {
                    result.Add(ci);
                }
            }
            if (cmpCount == 0 || argCount == 0)
                Log.Warning($"{FieldV2SilentDriftUtil.Tag}WOR.Wheels.Ready: transpiler matched {cmpCount} comparison and {argCount} argument Faction.get_OfPlayer sites.");
            return result;
        }

        private static IEnumerable<CodeInstruction> TranspileWheelsNextLoad(IEnumerable<CodeInstruction> instructions)
        {
            int count = 0;
            foreach (var ci in instructions)
            {
                if (FieldV2SilentDriftUtil.MOfPlayer != null && ci.Calls(FieldV2SilentDriftUtil.MOfPlayer))
                {
                    count++;
                    yield return new CodeInstruction(OpCodes.Ldarg_2) { labels = ci.labels, blocks = ci.blocks };
                    yield return new CodeInstruction(OpCodes.Call, FieldV2SilentDriftUtil.MResolvePawnRealPlayerFaction);
                }
                else
                {
                    yield return ci;
                }
            }
            if (count == 0)
                Log.Warning(FieldV2SilentDriftUtil.Tag + "WOR.Wheels.NextLoad: transpiler matched 0 Faction.get_OfPlayer calls.");
        }

        private static bool PreTogetherColonists(Map map, ref IEnumerable<Pawn> __result)
        {
            if (!MP.IsInMultiplayer || map?.mapPawns == null)
                return true;
            var res = new List<Pawn>();
            var owner = map.ParentFaction;
            if (FieldV2NewModsUtil.IsRealPlayer(owner))
            {
                var owned = map.mapPawns.SpawnedPawnsInFaction(owner);
                for (int i = 0; i < owned.Count; i++)
                {
                    var p = owned[i];
                    if (p != null && p.HostFaction == null && p.RaceProps != null && p.RaceProps.Humanlike && !p.IsSlave && !p.IsSubhuman)
                        res.Add(p);
                }
            }
            else
            {
                var all = map.mapPawns.AllPawnsSpawned;
                for (int i = 0; i < all.Count; i++)
                {
                    var p = all[i];
                    if (p != null && !p.IsPrisoner && FieldV2NewModsUtil.IsRealPlayer(p.Faction) && p.HostFaction == null && p.RaceProps != null && p.RaceProps.Humanlike && !p.IsSlave && !p.IsSubhuman)
                        res.Add(p);
                }
            }
            __result = res;
            return false;
        }
    }

    // =========================================================================
    // 23. tarantio85.medievalsonganddance — Building_BandSpot.BandSoundTick
    //     audio/sim decoupling + BandSpot/DanceSpot/TavernGuests multifaction +
    //     DanceSpot.ThrowCoin deterministic DrawPos
    // =========================================================================
    [MpCompatFor("tarantio85.medievalsonganddance")]
    public class FieldV2SilentDriftMedievalSongAndDance
    {
        private static MethodInfo mTidyInstruments;
        private static MethodInfo mCheckEncore;
        private static MethodInfo mWatchGuests;
        private static MethodInfo mEndSessionIfOver;
        private static MethodInfo mTrySummonAssigned;
        private static MethodInfo mStopBandSound;
        private static MethodInfo mEmptyTipBowl;
        private static MethodInfo mUpdateForm;
        private static MethodInfo mInAudienceArea;
        private static PropertyInfo pEnsembleComplete;
        private static PropertyInfo pVolumeVersion;
        private static PropertyInfo pBandVolumeFactor;
        private static PropertyInfo pAverageArtistic;
        private static PropertyInfo pBandCenter;
        private static PropertyInfo pExt;

        private static FieldInfo fCollectedTips;
        private static FieldInfo fBowlSilver;
        private static FieldInfo fBandSustainer;
        private static FieldInfo fBandSustainerVersion;
        private static FieldInfo fBandTier;
        private static FieldInfo fBandStartSeconds;
        private static FieldInfo fBreakStartSeconds;
        private static FieldInfo fBreakEndSeconds;
        private static FieldInfo fLastBandSound;
        private static FieldInfo fFormSongIndex;

        private static FieldInfo fExtSongTiers;
        private static FieldInfo fTierSound;
        private static FieldInfo fTierMinArtistic;
        private static FieldInfo fTierSongLength;
        private static FieldInfo fTierTambourineSound;
        private static PropertyInfo pTierTambourineVersion;

        private static MethodInfo mTambourineDancerNear;
        private static PropertyInfo pRealTempoPitch;
        private static MethodInfo mKeepRealTempo;

        private static readonly MethodInfo MPlayerFactionForMap =
            AccessTools.Method(typeof(PlayerFactionForTick), nameof(PlayerFactionForTick.ForMap), new[] { typeof(Map) });

        public FieldV2SilentDriftMedievalSongAndDance(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2SilentDriftMedievalSongAndDance);
                int patched = 0;

                var bandType = AccessTools.TypeByName("Minstrels.Building_BandSpot");
                var extType = AccessTools.TypeByName("Minstrels.BandSpotExtension");
                var tierType = AccessTools.TypeByName("Minstrels.SongTier");
                var musicUtilType = AccessTools.TypeByName("Minstrels.MusicUtility");
                var tavernType = AccessTools.TypeByName("Minstrels.TavernGuests");
                var danceType = AccessTools.TypeByName("Dancers.Building_DanceSpot");

                if (bandType != null && extType != null && tierType != null && musicUtilType != null)
                {
                    mTidyInstruments = AccessTools.DeclaredMethod(bandType, "TidyInstruments", Type.EmptyTypes);
                    mCheckEncore = AccessTools.DeclaredMethod(bandType, "CheckEncore", Type.EmptyTypes);
                    mWatchGuests = AccessTools.DeclaredMethod(bandType, "WatchGuests", Type.EmptyTypes);
                    mEndSessionIfOver = AccessTools.DeclaredMethod(bandType, "EndSessionIfOver", Type.EmptyTypes);
                    mTrySummonAssigned = AccessTools.DeclaredMethod(bandType, "TrySummonAssigned", Type.EmptyTypes);
                    mStopBandSound = AccessTools.DeclaredMethod(bandType, "StopBandSound", Type.EmptyTypes);
                    mEmptyTipBowl = AccessTools.DeclaredMethod(bandType, "EmptyTipBowl", Type.EmptyTypes);
                    mUpdateForm = AccessTools.DeclaredMethod(bandType, "UpdateForm", Type.EmptyTypes);
                    mInAudienceArea = AccessTools.DeclaredMethod(bandType, "InAudienceArea", new[] { typeof(IntVec3) });

                    pEnsembleComplete = AccessTools.Property(bandType, "EnsembleComplete");
                    pVolumeVersion = AccessTools.Property(bandType, "VolumeVersion");
                    pBandVolumeFactor = AccessTools.Property(bandType, "BandVolumeFactor");
                    pAverageArtistic = AccessTools.Property(bandType, "AverageArtistic");
                    pBandCenter = AccessTools.Property(bandType, "BandCenter");
                    pExt = AccessTools.Property(bandType, "Ext");

                    fCollectedTips = AccessTools.DeclaredField(bandType, "collectedTips");
                    fBowlSilver = AccessTools.DeclaredField(bandType, "bowlSilver");
                    fBandSustainer = AccessTools.DeclaredField(bandType, "bandSustainer");
                    fBandSustainerVersion = AccessTools.DeclaredField(bandType, "bandSustainerVersion");
                    fBandTier = AccessTools.DeclaredField(bandType, "bandTier");
                    fBandStartSeconds = AccessTools.DeclaredField(bandType, "bandStartSeconds");
                    fBreakStartSeconds = AccessTools.DeclaredField(bandType, "breakStartSeconds");
                    fBreakEndSeconds = AccessTools.DeclaredField(bandType, "breakEndSeconds");
                    fLastBandSound = AccessTools.DeclaredField(bandType, "lastBandSound");
                    fFormSongIndex = AccessTools.DeclaredField(bandType, "formSongIndex");

                    fExtSongTiers = AccessTools.DeclaredField(extType, "songTiers");
                    fTierSound = AccessTools.DeclaredField(tierType, "sound");
                    fTierMinArtistic = AccessTools.DeclaredField(tierType, "minArtistic");
                    fTierSongLength = AccessTools.DeclaredField(tierType, "songLengthSeconds");
                    fTierTambourineSound = AccessTools.DeclaredField(tierType, "tambourineSound");
                    pTierTambourineVersion = AccessTools.Property(tierType, "TambourineVersion");

                    mTambourineDancerNear = AccessTools.DeclaredMethod(musicUtilType, "TambourineDancerNear", new[] { typeof(Map), typeof(IntVec3) });
                    pRealTempoPitch = AccessTools.Property(musicUtilType, "RealTempoPitch");
                    mKeepRealTempo = AccessTools.DeclaredMethod(musicUtilType, "KeepRealTempo", new[] { typeof(Sustainer) });

                    var mBandTick = AccessTools.DeclaredMethod(bandType, "BandSoundTick", Type.EmptyTypes);
                    if (mTidyInstruments != null && mCheckEncore != null && mWatchGuests != null
                        && mEndSessionIfOver != null && mTrySummonAssigned != null && mStopBandSound != null
                        && mEmptyTipBowl != null && mUpdateForm != null && pEnsembleComplete != null
                        && pExt != null && fBandTier != null && fBandSustainer != null
                        && fBandStartSeconds != null && fBreakStartSeconds != null && fBreakEndSeconds != null
                        && fLastBandSound != null && fFormSongIndex != null && fExtSongTiers != null
                        && fTierSound != null && fTierMinArtistic != null && fTierSongLength != null
                        && Track2SMF.Patch(mBandTick, me, prefix: nameof(PreBandSoundTick), prefixPriority: Priority.First,
                            label: "MSD Building_BandSpot.BandSoundTick decouple"))
                    {
                        patched++;
                    }

                    var mTryEncore = AccessTools.DeclaredMethod(bandType, "TryEncore", new[] { typeof(bool) });
                    if (Track2SMF.Patch(mTryEncore, me, transpiler: nameof(TranspileBandTryEncore),
                        label: "MSD Building_BandSpot.TryEncore faction"))
                        patched++;
                    if (Track2SMF.Patch(mTidyInstruments, me, transpiler: nameof(TranspileBandTidyInstruments),
                        label: "MSD Building_BandSpot.TidyInstruments faction"))
                        patched++;
                }

                if (danceType != null)
                {
                    var mThrowCoin = AccessTools.DeclaredMethod(danceType, "ThrowCoin", new[] { typeof(Pawn), typeof(int) });
                    var mPlaceCarpet = AccessTools.DeclaredMethod(danceType, "PlaceCarpet", Type.EmptyTypes);
                    var mPrefDress = AccessTools.DeclaredMethod(danceType, "PreferredFolkDress", Type.EmptyTypes);

                    if (Track2SMF.Patch(mThrowCoin, me, transpiler: nameof(TranspileDanceThrowCoin),
                        label: "MSD Building_DanceSpot.ThrowCoin DrawPos"))
                        patched++;
                    if (Track2SMF.Patch(mPlaceCarpet, me, transpiler: nameof(TranspileDancePlaceCarpet),
                        label: "MSD Building_DanceSpot.PlaceCarpet faction"))
                        patched++;
                    if (Track2SMF.Patch(mPrefDress, me, prefix: nameof(PrePushThingFaction), finalizer: nameof(FinPopThingFaction),
                        label: "MSD Building_DanceSpot.PreferredFolkDress faction"))
                        patched++;
                }

                if (tavernType != null)
                {
                    var mCount = AccessTools.DeclaredMethod(tavernType, "Count", new[] { typeof(Map), typeof(Func<IntVec3, bool>), typeof(int) });
                    if (Track2SMF.Patch(mCount, me, transpiler: nameof(TranspileTavernCount),
                        label: "MSD TavernGuests.Count multifaction"))
                        patched++;
                }

                Log.Message($"{FieldV2SilentDriftUtil.Tag}tarantio85.medievalsonganddance: patched {patched}/7 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "tarantio85.medievalsonganddance init failed: " + ex);
            }
        }

        private static bool PreBandSoundTick(Thing __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return true;

            if (__instance.IsHashIntervalTick(250))
                mTidyInstruments.Invoke(__instance, null);
            if (__instance.IsHashIntervalTick(60))
                mCheckEncore.Invoke(__instance, null);
            if (__instance.IsHashIntervalTick(250))
                mWatchGuests.Invoke(__instance, null);
            mEndSessionIfOver.Invoke(__instance, null);
            mTrySummonAssigned.Invoke(__instance, null);

            if (!(bool)pEnsembleComplete.GetValue(__instance))
            {
                mStopBandSound.Invoke(__instance, null);
                int tips = fCollectedTips != null ? (int)fCollectedTips.GetValue(__instance) : 0;
                int silverCnt = (fBowlSilver?.GetValue(__instance) as IList)?.Count ?? 0;
                if (tips > 0 || silverCnt > 0)
                    mEmptyTipBowl.Invoke(__instance, null);
                return false;
            }

            double nowSec = (Find.TickManager?.TicksGame ?? 0) / 60.0;
            var sustainer = fBandSustainer.GetValue(__instance) as Sustainer;
            var tier = fBandTier.GetValue(__instance);
            double startSec = (double)fBandStartSeconds.GetValue(__instance);
            double breakEnd = (double)fBreakEndSeconds.GetValue(__instance);

            // 1. Simulation-deterministic song completion & break timing (decoupled from bandSustainer != null).
            if (tier != null)
            {
                float songLen = (float)fTierSongLength.GetValue(tier);
                if (songLen > 1f && nowSec - startSec >= (double)songLen - 0.05)
                {
                    if (sustainer != null && !sustainer.Ended)
                        sustainer.End();
                    sustainer = null;
                    fBandSustainer.SetValue(__instance, null);
                    tier = null;
                    fBandTier.SetValue(__instance, null);
                    fBreakStartSeconds.SetValue(__instance, nowSec);
                    breakEnd = nowSec + (double)Rand.Range(6f, 10f);
                    fBreakEndSeconds.SetValue(__instance, breakEnd);
                    PlayApplauseIsolated(__instance);
                }
            }

            if (tier == null && nowSec < breakEnd)
            {
                if (sustainer != null && !sustainer.Ended)
                    sustainer.End();
                fBandSustainer.SetValue(__instance, null);
                return false;
            }

            if (tier == null)
            {
                tier = PickDeterministicTier(__instance);
                fBandTier.SetValue(__instance, tier);
                if (tier != null)
                {
                    var snd = fTierSound.GetValue(tier) as SoundDef;
                    fLastBandSound.SetValue(__instance, snd);
                    fBandStartSeconds.SetValue(__instance, nowSec);
                    fFormSongIndex.SetValue(__instance, -1);
                }
            }

            // 2. Simulation form roll runs identically on ALL peers (including off-map and headless Arbiter).
            if (tier != null)
                mUpdateForm.Invoke(__instance, null);

            // 3. Audio-only sustainer lifecycle isolated from Verse.Rand and simulation fields.
            if (tier != null && fTierSound.GetValue(tier) is SoundDef tierSound)
            {
                int volVer = pVolumeVersion != null ? (int)pVolumeVersion.GetValue(__instance) : 0;
                int sustVer = fBandSustainerVersion != null ? (int)fBandSustainerVersion.GetValue(__instance) : 0;
                if (sustainer != null && !sustainer.Ended && sustVer != volVer)
                {
                    sustainer.End();
                    sustainer = null;
                    fBandSustainer.SetValue(__instance, null);
                }
                if (sustainer == null || sustainer.Ended)
                {
                    bool pushed = false;
                    try
                    {
                        if (UnityData.IsInMainThread)
                        {
                            Rand.PushState();
                            pushed = true;
                        }
                        SoundInfo info = SoundInfo.InMap(__instance, MaintenanceType.PerTick);
                        info.volumeFactor = pBandVolumeFactor != null ? (float)pBandVolumeFactor.GetValue(__instance) : 1f;
                        info.pitchFactor = pRealTempoPitch != null ? (float)pRealTempoPitch.GetValue(null) : 1f;
                        sustainer = tierSound.TrySpawnSustainer(info);
                        fBandSustainer.SetValue(__instance, sustainer);
                        fBandSustainerVersion?.SetValue(__instance, volVer);
                    }
                    finally
                    {
                        if (pushed)
                            Rand.PopState();
                    }
                }
                if (sustainer != null)
                {
                    sustainer.Maintain();
                    mKeepRealTempo?.Invoke(null, new object[] { sustainer });
                }
            }
            return false;
        }

        private static object PickDeterministicTier(Thing spot)
        {
            var ext = pExt.GetValue(spot);
            if (ext == null)
                return null;
            var allTiers = fExtSongTiers.GetValue(ext) as IList;
            if (allTiers == null || allTiers.Count == 0)
                return null;

            float avgArt = pAverageArtistic != null ? (float)pAverageArtistic.GetValue(spot) : 0f;
            var lastSound = fLastBandSound.GetValue(spot) as SoundDef;
            bool tambourine = false;
            if (mTambourineDancerNear != null && pBandCenter != null && spot.Map != null)
                tambourine = (bool)mTambourineDancerNear.Invoke(null, new object[] { spot.Map, (IntVec3)pBandCenter.GetValue(spot) });

            int bestLe = int.MinValue;
            int lowestAny = int.MaxValue;
            for (int i = 0; i < allTiers.Count; i++)
            {
                var t = allTiers[i];
                if (t == null || fTierSound.GetValue(t) == null)
                    continue;
                int minA = (int)fTierMinArtistic.GetValue(t);
                if (minA < lowestAny)
                    lowestAny = minA;
                if (avgArt >= (float)minA && minA > bestLe)
                    bestLe = minA;
            }
            int chosenMin = bestLe != int.MinValue ? bestLe : lowestAny;
            if (chosenMin == int.MaxValue)
                return null;

            var candidates = new List<object>();
            for (int i = 0; i < allTiers.Count; i++)
            {
                var t = allTiers[i];
                if (t != null && fTierSound.GetValue(t) != null && (int)fTierMinArtistic.GetValue(t) == chosenMin)
                    candidates.Add(t);
            }
            if (candidates.Count == 0)
                return null;
            if (lastSound != null && candidates.Count > 1)
            {
                var filtered = new List<object>();
                for (int i = 0; i < candidates.Count; i++)
                {
                    var t = candidates[i];
                    var s1 = fTierSound.GetValue(t) as SoundDef;
                    var s2 = fTierTambourineSound?.GetValue(t) as SoundDef;
                    if (s1 != lastSound && s2 != lastSound)
                        filtered.Add(t);
                }
                if (filtered.Count > 0)
                    candidates = filtered;
            }
            if (tambourine && fTierTambourineSound != null && pTierTambourineVersion != null)
            {
                var tambList = new List<object>();
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (fTierTambourineSound.GetValue(candidates[i]) != null)
                        tambList.Add(candidates[i]);
                }
                if (tambList.Count > 0)
                {
                    var pickedTamb = tambList[Rand.Range(0, tambList.Count)];
                    return pTierTambourineVersion.GetValue(pickedTamb) ?? pickedTamb;
                }
            }
            return candidates[Rand.Range(0, candidates.Count)];
        }

        private static void PlayApplauseIsolated(Thing spot)
        {
            if (spot == null || !spot.Spawned || spot.Map == null || Find.CurrentMap != spot.Map)
                return;
            // Pure local audio: count audience locally without touching TavernGuests.assignedCache or Verse.Rand.
            int count = 0;
            Faction spotFaction = spot.Faction ?? spot.Map.ParentFaction ?? Faction.OfPlayer;
            var pawns = spot.Map.mapPawns?.AllPawnsSpawned;
            if (pawns != null && mInAudienceArea != null)
            {
                for (int i = 0; i < pawns.Count; i++)
                {
                    var p = pawns[i];
                    if (p == null || !p.RaceProps.Humanlike || p.Downed || !p.Awake())
                        continue;
                    if (spotFaction != null && p.HostileTo(spotFaction))
                        continue;
                    var drvName = p.jobs?.curDriver?.GetType().Name;
                    if (drvName == "JobDriver_PlayInstrument" || drvName == "JobDriver_PerformAtBandSpot"
                        || drvName == "JobDriver_StandBy" || drvName == "JobDriver_Dance")
                        continue;
                    if ((bool)mInAudienceArea.Invoke(spot, new object[] { p.Position }))
                    {
                        count++;
                        if (count >= 8)
                            break;
                    }
                }
            }
            if (count < 3)
                return;

            float avgArt = pAverageArtistic != null ? (float)pAverageArtistic.GetValue(spot) : 0f;
            var soundDef = DefDatabase<SoundDef>.GetNamedSilentFail(avgArt >= 16f || count >= 8 ? "MM_Applause_Full" : "MM_Applause_Small");
            if (soundDef == null)
                return;

            bool pushed = false;
            try
            {
                if (UnityData.IsInMainThread)
                {
                    Rand.PushState();
                    pushed = true;
                }
                SoundInfo info = SoundInfo.InMap(new TargetInfo(spot.Position, spot.Map));
                info.volumeFactor = pBandVolumeFactor != null ? (float)pBandVolumeFactor.GetValue(spot) : 1f;
                soundDef.PlayOneShot(info);
            }
            finally
            {
                if (pushed)
                    Rand.PopState();
            }
        }

        private static IEnumerable<CodeInstruction> TranspileBandTryEncore(IEnumerable<CodeInstruction> instr)
            => FieldV2SilentDriftUtil.ReplaceOfPlayerWithThisThingFaction(instr, "Minstrels.Building_BandSpot.TryEncore");

        private static IEnumerable<CodeInstruction> TranspileBandTidyInstruments(IEnumerable<CodeInstruction> instr)
            => FieldV2SilentDriftUtil.ReplaceOfPlayerWithThisThingFaction(instr, "Minstrels.Building_BandSpot.TidyInstruments");

        private static IEnumerable<CodeInstruction> TranspileDanceThrowCoin(IEnumerable<CodeInstruction> instr)
            => FieldV2SilentDriftUtil.ReplaceDrawPos(instr, "Dancers.Building_DanceSpot.ThrowCoin");

        private static IEnumerable<CodeInstruction> TranspileDancePlaceCarpet(IEnumerable<CodeInstruction> instr)
            => FieldV2SilentDriftUtil.ReplaceOfPlayerWithThisThingFaction(instr, "Dancers.Building_DanceSpot.PlaceCarpet");

        private static void PrePushThingFaction(Thing __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            bool pushed = FieldV2NewModsUtil.TryPushOwner(__instance.Faction, __instance.Map, out var m);
            __state = (pushed, m);
        }

        private static Exception FinPopThingFaction((bool pushed, Map map) __state, Exception __exception)
        {
            FieldV2NewModsUtil.SafePop(__state.pushed, __state.map);
            return __exception;
        }

        private static IEnumerable<CodeInstruction> TranspileTavernCount(IEnumerable<CodeInstruction> instructions)
        {
            int count = 0;
            foreach (var ci in instructions)
            {
                if (FieldV2SilentDriftUtil.MOfPlayer != null && MPlayerFactionForMap != null && ci.Calls(FieldV2SilentDriftUtil.MOfPlayer))
                {
                    count++;
                    yield return new CodeInstruction(OpCodes.Ldarg_0) { labels = ci.labels, blocks = ci.blocks };
                    yield return new CodeInstruction(OpCodes.Call, MPlayerFactionForMap);
                }
                else
                {
                    yield return ci;
                }
            }
            if (count == 0)
                Log.Warning(FieldV2SilentDriftUtil.Tag + "Minstrels.TavernGuests.Count: transpiler matched 0 Faction.get_OfPlayer calls.");
        }
    }

    // =========================================================================
    // 24. erdelf.humanoidalienraces — HarmonyPatches colonistRaces reset &
    //     per-faction deterministic recomputation in UpdateColonistRaces +
    //     CanDesignateThingTamePostfix refresh
    // =========================================================================
    [MpCompatFor("erdelf.humanoidalienraces")]
    public class FieldV2SilentDriftAlienRace
    {
        private static FieldInfo fColonistRaces;
        private static FieldInfo fColonistRacesTick;
        private static FieldInfo fBuildingsRestrictedWithCurrentColony;
        private static MethodInfo mUpdateColonistRaces;

        private static int lastMpFactionId = int.MinValue;
        private static int lastMpTick = int.MinValue;
        private static bool lastWasUi;

        public FieldV2SilentDriftAlienRace(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2SilentDriftAlienRace);
                int patched = 0;

                var hpType = AccessTools.TypeByName("AlienRace.HarmonyPatches");
                var rrType = AccessTools.TypeByName("AlienRace.RaceRestrictionSettings");
                if (hpType != null && rrType != null)
                {
                    fColonistRaces = AccessTools.DeclaredField(hpType, "colonistRaces");
                    fColonistRacesTick = AccessTools.DeclaredField(hpType, "colonistRacesTick");
                    fBuildingsRestrictedWithCurrentColony = AccessTools.DeclaredField(rrType, "buildingsRestrictedWithCurrentColony");
                    mUpdateColonistRaces = AccessTools.DeclaredMethod(hpType, "UpdateColonistRaces", Type.EmptyTypes);

                    if (fColonistRaces != null || fColonistRacesTick != null || fBuildingsRestrictedWithCurrentColony != null)
                    {
                        Track2SMF.RegisterReset(ResetAlienRaceCaches);
                        patched++;
                    }
                    if (mUpdateColonistRaces != null && fColonistRacesTick != null
                        && Track2SMF.Patch(mUpdateColonistRaces, me, prefix: nameof(PreUpdateColonistRaces), prefixPriority: Priority.First,
                            label: "HAR HarmonyPatches.UpdateColonistRaces per-faction deterministic"))
                    {
                        patched++;
                    }
                    var mCanDesTame = AccessTools.DeclaredMethod(hpType, "CanDesignateThingTamePostfix",
                        new[] { typeof(Designator), typeof(AcceptanceReport).MakeByRefType(), typeof(Thing) });
                    if (mUpdateColonistRaces != null && Track2SMF.Patch(mCanDesTame, me,
                        prefix: nameof(PreCanDesignateThingTamePostfix), prefixPriority: Priority.First,
                        label: "HAR HarmonyPatches.CanDesignateThingTamePostfix ensure fresh"))
                    {
                        patched++;
                    }
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}erdelf.humanoidalienraces: patched {patched}/3 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "erdelf.humanoidalienraces init failed: " + ex);
            }
        }

        private static void ResetAlienRaceCaches()
        {
            Track2SMF.ClearFieldCollection(fColonistRaces, null);
            fColonistRacesTick?.SetValue(null, int.MinValue);
            Track2SMF.ClearFieldCollection(fBuildingsRestrictedWithCurrentColony, null);
            lastMpFactionId = int.MinValue;
            lastMpTick = int.MinValue;
            lastWasUi = false;
        }

        private static void PreUpdateColonistRaces()
        {
            if (!MP.IsInMultiplayer || fColonistRacesTick == null)
                return;
            int curFactionId = Faction.OfPlayerSilentFail?.loadID ?? -1;
            int curTick = Find.TickManager?.TicksAbs ?? 0;
            bool isUi = MP.InInterface && !MP.IsExecutingSyncCommand;
            // Always recompute on sim/sync calls or when faction/tick/context changes; never serve a 5000-tick stale cross-faction or UI cache.
            if (!isUi || !lastWasUi || curFactionId != lastMpFactionId || curTick != lastMpTick)
            {
                fColonistRacesTick.SetValue(null, int.MinValue);
                lastMpFactionId = curFactionId;
                lastMpTick = curTick;
                lastWasUi = isUi;
            }
        }

        private static void PreCanDesignateThingTamePostfix(Designator __0, ref AcceptanceReport __1)
        {
            if (!MP.IsInMultiplayer || !__1.Accepted || !(__0 is Designator_Build))
                return;
            mUpdateColonistRaces?.Invoke(null, null);
        }
    }

    // =========================================================================
    // 25. rimeffectrenegade.core — CompPowerPlantNuclear & CompPowerPlantZero
    //     deterministic AffectCell iteration + scribe noReactorRoom
    // =========================================================================
    [MpCompatFor("rimeffectrenegade.core")]
    public class FieldV2SilentDriftRimEffectCore
    {
        private static FieldInfo fNuclearNoReactorRoom;
        private static FieldInfo fZeroNoReactorRoom;
        private static ThoughtDef eezoDroneThought;

        public FieldV2SilentDriftRimEffectCore(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2SilentDriftRimEffectCore);
                int patched = 0;

                var nucType = AccessTools.TypeByName("RimEffect.CompPowerPlantNuclear");
                if (nucType != null)
                {
                    fNuclearNoReactorRoom = AccessTools.DeclaredField(nucType, "noReactorRoom");
                    var mAffect = AccessTools.DeclaredMethod(nucType, "AffectCell", new[] { typeof(IntVec3) });
                    var mExpose = AccessTools.DeclaredMethod(nucType, "PostExposeData", Type.EmptyTypes);
                    if (Track2SMF.Patch(mAffect, me, prefix: nameof(PreNuclearAffectCell), prefixPriority: Priority.First,
                        label: "RimEffect CompPowerPlantNuclear.AffectCell deterministic"))
                        patched++;
                    if (fNuclearNoReactorRoom != null && Track2SMF.Patch(mExpose, me, postfix: nameof(PostNuclearExposeData),
                        label: "RimEffect CompPowerPlantNuclear.PostExposeData noReactorRoom"))
                        patched++;
                }

                var zeroType = AccessTools.TypeByName("RimEffect.CompPowerPlantZero");
                if (zeroType != null)
                {
                    fZeroNoReactorRoom = AccessTools.DeclaredField(zeroType, "noReactorRoom");
                    var mAffect = AccessTools.DeclaredMethod(zeroType, "AffectCell", new[] { typeof(IntVec3) });
                    var mExpose = AccessTools.DeclaredMethod(zeroType, "PostExposeData", Type.EmptyTypes);
                    if (Track2SMF.Patch(mAffect, me, prefix: nameof(PreZeroAffectCell), prefixPriority: Priority.First,
                        label: "RimEffect CompPowerPlantZero.AffectCell deterministic"))
                        patched++;
                    if (fZeroNoReactorRoom != null && Track2SMF.Patch(mExpose, me, postfix: nameof(PostZeroExposeData),
                        label: "RimEffect CompPowerPlantZero.PostExposeData noReactorRoom"))
                        patched++;
                }

                Log.Message($"{FieldV2SilentDriftUtil.Tag}rimeffectrenegade.core: patched {patched}/4 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "rimeffectrenegade.core init failed: " + ex);
            }
        }

        private static List<Thing> GetSortedUniqueThings(IntVec3 c, Map map)
        {
            var raw = c.GetThingList(map);
            var list = new List<Thing>(raw.Count);
            for (int i = 0; i < raw.Count; i++)
            {
                if (raw[i] != null)
                    list.Add(raw[i]);
            }
            if (list.Count > 1)
            {
                list.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));
                int write = 1;
                for (int read = 1; read < list.Count; read++)
                {
                    if (!ReferenceEquals(list[read], list[write - 1]))
                        list[write++] = list[read];
                }
                if (write < list.Count)
                    list.RemoveRange(write, list.Count - write);
            }
            return list;
        }

        private static bool PreNuclearAffectCell(ThingComp __instance, IntVec3 c)
        {
            if (!MP.IsInMultiplayer)
                return true;
            var map = __instance?.parent?.Map;
            if (map == null || !c.InBounds(map))
                return false;
            var things = GetSortedUniqueThings(c, map);
            for (int i = 0; i < things.Count; i++)
            {
                if (things[i] is Pawn pawn && pawn.RaceProps.IsFlesh)
                {
                    float num = 0.028758334f;
                    num *= Mathf.Clamp01(1f - pawn.GetStatValue(StatDefOf.ToxicEnvironmentResistance));
                    if (num != 0f)
                    {
                        float factor = Mathf.Lerp(0.85f, 1.15f, Rand.ValueSeeded(pawn.thingIDNumber ^ 0x46EDC5D));
                        num *= factor;
                        HealthUtility.AdjustSeverity(pawn, HediffDefOf.ToxicBuildup, num);
                    }
                }
            }
            return false;
        }

        private static bool PreZeroAffectCell(ThingComp __instance, IntVec3 c)
        {
            if (!MP.IsInMultiplayer)
                return true;
            var map = __instance?.parent?.Map;
            if (map == null || !c.InBounds(map))
                return false;
            if (eezoDroneThought == null)
                eezoDroneThought = DefDatabase<ThoughtDef>.GetNamedSilentFail("RE_EezoDrone");
            if (eezoDroneThought == null)
                return false;
            var things = GetSortedUniqueThings(c, map);
            for (int i = 0; i < things.Count; i++)
            {
                if (things[i] is Pawn pawn && pawn.RaceProps.IsFlesh && !pawn.AnimalOrWildMan()
                    && 1f * pawn.GetStatValue(StatDefOf.PsychicSensitivity) != 0f)
                {
                    pawn.needs?.mood?.thoughts?.memories?.TryGainMemory(eezoDroneThought);
                }
            }
            return false;
        }

        private static void PostNuclearExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            FieldV2SilentDriftUtil.ScribeBool(__instance, fNuclearNoReactorRoom, "mp_reNoReactorRoom", false);
        }

        private static void PostZeroExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            FieldV2SilentDriftUtil.ScribeBool(__instance, fZeroNoReactorRoom, "mp_reNoReactorRoom", false);
        }
    }

    // =========================================================================
    // 26a. regrowth.botr.core — Patch_JobOnCell blight cache reset + UI read-only
    // =========================================================================
    [MpCompatFor("regrowth.botr.core")]
    public class FieldV2SilentDriftReGrowthCore
    {
        private static FieldInfo fLastBlightCheckTick;
        private static FieldInfo fZoneBlightCache;

        private struct BlightUiSnapshot
        {
            public bool Active;
            public int PrevTick;
            public List<KeyValuePair<int, bool>> PrevEntries;
        }

        public FieldV2SilentDriftReGrowthCore(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var patchType = AccessTools.TypeByName("ReGrowthCore.Patch_JobOnCell");
                if (patchType != null)
                {
                    fLastBlightCheckTick = AccessTools.DeclaredField(patchType, "lastBlightCheckTick");
                    fZoneBlightCache = AccessTools.DeclaredField(patchType, "zoneBlightCache");
                    if (fLastBlightCheckTick != null || fZoneBlightCache != null)
                    {
                        Track2SMF.RegisterReset(ResetBlightCache);
                        patched++;
                    }
                    var mPrefix = AccessTools.DeclaredMethod(patchType, "Prefix", new[] { typeof(Pawn), typeof(IntVec3) });
                    if (fLastBlightCheckTick != null && fZoneBlightCache != null
                        && Track2SMF.Patch(mPrefix, typeof(FieldV2SilentDriftReGrowthCore),
                            prefix: nameof(PreJobOnCellPrefix),
                            finalizer: nameof(FinJobOnCellPrefix),
                            prefixPriority: Priority.First,
                            label: "ReGrowthCore Patch_JobOnCell UI snapshot"))
                    {
                        patched++;
                    }
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}regrowth.botr.core: patched {patched}/2 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "regrowth.botr.core init failed: " + ex);
            }
        }

        private static void ResetBlightCache()
        {
            fLastBlightCheckTick?.SetValue(null, -1);
            Track2SMF.ClearFieldCollection(fZoneBlightCache, null);
        }

        private static void PreJobOnCellPrefix(out BlightUiSnapshot __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand)
                return;
            if (fZoneBlightCache?.GetValue(null) is not Dictionary<int, bool> dict)
                return;
            __state.Active = true;
            __state.PrevTick = (int)fLastBlightCheckTick.GetValue(null);
            if (dict.Count > 0)
                __state.PrevEntries = new List<KeyValuePair<int, bool>>(dict);
        }

        private static Exception FinJobOnCellPrefix(BlightUiSnapshot __state, Exception __exception)
        {
            if (__state.Active && fZoneBlightCache?.GetValue(null) is Dictionary<int, bool> dict)
            {
                fLastBlightCheckTick.SetValue(null, __state.PrevTick);
                dict.Clear();
                if (__state.PrevEntries != null)
                {
                    for (int i = 0; i < __state.PrevEntries.Count; i++)
                        dict[__state.PrevEntries[i].Key] = __state.PrevEntries[i].Value;
                }
            }
            return __exception;
        }
    }

    // =========================================================================
    // 26b. mrhydralisk.skilledslaughtering — SlaughteringUtility cache reset
    // =========================================================================
    [MpCompatFor("mrhydralisk.skilledslaughtering")]
    public class FieldV2SilentDriftSkilledSlaughtering
    {
        private static FieldInfo fCachedSpeeds;

        public FieldV2SilentDriftSkilledSlaughtering(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var utilType = AccessTools.TypeByName("SkilledSlaughtering.SlaughteringUtility");
                if (utilType != null)
                {
                    fCachedSpeeds = AccessTools.DeclaredField(utilType, "cachedSlaughteringSpeeds");
                    if (Wave2ResetUtil.RegisterCollectionClear("SkilledSlaughtering",
                        "SkilledSlaughtering.SlaughteringUtility", "cachedSlaughteringSpeeds"))
                    {
                        patched++;
                    }
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}mrhydralisk.skilledslaughtering: patched {patched}/1 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "mrhydralisk.skilledslaughtering init failed: " + ex);
            }
        }
    }

    // =========================================================================
    // 26c. andrewraphaellukasik.allowdeadanimals — AllowDeadAnimalsMapComponent
    //      FinalizeInit pushes map.ParentFaction in MP
    // =========================================================================
    [MpCompatFor("andrewraphaellukasik.allowdeadanimals")]
    public class FieldV2SilentDriftAllowDeadAnimals
    {
        public FieldV2SilentDriftAllowDeadAnimals(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var mFin = AccessTools.DeclaredMethod("AllowDeadAnimals.AllowDeadAnimalsMapComponent:FinalizeInit", Type.EmptyTypes);
                if (Track2SMF.Patch(mFin, typeof(FieldV2SilentDriftAllowDeadAnimals),
                    prefix: nameof(PreFinalizeInit),
                    finalizer: nameof(FinFinalizeInit),
                    prefixPriority: Priority.First,
                    label: "AllowDeadAnimalsMapComponent.FinalizeInit faction push"))
                {
                    patched++;
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}andrewraphaellukasik.allowdeadanimals: patched {patched}/1 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "andrewraphaellukasik.allowdeadanimals init failed: " + ex);
            }
        }

        private static void PreFinalizeInit(MapComponent __instance, out (bool pushed, Map map) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || __instance?.map == null)
                return;
            Faction owner = FieldV2NewModsUtil.IsRealPlayer(__instance.map.ParentFaction)
                ? __instance.map.ParentFaction
                : FullCust3.LowestRealPlayer();
            bool pushed = FieldV2NewModsUtil.TryPushOwner(owner, __instance.map, out var m);
            __state = (pushed, m);
        }

        private static Exception FinFinalizeInit((bool pushed, Map map) __state, Exception __exception)
        {
            FieldV2NewModsUtil.SafePop(__state.pushed, __state.map);
            return __exception;
        }
    }

    // =========================================================================
    // 26d. oskarpotocki.vanillafactionsexpanded.core — VEF.Abilities.Ability
    //      DoTargeting UI Rand isolation + ApplyGoodwillImpact multifaction
    // =========================================================================
    [MpCompatFor("oskarpotocki.vanillafactionsexpanded.core")]
    public class FieldV2SilentDriftVefAbilities
    {
        private static FieldInfo fAbilityPawn;

        public FieldV2SilentDriftVefAbilities(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2SilentDriftVefAbilities);
                int patched = 0;
                var abType = AccessTools.TypeByName("VEF.Abilities.Ability");
                if (abType != null)
                {
                    fAbilityPawn = AccessTools.Field(abType, "pawn");

                    var mDoTargeting = AccessTools.DeclaredMethod(abType, "DoTargeting", Type.EmptyTypes);
                    if (Track2SMF.Patch(mDoTargeting, me,
                        prefix: nameof(PreDoTargeting),
                        finalizer: nameof(FinDoTargeting),
                        prefixPriority: Priority.First,
                        label: "VEF Ability.DoTargeting UI Rand"))
                        patched++;

                    var mGoodwill = AccessTools.DeclaredMethod(abType, "ApplyGoodwillImpact", new[] { typeof(Pawn) });
                    if (fAbilityPawn != null && Track2SMF.Patch(mGoodwill, me,
                        transpiler: nameof(TranspileApplyGoodwillImpact),
                        label: "VEF Ability.ApplyGoodwillImpact multifaction"))
                        patched++;
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}oskarpotocki.vanillafactionsexpanded.core: patched {patched}/2 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "oskarpotocki.vanillafactionsexpanded.core init failed: " + ex);
            }
        }

        private static void PreDoTargeting(out bool __state)
        {
            if (MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand && UnityData.IsInMainThread)
            {
                Rand.PushState();
                __state = true;
                return;
            }
            __state = false;
        }

        private static Exception FinDoTargeting(bool __state, Exception __exception)
        {
            if (__state)
                Rand.PopState();
            return __exception;
        }

        private static IEnumerable<CodeInstruction> TranspileApplyGoodwillImpact(IEnumerable<CodeInstruction> instructions)
        {
            var list = new List<CodeInstruction>(instructions);
            int cmpCount = FieldV2SilentDriftUtil.RewriteAfterThingFactionComparisons(list);
            int argCount = 0;
            var result = new List<CodeInstruction>(list.Count + 4);
            for (int i = 0; i < list.Count; i++)
            {
                var ci = list[i];
                if (FieldV2SilentDriftUtil.MOfPlayer != null && fAbilityPawn != null && ci.Calls(FieldV2SilentDriftUtil.MOfPlayer))
                {
                    argCount++;
                    result.Add(new CodeInstruction(OpCodes.Ldarg_0) { labels = ci.labels, blocks = ci.blocks });
                    result.Add(new CodeInstruction(OpCodes.Ldfld, fAbilityPawn));
                    result.Add(new CodeInstruction(OpCodes.Call, FieldV2SilentDriftUtil.MResolvePawnRealPlayerFaction));
                }
                else
                {
                    result.Add(ci);
                }
            }
            if (cmpCount == 0 || argCount == 0)
                Log.Warning($"{FieldV2SilentDriftUtil.Tag}VEF.Abilities.Ability.ApplyGoodwillImpact: transpiler matched {cmpCount} comparison and {argCount} argument Faction.get_OfPlayer sites.");
            return result;
        }
    }

    // =========================================================================
    // 26e. shunthewitch.cvnmechanoidwarfarecore — Eclairbeam.Verb_ShootBeam
    //      AimAngleOverride LasttargetPosition UI guard + ExposeData pathCells +
    //      taranchuk_flightcombat.CompFlightMode multifaction
    // =========================================================================
    [MpCompatFor("shunthewitch.cvnmechanoidwarfarecore")]
    public class FieldV2SilentDriftCvnMechWarfare
    {
        private static FieldInfo fEclairLastTargetPos;
        private static FieldInfo fEclairPath;
        private static FieldInfo fEclairPathCells;

        private struct LastTargetState
        {
            public bool Active;
            public Vector3 Prev;
        }

        public FieldV2SilentDriftCvnMechWarfare(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2SilentDriftCvnMechWarfare);
                int patched = 0;

                var eclairType = AccessTools.TypeByName("Eclairbeam.Verb_ShootBeam");
                if (eclairType != null)
                {
                    fEclairLastTargetPos = AccessTools.DeclaredField(eclairType, "LasttargetPosition");
                    fEclairPath = AccessTools.DeclaredField(eclairType, "path");
                    fEclairPathCells = AccessTools.DeclaredField(eclairType, "pathCells");

                    var mAimAngle = AccessTools.PropertyGetter(eclairType, "AimAngleOverride");
                    if (fEclairLastTargetPos != null && Track2SMF.Patch(mAimAngle, me,
                        prefix: nameof(PreEclairAimAngle),
                        finalizer: nameof(FinEclairAimAngle),
                        prefixPriority: Priority.First,
                        label: "CVN Eclairbeam.Verb_ShootBeam.get_AimAngleOverride UI guard"))
                        patched++;

                    var mExpose = AccessTools.DeclaredMethod(eclairType, "ExposeData", Type.EmptyTypes);
                    if (Track2SMF.Patch(mExpose, me, postfix: nameof(PostEclairExposeData),
                        label: "CVN Eclairbeam.Verb_ShootBeam.ExposeData"))
                        patched++;
                }

                var flightType = AccessTools.TypeByName("taranchuk_flightcombat.CompFlightMode");
                if (flightType != null)
                {
                    var mInAi = AccessTools.PropertyGetter(flightType, "InAIMode");
                    var mPostSpawn = AccessTools.DeclaredMethod(flightType, "PostSpawnSetup", new[] { typeof(bool) });
                    var mGotoWorld = AccessTools.DeclaredMethod(flightType, "GotoWorld", Type.EmptyTypes);

                    if (Track2SMF.Patch(mInAi, me, transpiler: nameof(TranspileFlightInAiMode),
                        label: "CVN CompFlightMode.get_InAIMode multifaction"))
                        patched++;
                    if (Track2SMF.Patch(mPostSpawn, me, transpiler: nameof(TranspileFlightPostSpawn),
                        label: "CVN CompFlightMode.PostSpawnSetup multifaction"))
                        patched++;
                    if (Track2SMF.Patch(mGotoWorld, me, transpiler: nameof(TranspileFlightGotoWorld),
                        label: "CVN CompFlightMode.GotoWorld multifaction"))
                        patched++;
                }

                Log.Message($"{FieldV2SilentDriftUtil.Tag}shunthewitch.cvnmechanoidwarfarecore: patched {patched}/5 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "shunthewitch.cvnmechanoidwarfarecore init failed: " + ex);
            }
        }

        private static void PreEclairAimAngle(object __instance, out LastTargetState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null || fEclairLastTargetPos == null)
                return;
            __state.Active = true;
            __state.Prev = (Vector3)fEclairLastTargetPos.GetValue(__instance);
        }

        private static Exception FinEclairAimAngle(object __instance, LastTargetState __state, Exception __exception)
        {
            if (__state.Active && __instance != null && fEclairLastTargetPos != null)
                fEclairLastTargetPos.SetValue(__instance, __state.Prev);
            return __exception;
        }

        private static void PostEclairExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            FieldV2SilentDriftUtil.ScribeVector3(__instance, fEclairLastTargetPos, "mp_eclairLastTargetPos");
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
                FieldV2SilentDriftUtil.RebuildPathCellsFromPath(__instance, fEclairPath, fEclairPathCells);
        }

        private static IEnumerable<CodeInstruction> TranspileFlightInAiMode(IEnumerable<CodeInstruction> instr)
            => FieldV2SilentDriftUtil.ReplaceAfterThingFaction(instr, "CompFlightMode.get_InAIMode");

        private static IEnumerable<CodeInstruction> TranspileFlightPostSpawn(IEnumerable<CodeInstruction> instr)
            => FieldV2SilentDriftUtil.ReplaceAfterThingFaction(instr, "CompFlightMode.PostSpawnSetup");

        private static IEnumerable<CodeInstruction> TranspileFlightGotoWorld(IEnumerable<CodeInstruction> instr)
            => FieldV2SilentDriftUtil.ReplaceAfterThingFaction(instr, "CompFlightMode.GotoWorld");
    }

    // =========================================================================
    // 26f. shunter.shipcrackerwarcasket — Ability_BreachJump.ReconcileSettings
    //      unconditionally skips base.cooldown clamp in MP (settingsGeneration
    //      and Generation are unsaved per-PC state)
    // =========================================================================
    [MpCompatFor("shunter.shipcrackerwarcasket")]
    public class FieldV2SilentDriftShipcrackerWarcasket
    {
        private static FieldInfo fSettingsGeneration;
        private static FieldInfo fDescription;
        private static MethodInfo mGetGeneration;

        public FieldV2SilentDriftShipcrackerWarcasket(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var abType = AccessTools.TypeByName("ShipcrackerWarcasket.Ability_BreachJump");
                var settingsType = AccessTools.TypeByName("ShipcrackerWarcasket.ShipcrackerWarcasketSettings");
                if (abType != null && settingsType != null)
                {
                    fSettingsGeneration = AccessTools.DeclaredField(abType, "settingsGeneration");
                    fDescription = AccessTools.DeclaredField(abType, "description");
                    mGetGeneration = AccessTools.PropertyGetter(settingsType, "Generation");
                    var mReconcile = AccessTools.DeclaredMethod(abType, "ReconcileSettings", Type.EmptyTypes);
                    if (fSettingsGeneration != null && fDescription != null && mGetGeneration != null
                        && Track2SMF.Patch(mReconcile, typeof(FieldV2SilentDriftShipcrackerWarcasket),
                            prefix: nameof(PreReconcileSettings), prefixPriority: Priority.First,
                            label: "ShipcrackerWarcasket Ability_BreachJump.ReconcileSettings"))
                    {
                        patched++;
                    }
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}shunter.shipcrackerwarcasket: patched {patched}/1 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "shunter.shipcrackerwarcasket init failed: " + ex);
            }
        }

        private static bool PreReconcileSettings(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return true;
            fSettingsGeneration.SetValue(__instance, mGetGeneration.Invoke(null, null));
            fDescription.SetValue(__instance, null);
            return false;
        }
    }

    // =========================================================================
    // 26g. mortis.apexmechanoids — Building_GazerEmplacement ExposeData +
    //      FrostivusFoodPreservationUtility cache bypass/reset/multifaction +
    //      Verb_ShootSunBeam & Verb_ShootSunBeamAbility ExposeData
    // =========================================================================
    [MpCompatFor("mortis.apexmechanoids")]
    public class FieldV2SilentDriftApexMechanoids
    {
        private static FieldInfo fGazerNextScan;

        private static FieldInfo fCachedCaravan;
        private static FieldInfo fCachedCaravanTick;

        private static Type tSunBeam;
        private static FieldInfo fBaseBeamPath;
        private static FieldInfo fBaseBeamPathCells;
        private static FieldInfo fBaseBeamHitCells;
        private static FieldInfo fSunBeamLastTarget;
        private static FieldInfo fSunBeamShotSource;

        private static FieldInfo fSunAbPath;
        private static FieldInfo fSunAbPathCells;
        private static FieldInfo fSunAbHitCells;
        private static FieldInfo fSunAbLastTarget;
        private static FieldInfo fSunAbShotSource;

        private struct LastTargetState
        {
            public bool Active;
            public Vector3 Prev;
        }

        public FieldV2SilentDriftApexMechanoids(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2SilentDriftApexMechanoids);
                int patched = 0;

                var gazerType = AccessTools.TypeByName("ApexMechanoids.Building_GazerEmplacement");
                if (gazerType != null)
                {
                    fGazerNextScan = AccessTools.DeclaredField(gazerType, "nextAutoTargetScanTick");
                    var mExpose = AccessTools.DeclaredMethod(gazerType, "ExposeData", Type.EmptyTypes);
                    if (fGazerNextScan != null && Track2SMF.Patch(mExpose, me, postfix: nameof(PostGazerExposeData),
                        label: "ApexMechanoids Building_GazerEmplacement.ExposeData"))
                        patched++;
                }

                var frostType = AccessTools.TypeByName("ApexMechanoids.FrostivusFoodPreservationUtility");
                if (frostType != null)
                {
                    fCachedCaravan = AccessTools.DeclaredField(frostType, "cachedCaravan");
                    fCachedCaravanTick = AccessTools.DeclaredField(frostType, "cachedCaravanTick");
                    if (fCachedCaravan != null || fCachedCaravanTick != null)
                    {
                        Track2SMF.RegisterReset(ResetFrostivusCaravanCache);
                        patched++;
                    }
                    var mCaravan = AccessTools.DeclaredMethod(frostType, "CaravanHasWorkingFrostivus", new[] { typeof(Caravan) });
                    if (fCachedCaravanTick != null && Track2SMF.Patch(mCaravan, me, prefix: nameof(PreCaravanHasWorkingFrostivus),
                        prefixPriority: Priority.First, label: "ApexMechanoids Frostivus CaravanHasWorkingFrostivus bypass"))
                        patched++;

                    var mHasPlayer = AccessTools.DeclaredMethod(frostType, "HasPlayerFoodPreservationControl", new[] { typeof(Pawn) });
                    var mHasCtrl = AccessTools.DeclaredMethod(frostType, "HasFoodPreservationControl", new[] { typeof(Pawn) });
                    var mHasCaravan = AccessTools.DeclaredMethod(frostType, "HasFoodPreservationControlInCaravan", new[] { typeof(Pawn) });
                    if (Track2SMF.Patch(mHasPlayer, me, transpiler: nameof(TranspileFrostHasPlayer), label: "ApexMechanoids Frostivus.HasPlayerFoodPreservationControl"))
                        patched++;
                    if (Track2SMF.Patch(mHasCtrl, me, transpiler: nameof(TranspileFrostHasControl), label: "ApexMechanoids Frostivus.HasFoodPreservationControl"))
                        patched++;
                    if (Track2SMF.Patch(mHasCaravan, me, transpiler: nameof(TranspileFrostHasCaravanControl), label: "ApexMechanoids Frostivus.HasFoodPreservationControlInCaravan"))
                        patched++;
                }

                tSunBeam = AccessTools.TypeByName("ApexMechanoids.Verb_ShootSunBeam");
                if (tSunBeam != null)
                {
                    fBaseBeamPath = AccessTools.Field(typeof(Verb_ShootBeam), "path");
                    fBaseBeamPathCells = AccessTools.Field(typeof(Verb_ShootBeam), "pathCells");
                    fBaseBeamHitCells = AccessTools.Field(typeof(Verb_ShootBeam), "hitCells");
                    fSunBeamLastTarget = AccessTools.DeclaredField(tSunBeam, "LasttargetPosition");
                    fSunBeamShotSource = AccessTools.DeclaredField(tSunBeam, "shotSourceCell");

                    var mBaseExpose = AccessTools.DeclaredMethod(typeof(Verb_ShootBeam), nameof(Verb_ShootBeam.ExposeData), Type.EmptyTypes);
                    if (Track2SMF.Patch(mBaseExpose, me, postfix: nameof(PostSunBeamExposeData),
                        label: "ApexMechanoids Verb_ShootSunBeam.ExposeData"))
                        patched++;

                    var mAimAngle = AccessTools.PropertyGetter(tSunBeam, "AimAngleOverride");
                    if (fSunBeamLastTarget != null && Track2SMF.Patch(mAimAngle, me,
                        prefix: nameof(PreSunBeamAimAngle), finalizer: nameof(FinSunBeamAimAngle),
                        prefixPriority: Priority.First, label: "ApexMechanoids Verb_ShootSunBeam.get_AimAngleOverride UI guard"))
                        patched++;
                }

                var sunAbType = AccessTools.TypeByName("ApexMechanoids.Verb_ShootSunBeamAbility");
                if (sunAbType != null)
                {
                    fSunAbPath = AccessTools.DeclaredField(sunAbType, "path");
                    fSunAbPathCells = AccessTools.DeclaredField(sunAbType, "pathCells");
                    fSunAbHitCells = AccessTools.DeclaredField(sunAbType, "hitCells");
                    fSunAbLastTarget = AccessTools.DeclaredField(sunAbType, "LasttargetPosition");
                    fSunAbShotSource = AccessTools.DeclaredField(sunAbType, "shotSourceCell");

                    var mExpose = AccessTools.DeclaredMethod(sunAbType, "ExposeData", Type.EmptyTypes);
                    if (Track2SMF.Patch(mExpose, me, postfix: nameof(PostSunBeamAbilityExposeData),
                        label: "ApexMechanoids Verb_ShootSunBeamAbility.ExposeData"))
                        patched++;

                    var mAbAimAngle = AccessTools.PropertyGetter(sunAbType, "AimAngleOverride");
                    if (fSunAbLastTarget != null && Track2SMF.Patch(mAbAimAngle, me,
                        prefix: nameof(PreSunBeamAbAimAngle), finalizer: nameof(FinSunBeamAbAimAngle),
                        prefixPriority: Priority.First, label: "ApexMechanoids Verb_ShootSunBeamAbility.get_AimAngleOverride UI guard"))
                        patched++;
                }

                Log.Message($"{FieldV2SilentDriftUtil.Tag}mortis.apexmechanoids: patched {patched}/10 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "mortis.apexmechanoids init failed: " + ex);
            }
        }

        private static void PostGazerExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            FieldV2SilentDriftUtil.ScribeInt(__instance, fGazerNextScan, "mp_gazerNextAutoTargetScanTick", 0);
        }

        private static void ResetFrostivusCaravanCache()
        {
            fCachedCaravan?.SetValue(null, null);
            fCachedCaravanTick?.SetValue(null, -1);
        }

        private static void PreCaravanHasWorkingFrostivus()
        {
            if (MP.IsInMultiplayer)
                fCachedCaravanTick?.SetValue(null, -1);
        }

        private static IEnumerable<CodeInstruction> TranspileFrostHasPlayer(IEnumerable<CodeInstruction> instr)
            => FieldV2SilentDriftUtil.ReplaceAfterThingFaction(instr, "Frostivus.HasPlayerFoodPreservationControl");
        private static IEnumerable<CodeInstruction> TranspileFrostHasControl(IEnumerable<CodeInstruction> instr)
            => FieldV2SilentDriftUtil.ReplaceAfterThingFaction(instr, "Frostivus.HasFoodPreservationControl");
        private static IEnumerable<CodeInstruction> TranspileFrostHasCaravanControl(IEnumerable<CodeInstruction> instr)
            => FieldV2SilentDriftUtil.ReplaceAfterThingFaction(instr, "Frostivus.HasFoodPreservationControlInCaravan");

        private static void PreSunBeamAimAngle(object __instance, out LastTargetState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null || fSunBeamLastTarget == null)
                return;
            __state.Active = true;
            __state.Prev = (Vector3)fSunBeamLastTarget.GetValue(__instance);
        }

        private static Exception FinSunBeamAimAngle(object __instance, LastTargetState __state, Exception __exception)
        {
            if (__state.Active && __instance != null && fSunBeamLastTarget != null)
                fSunBeamLastTarget.SetValue(__instance, __state.Prev);
            return __exception;
        }

        private static void PostSunBeamExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || tSunBeam == null || !tSunBeam.IsInstanceOfType(__instance))
                return;
            FieldV2SilentDriftUtil.ScribeIntVec3HashSet(__instance, fBaseBeamHitCells, "mp_sunBeamHitCells");
            FieldV2SilentDriftUtil.ScribeVector3(__instance, fSunBeamLastTarget, "mp_sunBeamLastTargetPos");
            FieldV2SilentDriftUtil.ScribeIntVec3(__instance, fSunBeamShotSource, "mp_sunBeamShotSourceCell", IntVec3.Invalid);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
                FieldV2SilentDriftUtil.RebuildPathCellsFromPath(__instance, fBaseBeamPath, fBaseBeamPathCells);
        }

        private static void PreSunBeamAbAimAngle(object __instance, out LastTargetState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null || fSunAbLastTarget == null)
                return;
            __state.Active = true;
            __state.Prev = (Vector3)fSunAbLastTarget.GetValue(__instance);
        }

        private static Exception FinSunBeamAbAimAngle(object __instance, LastTargetState __state, Exception __exception)
        {
            if (__state.Active && __instance != null && fSunAbLastTarget != null)
                fSunAbLastTarget.SetValue(__instance, __state.Prev);
            return __exception;
        }

        private static void PostSunBeamAbilityExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            FieldV2SilentDriftUtil.ScribeIntVec3HashSet(__instance, fSunAbHitCells, "mp_sunBeamAbHitCells");
            FieldV2SilentDriftUtil.ScribeVector3(__instance, fSunAbLastTarget, "mp_sunBeamAbLastTargetPos");
            FieldV2SilentDriftUtil.ScribeIntVec3(__instance, fSunAbShotSource, "mp_sunBeamAbShotSourceCell", IntVec3.Invalid);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
                FieldV2SilentDriftUtil.RebuildPathCellsFromPath(__instance, fSunAbPath, fSunAbPathCells);
        }
    }

    // =========================================================================
    // 26h. dankpyon.medieval.overhaul — WorkGiver_DoMending.StartOrResumeBillJob
    //      UI makingFor pin + tmpMissingUniqueIngredients clear + JobOnThing UI guard
    // =========================================================================
    [MpCompatFor("dankpyon.medieval.overhaul")]
    public class FieldV2SilentDriftMedievalOverhaul
    {
        private static FieldInfo fTmpMissingUnique;
        private static readonly MethodInfo MRemoveIncompletable =
            AccessTools.Method(typeof(BillStack), nameof(BillStack.RemoveIncompletableBills), Type.EmptyTypes);
        private static readonly MethodInfo MRemoveIncompletableSafe =
            AccessTools.Method(typeof(FieldV2SilentDriftMedievalOverhaul), nameof(RemoveIncompletableIfNotMpUi), new[] { typeof(BillStack) });

        private struct MakingForState
        {
            public bool Pinned;
            public Pawn Prev;
        }

        public FieldV2SilentDriftMedievalOverhaul(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2SilentDriftMedievalOverhaul);
                int patched = 0;
                var wgType = AccessTools.TypeByName("MedievalOverhaul.WorkGiver_DoMending");
                if (wgType != null)
                {
                    fTmpMissingUnique = AccessTools.DeclaredField(wgType, "tmpMissingUniqueIngredients");
                    if (fTmpMissingUnique != null)
                    {
                        Track2SMF.RegisterReset(() => Track2SMF.ClearFieldCollection(fTmpMissingUnique, null));
                        patched++;
                    }
                    var mStartOrResume = AccessTools.DeclaredMethod(wgType, "StartOrResumeBillJob",
                        new[] { typeof(Pawn), typeof(IBillGiver), typeof(bool) });
                    if (Track2SMF.Patch(mStartOrResume, me,
                        prefix: nameof(PreStartOrResumeBillJob),
                        finalizer: nameof(FinStartOrResumeBillJob),
                        prefixPriority: Priority.First,
                        label: "MedievalOverhaul WorkGiver_DoMending.StartOrResumeBillJob UI guard"))
                        patched++;

                    var mJobOnThing = AccessTools.DeclaredMethod(wgType, "JobOnThing",
                        new[] { typeof(Pawn), typeof(Thing), typeof(bool) });
                    if (Track2SMF.Patch(mJobOnThing, me, transpiler: nameof(TranspileJobOnThing),
                        label: "MedievalOverhaul WorkGiver_DoMending.JobOnThing RemoveIncompletableBills UI guard"))
                        patched++;
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}dankpyon.medieval.overhaul: patched {patched}/3 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "dankpyon.medieval.overhaul init failed: " + ex);
            }
        }

        private static void PreStartOrResumeBillJob(Pawn pawn, out MakingForState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer)
                return;
            Track2SMF.ClearFieldCollection(fTmpMissingUnique, null);
            if (MP.InInterface && !MP.IsExecutingSyncCommand)
            {
                __state.Pinned = true;
                __state.Prev = FloatMenuMakerMap.makingFor;
                FloatMenuMakerMap.makingFor = pawn;
            }
        }

        private static Exception FinStartOrResumeBillJob(MakingForState __state, Exception __exception)
        {
            if (MP.IsInMultiplayer)
                Track2SMF.ClearFieldCollection(fTmpMissingUnique, null);
            if (__state.Pinned)
                FloatMenuMakerMap.makingFor = __state.Prev;
            return __exception;
        }

        public static void RemoveIncompletableIfNotMpUi(BillStack stack)
        {
            if (stack == null)
                return;
            if (MP.IsInMultiplayer && MP.InInterface && !MP.IsExecutingSyncCommand)
                return;
            stack.RemoveIncompletableBills();
        }

        private static IEnumerable<CodeInstruction> TranspileJobOnThing(IEnumerable<CodeInstruction> instructions)
        {
            int count = 0;
            foreach (var ci in instructions)
            {
                if (MRemoveIncompletable != null && MRemoveIncompletableSafe != null && ci.Calls(MRemoveIncompletable))
                {
                    count++;
                    yield return new CodeInstruction(OpCodes.Call, MRemoveIncompletableSafe) { labels = ci.labels, blocks = ci.blocks };
                }
                else
                {
                    yield return ci;
                }
            }
            if (count == 0)
                Log.Warning(FieldV2SilentDriftUtil.Tag + "MedievalOverhaul.WorkGiver_DoMending.JobOnThing: transpiler matched 0 RemoveIncompletableBills calls.");
        }
    }

    // =========================================================================
    // 26i. maux36.rimbody — JobDriver_Jogging.ExposeData scribes joygainfactor
    //      and preserves loaded value across post-load SetupToils
    // =========================================================================
    [MpCompatFor("maux36.rimbody")]
    public class FieldV2SilentDriftRimbody
    {
        private sealed class LoadedJoyFactor
        {
            public float Value;
        }

        private static Type tJogging;
        private static FieldInfo fJoyGainFactor;
        private static readonly ConditionalWeakTable<object, LoadedJoyFactor> LoadedFactors =
            new ConditionalWeakTable<object, LoadedJoyFactor>();

        public FieldV2SilentDriftRimbody(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2SilentDriftRimbody);
                int patched = 0;
                tJogging = AccessTools.TypeByName("Maux36.Rimbody.JobDriver_Jogging");
                if (tJogging != null)
                {
                    fJoyGainFactor = AccessTools.DeclaredField(tJogging, "joygainfactor");
                    var mExpose = AccessTools.DeclaredMethod(tJogging, "ExposeData", Type.EmptyTypes);
                    if (fJoyGainFactor != null && Track2SMF.Patch(mExpose, me, postfix: nameof(PostJoggingExposeData),
                        label: "Rimbody JobDriver_Jogging.ExposeData joygainfactor"))
                        patched++;

                    var mSetupToils = AccessTools.DeclaredMethod(typeof(JobDriver), "SetupToils", Type.EmptyTypes);
                    if (fJoyGainFactor != null && Track2SMF.Patch(mSetupToils, me, postfix: nameof(PostSetupToils),
                        label: "Rimbody JobDriver_Jogging preserve joygainfactor on reload"))
                        patched++;
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}maux36.rimbody: patched {patched}/2 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "maux36.rimbody init failed: " + ex);
            }
        }

        private static void PostJoggingExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || fJoyGainFactor == null)
                return;
            FieldV2SilentDriftUtil.ScribeFloat(__instance, fJoyGainFactor, "mp_rimbodyJoyGainFactor", 1f);
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                var box = LoadedFactors.GetOrCreateValue(__instance);
                box.Value = (float)fJoyGainFactor.GetValue(__instance);
            }
        }

        private static void PostSetupToils(JobDriver __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null || tJogging == null || !tJogging.IsInstanceOfType(__instance))
                return;
            if (LoadedFactors.TryGetValue(__instance, out var box))
            {
                LoadedFactors.Remove(__instance);
                fJoyGainFactor?.SetValue(__instance, box.Value);
            }
        }
    }

    // =========================================================================
    // 26j. forti.rimjoust — TournamentManager.ExposeData scribes _postOf and
    //      periodic tick counters (_horseTicks, _sweepTicks, _shooTicks, _gatherTicks)
    // =========================================================================
    [MpCompatFor("forti.rimjoust")]
    public class FieldV2SilentDriftRimJoust
    {
        private sealed class PostOfWorkingLists
        {
            public List<Pawn> Keys;
            public List<IntVec3> Vals;
        }

        private static FieldInfo fPostOf;
        private static FieldInfo fHorseTicks;
        private static FieldInfo fSweepTicks;
        private static FieldInfo fShooTicks;
        private static FieldInfo fGatherTicks;

        private static readonly ConditionalWeakTable<object, PostOfWorkingLists> WorkingLists =
            new ConditionalWeakTable<object, PostOfWorkingLists>();

        public FieldV2SilentDriftRimJoust(ModContentPack mod)
        {
            try
            {
                int patched = 0;
                var tmType = AccessTools.TypeByName("RimJoust.Tournament.TournamentManager");
                if (tmType != null)
                {
                    fPostOf = AccessTools.DeclaredField(tmType, "_postOf");
                    fHorseTicks = AccessTools.DeclaredField(tmType, "_horseTicks");
                    fSweepTicks = AccessTools.DeclaredField(tmType, "_sweepTicks");
                    fShooTicks = AccessTools.DeclaredField(tmType, "_shooTicks");
                    fGatherTicks = AccessTools.DeclaredField(tmType, "_gatherTicks");

                    var mExpose = AccessTools.DeclaredMethod(tmType, "ExposeData", Type.EmptyTypes);
                    if (Track2SMF.Patch(mExpose, typeof(FieldV2SilentDriftRimJoust),
                        postfix: nameof(PostTournamentExposeData),
                        label: "RimJoust TournamentManager.ExposeData timers + _postOf"))
                        patched++;
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}forti.rimjoust: patched {patched}/1 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "forti.rimjoust init failed: " + ex);
            }
        }

        private static void PostTournamentExposeData(object __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;

            FieldV2SilentDriftUtil.ScribeInt(__instance, fHorseTicks, "mp_rjHorseTicks", 0);
            FieldV2SilentDriftUtil.ScribeInt(__instance, fSweepTicks, "mp_rjSweepTicks", 0);
            FieldV2SilentDriftUtil.ScribeInt(__instance, fShooTicks, "mp_rjShooTicks", 0);
            FieldV2SilentDriftUtil.ScribeInt(__instance, fGatherTicks, "mp_rjGatherTicks", 0);

            if (fPostOf == null || fPostOf.GetValue(__instance) is not Dictionary<Pawn, IntVec3> postOf)
                return;

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                var entries = new List<KeyValuePair<Pawn, IntVec3>>(postOf.Count);
                foreach (var kv in postOf)
                {
                    if (kv.Key != null && !kv.Key.Destroyed)
                        entries.Add(kv);
                }
                entries.Sort((a, b) => a.Key.thingIDNumber.CompareTo(b.Key.thingIDNumber));
                var keys = new List<Pawn>(entries.Count);
                var vals = new List<IntVec3>(entries.Count);
                for (int i = 0; i < entries.Count; i++)
                {
                    keys.Add(entries[i].Key);
                    vals.Add(entries[i].Value);
                }
                Scribe_Collections.Look(ref keys, "mp_rjPostOfKeys", LookMode.Reference);
                Scribe_Collections.Look(ref vals, "mp_rjPostOfVals", LookMode.Value);
            }
            else if (Scribe.mode == LoadSaveMode.LoadingVars || Scribe.mode == LoadSaveMode.ResolvingCrossRefs)
            {
                var box = WorkingLists.GetOrCreateValue(__instance);
                Scribe_Collections.Look(ref box.Keys, "mp_rjPostOfKeys", LookMode.Reference);
                Scribe_Collections.Look(ref box.Vals, "mp_rjPostOfVals", LookMode.Value);
            }
            else if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (WorkingLists.TryGetValue(__instance, out var box))
                {
                    WorkingLists.Remove(__instance);
                    postOf.Clear();
                    if (box.Keys != null && box.Vals != null)
                    {
                        int n = Math.Min(box.Keys.Count, box.Vals.Count);
                        for (int i = 0; i < n; i++)
                        {
                            var p = box.Keys[i];
                            if (p != null)
                                postOf[p] = box.Vals[i];
                        }
                    }
                }
            }
        }
    }

    // =========================================================================
    // 26k. jaeger972.factionterritories2 — GrandEducation.FinalizeInit populates
    //      trained synchronously in MP (+ lazy safeguard on Student/Tracks)
    // =========================================================================
    [MpCompatFor("jaeger972.factionterritories2")]
    public class FieldV2SilentDriftHegemony
    {
        private static FieldInfo fTrained;
        private static MethodInfo mCompCurrent;
        private static MethodInfo mCompStates;
        private static FieldInfo fEducationStudents;
        private static FieldInfo fStudentPawn;

        private static readonly ConditionalWeakTable<object, object> PopulatedInstances =
            new ConditionalWeakTable<object, object>();

        public FieldV2SilentDriftHegemony(ModContentPack mod)
        {
            try
            {
                var me = typeof(FieldV2SilentDriftHegemony);
                int patched = 0;
                var geType = AccessTools.TypeByName("FactionTerritories2.GrandEducation");
                var compType = AccessTools.TypeByName("FactionTerritories2.Component");
                var stateType = AccessTools.TypeByName("FactionTerritories2.SettlementState");
                var studentType = AccessTools.TypeByName("FactionTerritories2.EducationStudent");

                if (geType != null && compType != null && stateType != null && studentType != null)
                {
                    fTrained = AccessTools.DeclaredField(geType, "trained");
                    mCompCurrent = AccessTools.PropertyGetter(compType, "Current");
                    mCompStates = AccessTools.PropertyGetter(compType, "States");
                    fEducationStudents = AccessTools.Field(stateType, "educationStudents");
                    fStudentPawn = AccessTools.Field(studentType, "pawn");

                    if (fTrained != null && mCompCurrent != null && mCompStates != null
                        && fEducationStudents != null && fStudentPawn != null)
                    {
                        var mFin = AccessTools.DeclaredMethod(geType, "FinalizeInit", new[] { typeof(bool) });
                        if (Track2SMF.Patch(mFin, me, postfix: nameof(PostFinalizeInit),
                            label: "Hegemony GrandEducation.FinalizeInit sync populate"))
                            patched++;

                        var mStudent = AccessTools.DeclaredMethod(geType, "Student", new[] { typeof(Pawn) });
                        var mTracks = AccessTools.DeclaredMethod(geType, "Tracks", new[] { typeof(Pawn) });
                        if (Track2SMF.Patch(mStudent, me, prefix: nameof(PreEnsurePopulated),
                            label: "Hegemony GrandEducation.Student ensure populated"))
                            patched++;
                        if (Track2SMF.Patch(mTracks, me, prefix: nameof(PreEnsurePopulated),
                            label: "Hegemony GrandEducation.Tracks ensure populated"))
                            patched++;
                    }
                }
                Log.Message($"{FieldV2SilentDriftUtil.Tag}jaeger972.factionterritories2: patched {patched}/3 targets.");
            }
            catch (Exception ex)
            {
                Log.Error(FieldV2SilentDriftUtil.Tag + "jaeger972.factionterritories2 init failed: " + ex);
            }
        }

        private static void PopulateTrained(WorldComponent ge)
        {
            if (ge == null || Find.World != ge.world)
                return;
            var comp = mCompCurrent.Invoke(null, null);
            if (comp == null)
                return;
            if (fTrained.GetValue(ge) is not IDictionary trained)
                return;
            trained.Clear();
            if (mCompStates.Invoke(comp, null) is IEnumerable states)
            {
                foreach (var state in states)
                {
                    if (state == null)
                        continue;
                    if (fEducationStudents.GetValue(state) is IEnumerable students)
                    {
                        foreach (var stu in students)
                        {
                            if (stu == null)
                                continue;
                            var pawn = fStudentPawn.GetValue(stu) as Pawn;
                            if (pawn != null)
                                trained[pawn] = stu;
                        }
                    }
                }
            }
            PopulatedInstances.Remove(ge);
            PopulatedInstances.Add(ge, ge);
        }

        private static void PostFinalizeInit(WorldComponent __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            PopulateTrained(__instance);
        }

        private static void PreEnsurePopulated(WorldComponent __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            if (PopulatedInstances.TryGetValue(__instance, out _))
                return;
            PopulateTrained(__instance);
        }
    }
}
