using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>MIM - WH40k Core: body snatcher draw/sim isolation (FIXES row 390, Fold 6) + Wulfen Rand redirect (FIXES row 464)</summary>
    /// <remarks>
    /// EMWH_PawnBodySnatcher patches PawnRenderNode_Body/Head.GraphicFor and HumanlikeMeshPoolUtility.GetHumanlikeHairSetForPawn.
    /// Its prefixes write the saved story.bodyType, story.hairDef, story.headType and style.beardDef / faceTattoo / bodyTattoo from
    /// the draw path, so only a PC that draws the pawn changes saved state while the headless arbiter keeps the old values and later
    /// splits Rand (Pawn_StyleTracker.HasAnyUnwantedStyleItem).
    /// Fold 6 (merged from SWC MimBodySnatcherSimFix):
    ///  1. Draw side: Priority.First prefix snapshots the 6 fields into a zero-alloc struct Snap and Priority.Last finalizer restores
    ///     them using direct publicized field writes (avoiding ModLister.CheckIdeology in Tattoo property setters).
    ///  2. Sim side: runs MIM's own ApplyAppearanceModifications + ApplyHeadModifications from the simulation on every PC/arbiter
    ///     at Pawn.SpawnSetup, Pawn_ApparelTracker.Notify_ApparelAdded/Removed, Pawn_GeneTracker.Notify_GenesChanged, and a 250-tick
    ///     safety net in Pawn.Tick.
    /// All-or-nothing install check verifies all 3 reflected MIM methods and all 8 vanilla methods before patching any of the 8;
    /// every draw and sim hook is MP.IsInMultiplayer-gated (zero SP runtime effect) and switchable via LabOff.Row(390).
    /// PatchWolfenRand() (row 464) remains independent.
    /// </remarks>
    [MpCompatFor("emitbreaker.MIM.WH40k.Core")]
    internal class MimWh40kBodySnatcher
    {
        private const string LogPrefix = "[MPCompat - MIM body snatcher] ";
        private const int NetInterval = 250;
        private const string SnatcherTypeName = "MIM40kFactions.HarmonyPatches.EMWH_PawnBodySnatcher";
        private const string ManagerTypeName = "MIM40kFactions.Utility_BodySnatcherManager";

        private struct Snap
        {
            public bool ok;
            public BodyTypeDef body;
            public HeadTypeDef head;
            public HairDef hair;
            public BeardDef beard;
            public TattooDef faceTattoo;
            public TattooDef bodyTattoo;
        }

        private static bool simActive;
        private static Func<Pawn, object> getExtension;
        private static MethodInfo applyAppearance;
        private static MethodInfo applyHead;
        private static int errorsLogged;

        // FIXES row 464: Utility_WolfenMutation.DoMutationConsideration rolls Wulfen / Long Fang / Space Wolves with a
        // time-seeded private static System.Random, so every PC rolls a different class. It is called from
        // Hediff_Mutation_WulfenNPC.Tick -> DoMutation (hediff tick, in the simulation). In Multiplayer the roll now comes from Verse.Rand
        // through PatchingUtilities.RandRedirector. The Rubric copy only rolls Next(1,100) against a limit it never passes: not patched.
        private static readonly FieldInfo wolfenRand = AccessTools.Field(AccessTools.TypeByName("MIM40kFactions.Utility_WolfenMutation") ?? AccessTools.TypeByName("Utility_WolfenMutation"), "rand");

        private static void PatchWolfenRand()
        {
            if (LabOff.Row(464))
            {
                Log.Message(LogPrefix + "row 464 switched off by the lab, Wulfen roll still uses System.Random");
                return;
            }
            var wolfenType = AccessTools.TypeByName("MIM40kFactions.Utility_WolfenMutation") ?? AccessTools.TypeByName("Utility_WolfenMutation");
            if (wolfenType == null)
            {
                Log.Message(LogPrefix + "row 464: Utility_WolfenMutation retired upstream (replaced by RaceConversion), skipped");
                return;
            }
            var method = AccessTools.Method(wolfenType, "DoMutationConsideration");
            if (method == null || wolfenRand == null || wolfenRand.FieldType != typeof(Random))
            {
                Log.Error(LogPrefix + "row 464: Utility_WolfenMutation.DoMutationConsideration or its rand field not found, the Wulfen roll can desync");
                return;
            }
            MpCompat.harmony.Patch(method, transpiler: new HarmonyMethod(typeof(MimWh40kBodySnatcher), nameof(UseRandRedirector)));
            Log.Message(LogPrefix + "row 464: Wulfen / Long Fang / Space Wolves roll uses Verse.Rand in Multiplayer");
        }

        internal static IEnumerable<CodeInstruction> UseRandRedirector(IEnumerable<CodeInstruction> instr)
        {
            var helper = AccessTools.Method(typeof(MimWh40kBodySnatcher), nameof(GetWolfenRand));
            var found = false;
            foreach (var ci in instr)
            {
                if (ci.opcode == OpCodes.Ldsfld && ci.operand as FieldInfo == wolfenRand)
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = helper;
                    found = true;
                }
                yield return ci;
            }
            if (!found) Log.Error(LogPrefix + "row 464: no read of the rand field in DoMutationConsideration, the Wulfen roll can desync");
        }

        internal static Random GetWolfenRand() => MP.IsInMultiplayer ? PatchingUtilities.RandRedirector.Instance : (Random)wolfenRand.GetValue(null);

        public MimWh40kBodySnatcher(ModContentPack mod)
        {
            PatchWolfenRand();
            try
            {
                InstallBodySnatcherGuard();
            }
            catch (Exception e)
            {
                Log.Error(LogPrefix + "patching failed: " + e);
            }
        }

        private static void InstallBodySnatcherGuard()
        {
            var snatcher = AccessTools.TypeByName(SnatcherTypeName);
            var manager = AccessTools.TypeByName(ManagerTypeName);
            var getExt = manager == null ? null : AccessTools.DeclaredMethod(manager, "GetBodySnatcherExtension", new[] { typeof(Pawn) });
            var apAppearance = FindApplyMethod(snatcher, "ApplyAppearanceModifications");
            var apHead = FindApplyMethod(snatcher, "ApplyHeadModifications");

            var body = AccessTools.DeclaredMethod(typeof(PawnRenderNode_Body), "GraphicFor", new[] { typeof(Pawn) });
            var head = AccessTools.DeclaredMethod(typeof(PawnRenderNode_Head), "GraphicFor", new[] { typeof(Pawn) });
            var hair = AccessTools.Method(typeof(HumanlikeMeshPoolUtility), "GetHumanlikeHairSetForPawn", new[] { typeof(Pawn), typeof(float), typeof(float) });

            var spawn = AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.SpawnSetup), new[] { typeof(Map), typeof(bool) });
            var worn = AccessTools.DeclaredMethod(typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.Notify_ApparelAdded), new[] { typeof(Apparel) });
            var removed = AccessTools.DeclaredMethod(typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.Notify_ApparelRemoved), new[] { typeof(Apparel) });
            var genes = AccessTools.DeclaredMethod(typeof(Pawn_GeneTracker), "Notify_GenesChanged", new[] { typeof(GeneDef) });
            var tick = AccessTools.DeclaredMethod(typeof(Pawn), "Tick", Type.EmptyTypes);

            // All-or-nothing validation: never install draw blocks without their matching sim apply.
            var missing = new List<string>();
            if (getExt == null || !getExt.IsStatic || getExt.ReturnType.IsValueType) missing.Add("Utility_BodySnatcherManager.GetBodySnatcherExtension(Pawn)");
            if (apAppearance == null) missing.Add("EMWH_PawnBodySnatcher.ApplyAppearanceModifications(Pawn, ext)");
            if (apHead == null) missing.Add("EMWH_PawnBodySnatcher.ApplyHeadModifications(Pawn, ext)");
            if (body == null) missing.Add("PawnRenderNode_Body.GraphicFor");
            if (head == null) missing.Add("PawnRenderNode_Head.GraphicFor");
            if (hair == null) missing.Add("HumanlikeMeshPoolUtility.GetHumanlikeHairSetForPawn");
            if (spawn == null) missing.Add("Pawn.SpawnSetup");
            if (worn == null) missing.Add("Pawn_ApparelTracker.Notify_ApparelAdded");
            if (removed == null) missing.Add("Pawn_ApparelTracker.Notify_ApparelRemoved");
            if (genes == null) missing.Add("Pawn_GeneTracker.Notify_GenesChanged");
            if (tick == null) missing.Add("Pawn.Tick");
            if (missing.Count > 0)
            {
                Log.Error(LogPrefix + "row 390 guard NOT active (all-or-nothing check failed), missing: " + string.Join(", ", missing));
                return;
            }

            getExtension = (Func<Pawn, object>)Delegate.CreateDelegate(typeof(Func<Pawn, object>), getExt);
            applyAppearance = apAppearance;
            applyHead = apHead;

            var me = typeof(MimWh40kBodySnatcher);
            var h = MpCompat.harmony;
            var pre = new HarmonyMethod(me, nameof(PreSnapshot)) { priority = Priority.First };
            var fin = new HarmonyMethod(me, nameof(FinRestore)) { priority = Priority.Last };
            foreach (var t in new MethodBase[] { body, head, hair })
                h.Patch(t, prefix: pre, finalizer: fin);

            // History 1.7+: EMWH_PawnBodySnatcher.TrySetupGraphPrefix writes pawn.story.headType during PawnRenderTree.TrySetupGraphIfNeeded.
            bool graphGuarded = false;
            if (AccessTools.DeclaredMethod(snatcher, "TrySetupGraphPrefix") != null)
            {
                var trySetupGraph = AccessTools.DeclaredMethod(typeof(PawnRenderTree), "TrySetupGraphIfNeeded");
                if (trySetupGraph != null)
                {
                    h.Patch(trySetupGraph,
                        prefix: new HarmonyMethod(me, nameof(PreRenderTreeHeadSnapshot)) { priority = Priority.First },
                        finalizer: new HarmonyMethod(me, nameof(FinRenderTreeHeadRestore)) { priority = Priority.Last });
                    graphGuarded = true;
                }
            }

            h.Patch(spawn, postfix: new HarmonyMethod(me, nameof(SpawnPostfix)));
            var apparelPost = new HarmonyMethod(me, nameof(ApparelPostfix));
            h.Patch(worn, postfix: apparelPost);
            h.Patch(removed, postfix: apparelPost);
            h.Patch(genes, postfix: new HarmonyMethod(me, nameof(GenesPostfix)));
            h.Patch(tick, postfix: new HarmonyMethod(me, nameof(TickPostfix)));

            simActive = true;
            Log.Message(LogPrefix + "row 390 active (" + (graphGuarded ? "4" : "3") + " draw snapshot/restore + 5 sim apply hooks, every " + NetInterval + " ticks safety net).");
        }

        private static MethodInfo FindApplyMethod(Type snatcher, string name)
        {
            if (snatcher == null) return null;
            foreach (var m in AccessTools.GetDeclaredMethods(snatcher))
            {
                if (m.Name != name || !m.IsStatic || m.ReturnType != typeof(void))
                    continue;
                var p = m.GetParameters();
                if (p.Length == 2 && p[0].ParameterType == typeof(Pawn) && !p[1].ParameterType.IsValueType)
                    return m;
            }
            return null;
        }

        private static Snap Take(Pawn pawn)
        {
            var s = new Snap();
            if (pawn == null) return s;
            var story = pawn.story;
            var style = pawn.style;
            if (story != null)
            {
                s.body = story.bodyType;
                s.head = story.headType;
                s.hair = story.hairDef;
            }
            if (style != null)
            {
                s.beard = style.beardDef;
                s.faceTattoo = style.faceTattoo;
                s.bodyTattoo = style.bodyTattoo;
            }
            s.ok = story != null || style != null;
            return s;
        }

        private static void Give(Pawn pawn, Snap s)
        {
            if (!s.ok || pawn == null) return;
            var story = pawn.story;
            var style = pawn.style;
            if (story != null)
            {
                if (story.bodyType != s.body) story.bodyType = s.body;
                if (story.headType != s.head) story.headType = s.head;
                if (story.hairDef != s.hair) story.hairDef = s.hair;
            }
            if (style != null)
            {
                if (style.beardDef != s.beard) style.beardDef = s.beard;
                // Direct publicized fields avoid ModLister.CheckIdeology in FaceTattoo / BodyTattoo setters.
                if (style.faceTattoo != s.faceTattoo) style.faceTattoo = s.faceTattoo;
                if (style.bodyTattoo != s.bodyTattoo) style.bodyTattoo = s.bodyTattoo;
            }
        }

        private static void PreSnapshot(Pawn pawn, out Snap __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || LabOff.Row(390)) return;
            try { __state = Take(pawn); }
            catch (Exception e) { Fail("snapshot", e); }
        }

        private static void FinRestore(Pawn pawn, Snap __state)
        {
            if (!__state.ok || !MP.IsInMultiplayer || LabOff.Row(390)) return;
            try { Give(pawn, __state); }
            catch (Exception e) { Fail("restore", e); }
        }

        private static void PreRenderTreeHeadSnapshot(PawnRenderTree __instance, out (bool ok, HeadTypeDef head) __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || LabOff.Row(390) || __instance?.pawn?.story == null) return;
            __state = (true, __instance.pawn.story.headType);
        }

        private static void FinRenderTreeHeadRestore(PawnRenderTree __instance, (bool ok, HeadTypeDef head) __state)
        {
            if (!__state.ok || !MP.IsInMultiplayer || LabOff.Row(390) || __instance?.pawn?.story == null) return;
            if (__instance.pawn.story.headType != __state.head)
                __instance.pawn.story.headType = __state.head;
        }

        private static bool ApplyFor(Pawn pawn)
        {
            if (!simActive || pawn == null || LabOff.Row(390))
                return false;
            try
            {
                if (pawn.story == null && pawn.style == null)
                    return false;
                if (pawn.RaceProps == null || !pawn.RaceProps.Humanlike)
                    return false;
                object ext = getExtension(pawn);
                if (ext == null)
                    return false;
                var before = Take(pawn);
                var args = new object[] { pawn, ext };
                applyAppearance.Invoke(null, args);
                applyHead.Invoke(null, args);
                var after = Take(pawn);
                bool changed = before.body != after.body
                    || before.head != after.head
                    || before.hair != after.hair
                    || before.beard != after.beard
                    || before.faceTattoo != after.faceTattoo
                    || before.bodyTattoo != after.bodyTattoo;
                if (changed)
                    MarkDirty(pawn);
                return changed;
            }
            catch (Exception e)
            {
                Fail("sim apply for pawn id " + pawn.thingIDNumber, e);
                return false;
            }
        }

        private static void MarkDirty(Pawn pawn)
        {
            try { pawn.Drawer?.renderer?.SetAllGraphicsDirty(); }
            catch { }
        }

        private static void Fail(string what, Exception e)
        {
            if (errorsLogged++ < 5)
                Log.Error(LogPrefix + what + " failed: " + e.GetBaseException());
        }

        private static void SpawnPostfix(Pawn __instance)
        {
            if (!MP.IsInMultiplayer) return;
            ApplyFor(__instance);
        }

        private static void ApparelPostfix(Pawn_ApparelTracker __instance)
        {
            if (!MP.IsInMultiplayer) return;
            ApplyFor(__instance?.pawn);
        }

        private static void GenesPostfix(Pawn_GeneTracker __instance)
        {
            if (!MP.IsInMultiplayer) return;
            ApplyFor(__instance?.pawn);
        }

        private static void TickPostfix(Pawn __instance)
        {
            if (!MP.IsInMultiplayer) return;
            if (__instance.IsHashIntervalTick(NetInterval) && __instance.RaceProps is { Humanlike: true })
                ApplyFor(__instance);
        }
    }
}
