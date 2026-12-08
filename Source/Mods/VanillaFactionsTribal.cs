using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI.Group;
using Verse.Profile;

namespace Multiplayer.Compat
{
    /// <summary>Vanilla Factions Expanded - Tribals by Oskar Potocki, xrushha, Taranchuk, Sarg Bjornson</summary>
    /// <see href="https://github.com/Vanilla-Expanded/VanillaFactionsExpanded-Tribals"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3079786283"/>
    [MpCompatFor("OskarPotocki.VFE.Tribals")]
    public class VanillaFactionsTribal
    {
        #region Wild men relations (row 520)

        // FIXES row 520 (27 Nov 2026): the wild-men quest node and the raid helper read Faction.OfPlayer from the world tick / quest part
        // signal, where multifaction MP has the spectator faction as OfPlayer, so the hostile relation went to the spectator, not to the
        // player faction that owns the quest map. QuestNode_Root_WildMen.GenerateSite(points, aroundTile) has one read (relation list seed);
        // its caller RunInt passes map.Tile of the quest map, so the map is found by tile. Utils.MakeWildmenRaid(wildmen, map, ...) has three
        // (hostile test, SetRelationDirect, controllerPawn test), map is argument 1. PlayerFactionForTick.ForMap fits both: it returns the
        // map's own player faction when it differs from OfPlayer in MP, else OfPlayer. GenStep_WildMen and MapGenerator_GenerateMap_Patch
        // (row 521) are NOT patched: they run under the acting faction (see SLICE1_FIX.md Part 1 step 3), and a site map's ParentFaction is
        // the wild-men faction, so ForMap would return OfPlayer there anyway.
        private static void WildMenFaction520()
        {
            const string logPrefix = "[MPCompat - VFE Tribals] ";
            if (LabOff.Row(520))
            {
                Log.Message(logPrefix + "row 520 switched off by the lab, wild men relations stay on OfPlayer");
                return;
            }

            var patched = 0;
            var quest = AccessTools.DeclaredMethod(AccessTools.TypeByName("VFETribals.QuestNode_Root_WildMen"), "GenerateSite");
            if (quest != null)
            {
                MpCompat.harmony.Patch(quest, transpiler: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(SwapQuestNodeOfPlayer)));
                patched++;
            }
            else Log.Error(logPrefix + "row 520: QuestNode_Root_WildMen.GenerateSite not found");

            var raid = AccessTools.DeclaredMethod(AccessTools.TypeByName("VFETribals.Utils"), "MakeWildmenRaid");
            if (raid != null)
            {
                MpCompat.harmony.Patch(raid, transpiler: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(SwapRaidOfPlayer)));
                patched++;
            }
            else Log.Error(logPrefix + "row 520: Utils.MakeWildmenRaid not found");

            if (patched > 0)
                Log.Message(logPrefix + "row 520: wild men quest relation and raid relation use the map's player faction in multifaction (" + patched + " methods)");
        }

        // GenerateSite(float points, int aroundTile): static, tile is argument 1; one OfPlayer read.
        private static IEnumerable<CodeInstruction> SwapQuestNodeOfPlayer(IEnumerable<CodeInstruction> instr)
        {
            var forTile = AccessTools.Method(typeof(VanillaFactionsTribal), nameof(ForTile));
            var count = 0;
            foreach (var ci in instr)
            {
                if (ci.Calls(PlayerFactionForTick.OfPlayerGetter))
                {
                    var load = new CodeInstruction(OpCodes.Ldarg_1);
                    load.labels.AddRange(ci.labels);
                    ci.labels.Clear();
                    count++;
                    yield return load;
                    yield return new CodeInstruction(OpCodes.Call, forTile);
                }
                else yield return ci;
            }
            if (count != 1)
                Log.Error("[MPCompat - VFE Tribals] row 520: QuestNode_Root_WildMen.GenerateSite has " + count + " Faction.OfPlayer reads, expected 1");
        }

        // MakeWildmenRaid(List<Pawn> wildmen, Map map, TaggedString letterLabel, TaggedString letterText): static, map is argument 1; three reads.
        private static IEnumerable<CodeInstruction> SwapRaidOfPlayer(IEnumerable<CodeInstruction> instr) =>
            PlayerFactionForTick.SwapOfPlayer(instr, () => new CodeInstruction(OpCodes.Ldarg_1), 3, "VFETribals.Utils.MakeWildmenRaid");

        /// <summary>The player faction for the quest map found by its world tile; Faction.OfPlayer when there is none.</summary>
        public static Faction ForTile(int tile)
        {
            if (!MP.IsInMultiplayer) return Faction.OfPlayer;
            var map = Find.Maps.FirstOrDefault(m => m.Tile.tileId == tile);
            return PlayerFactionForTick.ForMap(map);
        }

        #endregion

        #region Main patch

        public VanillaFactionsTribal(ModContentPack mod)
        {
            // Needs to be done late or will cause issues with resource loading from non-main thread.
            LongEventHandler.ExecuteWhenFinished(() => MpCompatPatchLoader.LoadPatch(this));

            WildMenFaction520();
            TribalsEraStore.Install(MpCompat.harmony);   // row 523: one era per player faction
            InstallVfetMultifactionFixes();

            #region Gizmos

            {
                // Light (0)/extinguish (2) large fire, cancel: lighting(1)/extinguishing(3)
                MpCompat.RegisterLambdaDelegate("VFETribals.LargeFire", "GetGizmos", 0, 1, 2, 3);
            }

            #endregion

            #region Choice Letters

            {
                // Neither of the choice letters has a timeout, so we don't need to deal with that.
                // Accept (0), reject with a chance of raid (1)
                var type = AccessTools.TypeByName("VFETribals.ChoiceLetter_WildMenJoin");
                // cu22: ordinal 0 is the static Where predicate in <>c (not serializable, not an action); accept and reject
                // are ordinals 1 and 2 and live in a closure (this + targetMap), so they need delegate syncing.
                MpCompat.RegisterLambdaDelegate(type, "Choices", MethodType.Getter, 1, 2);
                Log.Message("[MPCompat - FULL1127 V] VFETribals: ChoiceLetter_WildMenJoin accept/reject registered as closure delegates");
            }

            #endregion

            #region Cornerstones

            {
                var type = customizeCornerstonesWindowType = AccessTools.TypeByName("VFETribals.Window_CustomizeCornerstones");
                fillCornerstoneDefsMethod = MethodInvoker.GetHandler(
                    AccessTools.DeclaredMethod(type, "FillCornerstoneDefs"));

                type = AccessTools.TypeByName("VFETribals.GameComponent_Tribals");
                tribalsGameCompInstance = AccessTools.StaticFieldRefAccess<GameComponent>(AccessTools.DeclaredField(type, "Instance"));
                MP.RegisterSyncMethod(type, "AddCornerstone")
                    .SetPostInvoke(PostAddCornerstone);
            }

            #endregion
        }

        #endregion

        #region Cornerstones

        // GameComponent_Tribals
        private static AccessTools.FieldRef<GameComponent> tribalsGameCompInstance;
        [MpCompatSyncField("VFETribals.GameComponent_Tribals", "ethos")]
        protected static ISyncField tribalsGameCompEthosField;
        [MpCompatSyncField("VFETribals.GameComponent_Tribals", "ethosLocked")]
        protected static ISyncField tribalsGameCompEthosLockedField;

        // Window_CustomizeCornerstones
        private static Type customizeCornerstonesWindowType;
        private static FastInvokeHandler fillCornerstoneDefsMethod;

        [MpCompatPrefix("VFETribals.GameComponent_Tribals", "AddCornerstone")]
        private static bool PreAddCornerstone(object __instance, Def def)
        {
            if (!MP.IsInMultiplayer || !MP.IsExecutingSyncCommand)
                return true;

            // Row 523: the command runs under the acting faction; make sure the live fields are that faction's before they are read.
            // (Fields are read here, after Ensure, not injected: injected values would be read before this method runs.)
            TribalsEraStore.Ensure();
            var points = (int)AccessTools.Field(__instance.GetType(), "availableCornerstonePoints").GetValue(__instance);
            var cornerstones = (IList)AccessTools.Field(__instance.GetType(), "cornerstones").GetValue(__instance);

            // Make sure that after syncing the cornerstone selection we're not in a situation where
            // either two players pick a cornerstone at a similar time, or a repeated sync happened,
            // by ensuring that there's still free points to select a cornerstone, and that it
            // wasn't selected by the player yet.
            return points > 0 && !cornerstones.Contains(def);
        }

        internal static bool ShouldRefreshWindows()
        {
            if (LabOff.Row(529) || !MP.IsInMultiplayer || !TribalsEraStore.IsActive()) return true;
            var local = TribalsEraStore.RealPlayer();
            return local == null || Faction.OfPlayer == local;
        }

        private static void PostAddCornerstone(object instance, object[] args)
        {
            // Row 529: the command runs on every PC under the acting faction; only the PC whose local faction acted has a window to refill
            if (!ShouldRefreshWindows()) return;
            // Ensure the list of cornerstones the player sees is up-to-date after picking one
            foreach (var window in Find.WindowStack.Windows)
            {
                if (customizeCornerstonesWindowType.IsInstanceOfType(window))
                    fillCornerstoneDefsMethod(window);
            }
        }

        [MpCompatPrefix("VFETribals.Window_CustomizeCornerstones", "DoWindowContents")]
        [MpCompatPrefix("VFETribals.Dialog_EditEthos", "ApplyChanges")]
        private static void PreEthosFieldWatch()
        {
            if (!MP.IsInMultiplayer)
                return;

            TribalsEraStore.Ensure();   // row 523
            var gameComp = tribalsGameCompInstance();
            MP.WatchBegin();
            tribalsGameCompEthosField.Watch(gameComp);
            tribalsGameCompEthosLockedField.Watch(gameComp);
        }

        [MpCompatPostfix("VFETribals.Window_CustomizeCornerstones", "DoWindowContents")]
        [MpCompatPostfix("VFETribals.Dialog_EditEthos", "ApplyChanges")]
        private static void PostEthosFieldWatch()
        {
            if (MP.IsInMultiplayer)
                MP.WatchEnd();
        }

        #endregion

        #region VFET-1..10 Multifaction & Determinism Fixes

        private const string VfetLogPrefix = "[MPCompat - VFE Tribals] ";

        private static Type pageConfigIdeoColonistsType;
        private static Type pageConfigFluidIdeoColonistsType;
        private static FieldInfo pageConfigLetterField;
        private static FieldInfo pageConfigFluidLetterField;
        private static Type choiceLetterConfigIdeoType;
        private static MethodInfo tryRegisterAdvancementMethod;

        private static FieldInfo vfetWildMenSiteField;
        private static FieldInfo vfetWildMenFactionDefField;
        private static FieldInfo vfetCultureField;
        private static FieldInfo vfetFloorPaintingField;
        private static FieldInfo vfetStrangerInBlackField;
        private static Type vfetLordJobFleeType;

        private static FieldInfo largeFiresHashSetField;
        private static MethodInfo largeFiresClearMethod;

        private static MethodInfo getCachedWorkTypesMethod;
        private static MethodInfo getCachedWorkTagsMethod;
        private static FieldInfo vfetUtilsWorkTagsField;

        private static FieldInfo cornerstoneStatOffsetsField;
        private static FieldInfo cornerstoneStatFactorsField;
        private static MethodInfo floorPaintingBeautyMultMethod;
        private static FieldInfo questPartWildmenMapParentField;

        private static PropertyInfo mpWorldCompProp;
        private static FieldInfo mpFactionDataField;
        private static FieldInfo mpFwdResearchManagerField;

        private static void InstallVfetMultifactionFixes()
        {
            var h = MpCompat.harmony;

            // MP WorldComp / FactionWorldData reflection for thread-safe per-faction ResearchManager lookup.
            var mpType = AccessTools.TypeByName("Multiplayer.Client.Multiplayer");
            mpWorldCompProp = mpType == null ? null : AccessTools.Property(mpType, "WorldComp");
            mpFactionDataField = AccessTools.Field("Multiplayer.Client.MultiplayerWorldComp:factionData");
            mpFwdResearchManagerField = AccessTools.Field("Multiplayer.Client.FactionWorldData:researchManager");

            var defOf = AccessTools.TypeByName("VFETribals.VFET_DefOf");
            vfetWildMenSiteField = defOf == null ? null : AccessTools.Field(defOf, "VFET_WildMenSite");
            vfetWildMenFactionDefField = defOf == null ? null : AccessTools.Field(defOf, "VFET_WildMen");
            vfetCultureField = defOf == null ? null : AccessTools.Field(defOf, "VFET_Culture");
            vfetFloorPaintingField = defOf == null ? null : AccessTools.Field(defOf, "VFET_FloorPainting");
            vfetStrangerInBlackField = defOf == null ? null : AccessTools.Field(defOf, "StrangerInBlackJoin");
            vfetLordJobFleeType = AccessTools.TypeByName("VFETribals.LordJob_Flee");

            var gcType = AccessTools.TypeByName("VFETribals.GameComponent_Tribals");
            tryRegisterAdvancementMethod = gcType == null ? null : AccessTools.Method(gcType, "TryRegisterAdvancementObligation");

            // VFET-1: MapGenerator_GenerateMap_Patch:Postfix deferred ExecuteWhenFinished faction capture.
            var mapGenPost = AccessTools.Method("VFETribals.MapGenerator_GenerateMap_Patch:Postfix");
            if (mapGenPost != null)
                h.Patch(mapGenPost, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreMapGeneratorGenerateMapPostfix)));

            // VFET-2: VFET_Culture Ideo transition + Classic Mode per-faction immunity + disable RecalculateIdeos window gate.
            choiceLetterConfigIdeoType = AccessTools.TypeByName("VFETribals.ChoiceLetter_ConfigureIdeo");
            pageConfigIdeoColonistsType = AccessTools.TypeByName("VFETribals.Page_ConfigureIdeo_Colonists");
            pageConfigFluidIdeoColonistsType = AccessTools.TypeByName("VFETribals.Page_ConfigureFluidIdeo_Colonists");
            pageConfigLetterField = pageConfigIdeoColonistsType == null ? null : AccessTools.Field(pageConfigIdeoColonistsType, "letter");
            pageConfigFluidLetterField = pageConfigFluidIdeoColonistsType == null ? null : AccessTools.Field(pageConfigFluidIdeoColonistsType, "letter");

            MP.RegisterSyncMethod(typeof(VanillaFactionsTribal), nameof(SyncChooseClassicIdeo));
            MP.RegisterSyncMethod(typeof(VanillaFactionsTribal), nameof(SyncConfigurePlayerIdeo));

            if (choiceLetterConfigIdeoType != null)
            {
                var choicesGetter = AccessTools.PropertyGetter(choiceLetterConfigIdeoType, "Choices");
                if (choicesGetter != null)
                    h.Patch(choicesGetter, postfix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PostConfigureIdeoChoices)));

                var doCustomize = AccessTools.DeclaredMethod(choiceLetterConfigIdeoType, "DoCustomize");
                if (doCustomize != null)
                    h.Patch(doCustomize, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreDoCustomize)));
            }

            if (pageConfigIdeoColonistsType != null)
            {
                var canDoNext = AccessTools.DeclaredMethod(pageConfigIdeoColonistsType, "CanDoNext");
                if (canDoNext != null)
                    h.Patch(canDoNext, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreColonistsIdeoCanDoNext)));
            }
            if (pageConfigFluidIdeoColonistsType != null)
            {
                var canDoNextFluid = AccessTools.DeclaredMethod(pageConfigFluidIdeoColonistsType, "CanDoNext");
                if (canDoNextFluid != null)
                    h.Patch(canDoNextFluid, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreColonistsIdeoCanDoNext)));
            }

            var pageConfigDoWin = AccessTools.DeclaredMethod(typeof(Page_ConfigureIdeo), nameof(Page_ConfigureIdeo.DoWindowContents));
            if (pageConfigDoWin != null)
                h.Patch(pageConfigDoWin,
                    prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PrePageConfigureIdeoWindow)),
                    finalizer: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(FinalizerPageConfigureIdeoWindow)));

            // MPC-4: Sandbox child Ideo dialogs & precept/randomization callbacks during VFE Tribals Ideo customization in MP UI.
            var childIdeoPre = new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreChildIdeoUiSandbox));
            var childIdeoFin = new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(FinalizerChildIdeoUiSandbox));
            foreach (var m in new MethodBase[]
            {
                AccessTools.DeclaredMethod(typeof(Dialog_ChooseMemes), nameof(Dialog_ChooseMemes.DoWindowContents)),
                AccessTools.DeclaredMethod(typeof(Dialog_IdeoList_Load), "DoFileInteraction"),
                AccessTools.DeclaredMethod(typeof(IdeoUIUtility), "AddPrecept"),
                AccessTools.DeclaredMethod(typeof(Ideo), nameof(Ideo.AddPrecept)),
                AccessTools.DeclaredMethod(typeof(IdeoFoundation), nameof(IdeoFoundation.RandomizePrecepts)),
                AccessTools.DeclaredMethod(typeof(IdeoGenerator), nameof(IdeoGenerator.InitLoadedIdeo)),
            })
            {
                if (m != null) h.Patch(m, prefix: childIdeoPre, finalizer: childIdeoFin);
            }

            var recalcPatchPre = AccessTools.Method("VFETribals.FactionIdeosTracker_RecalculateIdeosBasedOnPlayerPawns_Patch:Prefix");
            if (recalcPatchPre != null)
                h.Patch(recalcPatchPre, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreDisableRecalculateIdeosPatch)));

            // Per-faction classicMode immunity when one faction finished VFET_Culture and flipped Find.IdeoManager.classicMode = false.
            var ideoTickInterval = AccessTools.DeclaredMethod(typeof(Pawn_IdeoTracker), nameof(Pawn_IdeoTracker.IdeoTrackerTickInterval));
            if (ideoTickInterval != null)
                h.Patch(ideoTickInterval,
                    prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreIdeoTrackerClassicImmunity)),
                    finalizer: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(FinalizerIdeoTrackerClassicImmunity)));

            var ideoConvertAttempt = AccessTools.DeclaredMethod(typeof(Pawn_IdeoTracker), nameof(Pawn_IdeoTracker.IdeoConversionAttempt));
            if (ideoConvertAttempt != null)
                h.Patch(ideoConvertAttempt, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreIdeoConversionAttemptClassic)));

            var ideoOffsetCert = AccessTools.DeclaredMethod(typeof(Pawn_IdeoTracker), nameof(Pawn_IdeoTracker.OffsetCertainty));
            if (ideoOffsetCert != null)
                h.Patch(ideoOffsetCert, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreIdeoOffsetCertaintyClassic)));

            var convertWeight = AccessTools.DeclaredMethod(typeof(InteractionWorker_ConvertIdeoAttempt), nameof(InteractionWorker_ConvertIdeoAttempt.RandomSelectionWeight));
            if (convertWeight != null)
                h.Patch(convertWeight, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreConvertInteractionWeightClassic)));

            // VFET-3: ChoiceLetter_WildMenJoin:get_Choices UI Rand isolation.
            var wildMenChoices = AccessTools.PropertyGetter(AccessTools.TypeByName("VFETribals.ChoiceLetter_WildMenJoin"), "Choices");
            if (wildMenChoices != null)
                h.Patch(wildMenChoices, postfix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PostWildMenChoices)));

            // VFET-4: LargeFire.largeFires cleanup + deterministic map ordering in IncrementLargeFireCounter.
            var largeFireType = AccessTools.TypeByName("VFETribals.LargeFire");
            largeFiresHashSetField = largeFireType == null ? null : AccessTools.Field(largeFireType, "largeFires");
            largeFiresClearMethod = largeFiresHashSetField?.FieldType.GetMethod("Clear");
            var clearAll = AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
            if (clearAll != null)
                h.Patch(clearAll, postfix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PostClearAllMapsAndWorldVfet)));

            var incrFire = gcType == null ? null : AccessTools.DeclaredMethod(gcType, "IncrementLargeFireCounter");
            if (incrFire != null)
                h.Patch(incrFire, transpiler: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(TranspileIncrementLargeFireCounter)));

            // MPC-4: Sort WorkGiver_ManageLargeFire.PotentialWorkThingsGlobal by thingIDNumber in MP (LargeFire.largeFires is a HashSet).
            var manageFirePotential = AccessTools.DeclaredMethod("VFETribals.WorkGiver_ManageLargeFire:PotentialWorkThingsGlobal");
            if (manageFirePotential != null)
                h.Patch(manageFirePotential, postfix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PostManageLargeFirePotentialWorkThings)));
            else
                Log.Warning(VfetLogPrefix + "WorkGiver_ManageLargeFire.PotentialWorkThingsGlobal not found");

            // VFET-6: Per-faction ResearchManager lookup for disabled work types/tags/reasons (no off-thread ExecuteWhenFinished!).
            var utilsType = AccessTools.TypeByName("VFETribals.Utils");
            if (utilsType != null)
            {
                getCachedWorkTypesMethod = AccessTools.DeclaredMethod(utilsType, "GetCachedResearchProjectsFor", new[] { typeof(WorkTypeDef) });
                getCachedWorkTagsMethod = AccessTools.DeclaredMethod(utilsType, "GetCachedResearchProjectsFor", new[] { typeof(WorkTags) });
                vfetUtilsWorkTagsField = AccessTools.Field(utilsType, "workTags");
            }
            var disabledFill = AccessTools.Method("VFETribals.Pawn_GetDisabledWorkTypes_FillList_Patch:Postfix");
            if (disabledFill != null)
                h.Patch(disabledFill, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreDisabledWorkTypesFillList)));
            var combinedTags = AccessTools.Method("VFETribals.Pawn_CombinedDisabledWorkTags_Patch:Postfix");
            if (combinedTags != null)
                h.Patch(combinedTags, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreCombinedDisabledWorkTags)));
            var reasonsDisabled = AccessTools.Method("VFETribals.Pawn_GetReasonsForDisabledWorkType_Patch:Postfix");
            if (reasonsDisabled != null)
                h.Patch(reasonsDisabled, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreReasonsForDisabledWorkType)));

            // VFET-7: Per-faction Cornerstones (StatWorker) & FloorPainting TechLevel.
            var cornerstoneType = AccessTools.TypeByName("VFETribals.CornerstoneDef");
            cornerstoneStatOffsetsField = cornerstoneType == null ? null : AccessTools.Field(cornerstoneType, "statOffsets");
            cornerstoneStatFactorsField = cornerstoneType == null ? null : AccessTools.Field(cornerstoneType, "statFactors");

            var setOffsets = AccessTools.Method("VFETribals.StatWorker_GetValueUnfinalized_Patch:SetOffsets");
            if (setOffsets != null)
                h.Patch(setOffsets, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreStatSetOffsets)));
            var setFactors = AccessTools.Method("VFETribals.StatWorker_GetValueUnfinalized_Patch:SetFactors");
            if (setFactors != null)
                h.Patch(setFactors, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreStatSetFactors)));
            var statExpl = AccessTools.Method("VFETribals.StatWorker_GetExplanationUnfinalized_Patch:Postfix");
            if (statExpl != null)
                h.Patch(statExpl, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreStatExplanation)));

            var floorPartType = AccessTools.TypeByName("VFETribals.StatPart_FloorPainting_TechLevel");
            if (floorPartType != null)
            {
                floorPaintingBeautyMultMethod = AccessTools.DeclaredMethod(floorPartType, "BeautyMultiplier", new[] { typeof(TechLevel) });
                var tv = AccessTools.DeclaredMethod(floorPartType, "TransformValue");
                var ep = AccessTools.DeclaredMethod(floorPartType, "ExplanationPart");
                if (tv != null) h.Patch(tv, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreFloorPaintingTransformValue)));
                if (ep != null) h.Patch(ep, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreFloorPaintingExplanationPart)));
            }

            // VFET-8: Per-faction VFET_Culture lookup for NoExpectations & Expectations.
            var noExp = AccessTools.Method("VFETribals.ThoughtWorker_NoExpectations:CurrentStateInternal");
            if (noExp != null)
                h.Patch(noExp, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreNoExpectations)));
            var vfetExpPatch = AccessTools.Method("VFETribals.VFETribals_ThoughtWorker_Expectations_CurrentStateInternal_Patch:Postfix");
            if (vfetExpPatch != null)
                h.Patch(vfetExpPatch, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(SkipInMp)));
            var vanillaExp = AccessTools.DeclaredMethod(typeof(ThoughtWorker_Expectations), "CurrentStateInternal");
            if (vanillaExp != null)
                h.Patch(vanillaExp, postfix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PostVanillaExpectations)));

            // VFET-9: QuestPart_WildmenPostExpire, Building_AnimalTrap, WandererJoin_TryExecuteWorker Finalizer.
            var wildmenPostExpType = AccessTools.TypeByName("VFETribals.QuestPart_WildmenPostExpire");
            if (wildmenPostExpType != null)
            {
                questPartWildmenMapParentField = AccessTools.Field(wildmenPostExpType, "mapParent");
                var notifySig = AccessTools.DeclaredMethod(wildmenPostExpType, "Notify_QuestSignalReceived");
                if (notifySig != null)
                    h.Patch(notifySig,
                        prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreWildmenPostExpire)),
                        finalizer: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(FinalizerWildmenPostExpire)));
            }

            var knowsTrap = AccessTools.Method("VFETribals.Building_AnimalTrap+Building_Trap_KnowsOfTrap_Patch:Postfix");
            if (knowsTrap != null)
                h.Patch(knowsTrap, transpiler: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(TranspileAnimalTrapKnows)));
            var springChance = AccessTools.Method("VFETribals.Building_AnimalTrap:SpringChance");
            if (springChance != null)
                h.Patch(springChance, transpiler: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(TranspileAnimalTrapSpringChance)));

            var wandererPre = AccessTools.Method("VFETribals.IncidentWorker_WandererJoin_TryExecuteWorker_Patch:Prefix");
            if (wandererPre != null)
                h.Patch(wandererPre, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreSkipWandererJoinModPrefix)));
            var wandererPost = AccessTools.Method("VFETribals.IncidentWorker_WandererJoin_TryExecuteWorker_Patch:Postfix");
            if (wandererPost != null)
                h.Patch(wandererPost, prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(SkipInMp)));
            var wandererExec = AccessTools.DeclaredMethod(typeof(IncidentWorker_WandererJoin), "TryExecuteWorker");
            if (wandererExec != null)
                h.Patch(wandererExec,
                    prefix: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(PreWandererJoinLabel)),
                    finalizer: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(FinalizerWandererJoinLabel)));

            // VFET-10: StorytellerComp_IncidentChanceFinal_Patch & ResearchManager_FinishProject_Patch worldTicks + faction map.
            var incChance = AccessTools.Method("VFETribals.StorytellerComp_IncidentChanceFinal_Patch:Postfix");
            if (incChance != null)
                h.Patch(incChance, transpiler: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(TranspileIncidentChanceFinal)));
            var finProj = AccessTools.Method("VFETribals.ResearchManager_FinishProject_Patch:Postfix");
            if (finProj != null)
                h.Patch(finProj, transpiler: new HarmonyMethod(typeof(VanillaFactionsTribal), nameof(TranspileFinishProject)));

            Log.Message(VfetLogPrefix + "VFET-1..10 multifaction & determinism fixes installed.");
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;

        private static bool IsRealPlayerFaction(Faction f)
            => f != null && f.IsPlayer && !TribalsEraStore.IsSpectator(f, TribalsEraStore.Spectator());

        internal static ResearchManager GetResearchManagerForFaction(Faction faction)
        {
            if (!MP.IsInMultiplayer || faction == null || !faction.IsPlayer)
                return Find.ResearchManager;
            if (faction == Faction.OfPlayerSilentFail)
                return Find.ResearchManager;
            if (TribalsEraStore.IsSpectator(faction, TribalsEraStore.Spectator()))
                return Find.ResearchManager;
            try
            {
                var wc = mpWorldCompProp?.GetValue(null);
                var dict = wc != null ? mpFactionDataField?.GetValue(wc) as IDictionary : null;
                if (dict != null && dict.Contains(faction.loadID))
                {
                    var fwd = dict[faction.loadID];
                    var rm = fwd != null ? mpFwdResearchManagerField?.GetValue(fwd) as ResearchManager : null;
                    if (rm != null) return rm;
                }
            }
            catch { }
            return Find.ResearchManager;
        }

        // ---- VFET-1: MapGenerator_GenerateMap_Patch ----

        private static bool PreMapGeneratorGenerateMapPostfix(Map __0)
        {
            if (!MP.IsInMultiplayer) return true;
            var map = __0;
            if (map == null) return false;

            Faction captured = Faction.OfPlayerSilentFail;
            if (!IsRealPlayerFaction(captured))
            {
                captured = IsRealPlayerFaction(map.ParentFaction)
                    ? map.ParentFaction
                    : (FullCust10.TileOwner(map) ?? FullCust3.LowestRealPlayer());
            }

            LongEventHandler.ExecuteWhenFinished(() =>
            {
                if (map == null || Find.Maps == null || !Find.Maps.Contains(map)) return;
                bool pushed = captured != null && IsRealPlayerFaction(captured) && Faction.OfPlayerSilentFail != captured;
                if (pushed) FullCust3.Push(map, captured);
                try
                {
                    var site = map.Parent as Site;
                    var wildMenSiteDef = vfetWildMenSiteField?.GetValue(null) as SitePartDef;
                    if (site == null || wildMenSiteDef == null || site.MainSitePart?.def != wildMenSiteDef)
                        return;

                    var playerFaction = Faction.OfPlayer;
                    var freeColonistsSpawned = map.mapPawns.FreeColonistsSpawned;
                    var wildmen = map.mapPawns.FreeHumanlikesSpawnedOfFaction(site.Faction);
                    if (freeColonistsSpawned.Count >= wildmen.Count + 5)
                    {
                        foreach (var item in wildmen)
                            item.SetFaction(playerFaction, null);
                        Messages.Message("VFET.WildMenJoin".Translate(), wildmen, MessageTypeDefOf.PositiveEvent, true);
                    }
                    else if (freeColonistsSpawned.Count > wildmen.Count)
                    {
                        var fleeJob = vfetLordJobFleeType != null ? (LordJob)Activator.CreateInstance(vfetLordJobFleeType) : null;
                        if (fleeJob != null)
                            LordMaker.MakeNewLord(site.Faction, fleeJob, map, wildmen);
                        site.Faction.SetRelation(new FactionRelation(playerFaction, FactionRelationKind.Hostile));
                        Messages.Message("VFET.WildMenRetreat".Translate(), wildmen, MessageTypeDefOf.PositiveEvent, true);
                    }
                    else
                    {
                        site.Faction.SetRelation(new FactionRelation(playerFaction, FactionRelationKind.Hostile));
                        LordMaker.MakeNewLord(site.Faction, new LordJob_AssaultThings(site.Faction, freeColonistsSpawned.Cast<Thing>().ToList(), 1f, false), map, wildmen);
                    }
                }
                finally
                {
                    if (pushed) FullCust3.Pop(map);
                }
            });
            return false;
        }

        // ---- VFET-2: VFET_Culture Ideo Transition & Per-Faction Classic Immunity ----

        [ThreadStatic] private static int ideoSandboxDepth;

        private struct IdeoUiSandboxState
        {
            public bool active;
            public bool nested;
            public int nextIdeoID, nextPreceptID, nextThingID, nextRitualObligationID, nextRitualRoleID, nextPresenceDemandID;
            public HashSet<Ideo> existingIdeos;
            public Ideo tempAddedDraft;
        }

        private static IdeoUiSandboxState EnterIdeoUiSandbox(Ideo draftToExpose)
        {
            ideoSandboxDepth++;
            if (ideoSandboxDepth > 1)
                return new IdeoUiSandboxState { active = false, nested = true };

            var st = new IdeoUiSandboxState { active = true };
            Rand.PushState(unchecked((int)0x56464554 ^ Time.frameCount));
            var uids = Find.UniqueIDsManager;
            if (uids != null)
            {
                st.nextIdeoID = uids.nextIdeoID;
                st.nextPreceptID = uids.nextPreceptID;
                st.nextThingID = uids.nextThingID;
                st.nextRitualObligationID = uids.nextRitualObligationID;
                st.nextRitualRoleID = uids.nextRitualRoleID;
                st.nextPresenceDemandID = uids.nextPresenceDemandID;
            }
            if (Find.IdeoManager != null)
            {
                st.existingIdeos = new HashSet<Ideo>(Find.IdeoManager.IdeosListForReading);
                if (draftToExpose != null && !st.existingIdeos.Contains(draftToExpose))
                {
                    Find.IdeoManager.ideos.Add(draftToExpose);
                    st.tempAddedDraft = draftToExpose;
                }
            }
            return st;
        }

        private static void ExitIdeoUiSandbox(IdeoUiSandboxState st)
        {
            if (st.nested)
            {
                if (ideoSandboxDepth > 0) ideoSandboxDepth--;
                return;
            }
            if (!st.active) return;
            try
            {
                if (Find.IdeoManager != null && st.existingIdeos != null)
                {
                    var list = Find.IdeoManager.ideos;
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        if (!st.existingIdeos.Contains(list[i]))
                            list.RemoveAt(i);
                    }
                }
                var uids = Find.UniqueIDsManager;
                if (uids != null)
                {
                    uids.nextIdeoID = st.nextIdeoID;
                    uids.nextPreceptID = st.nextPreceptID;
                    uids.nextThingID = st.nextThingID;
                    uids.nextRitualObligationID = st.nextRitualObligationID;
                    uids.nextRitualRoleID = st.nextRitualRoleID;
                    uids.nextPresenceDemandID = st.nextPresenceDemandID;
                }
            }
            finally
            {
                Rand.PopState();
                if (ideoSandboxDepth > 0) ideoSandboxDepth--;
            }
        }

        private static void PostConfigureIdeoChoices(ChoiceLetter __instance, ref IEnumerable<DiaOption> __result)
        {
            if (!MP.IsInMultiplayer || __result == null) return;
            __result = WrapConfigureIdeoChoices(__instance, __result);
        }

        private static IEnumerable<DiaOption> WrapConfigureIdeoChoices(ChoiceLetter letter, IEnumerable<DiaOption> orig)
        {
            int idx = 0;
            foreach (var opt in orig)
            {
                if (idx == 0 && opt != null)
                {
                    int letterId = letter?.ID ?? -1;
                    opt.action = () => SyncChooseClassicIdeo(letterId);
                }
                idx++;
                yield return opt;
            }
        }

        private static bool PreDoCustomize(ChoiceLetter __instance, bool fluid)
        {
            if (!MP.IsInMultiplayer) return true;

            var st = EnterIdeoUiSandbox(null);
            try
            {
                Page_ConfigureIdeo page;
                if (fluid && pageConfigFluidIdeoColonistsType != null)
                {
                    page = (Page_ConfigureIdeo)Activator.CreateInstance(pageConfigFluidIdeoColonistsType);
                    pageConfigFluidLetterField?.SetValue(page, __instance);
                    page.SelectOrMakeNewIdeo(null);
                    if (page.ideo != null) page.ideo.Fluid = true;
                }
                else if (pageConfigIdeoColonistsType != null)
                {
                    page = (Page_ConfigureIdeo)Activator.CreateInstance(pageConfigIdeoColonistsType);
                    pageConfigLetterField?.SetValue(page, __instance);
                    if (page.ideo == null) page.SelectOrMakeNewIdeo(null);
                }
                else
                {
                    return true;
                }
                Find.WindowStack.Add(page);
            }
            finally
            {
                ExitIdeoUiSandbox(st);
            }
            return false;
        }

        private static bool IsVfetColonistsIdeoPage(Page_ConfigureIdeo page)
        {
            if (page == null) return false;
            return (pageConfigIdeoColonistsType != null && pageConfigIdeoColonistsType.IsInstanceOfType(page))
                || (pageConfigFluidIdeoColonistsType != null && pageConfigFluidIdeoColonistsType.IsInstanceOfType(page));
        }

        private static Page_ConfigureIdeo FindOpenVfetColonistsIdeoPage()
        {
            var wins = Find.WindowStack?.Windows;
            if (wins == null) return null;
            for (int i = wins.Count - 1; i >= 0; i--)
            {
                if (wins[i] is Page_ConfigureIdeo p && IsVfetColonistsIdeoPage(p))
                    return p;
            }
            return null;
        }

        private static void PrePageConfigureIdeoWindow(Page_ConfigureIdeo __instance, ref IdeoUiSandboxState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface || !IsVfetColonistsIdeoPage(__instance)) return;
            __state = EnterIdeoUiSandbox(__instance.ideo);
        }

        private static Exception FinalizerPageConfigureIdeoWindow(IdeoUiSandboxState __state, Exception __exception)
        {
            ExitIdeoUiSandbox(__state);
            return __exception;
        }

        private static void PreChildIdeoUiSandbox(ref IdeoUiSandboxState __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !MP.InInterface) return;
            var page = FindOpenVfetColonistsIdeoPage();
            if (page == null) return;
            __state = EnterIdeoUiSandbox(page.ideo);
        }

        private static Exception FinalizerChildIdeoUiSandbox(IdeoUiSandboxState __state, Exception __exception)
        {
            ExitIdeoUiSandbox(__state);
            return __exception;
        }

        private static bool PreColonistsIdeoCanDoNext(Page_ConfigureIdeo __instance, ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;

            var draftIdeo = __instance?.ideo;
            if (draftIdeo == null)
            {
                __result = false;
                return false;
            }

            byte[] bytes = SerializeExternalIdeo(draftIdeo);
            if (bytes == null || bytes.Length == 0)
            {
                Messages.Message("Failed to serialize ideoligion for multiplayer sync.", MessageTypeDefOf.RejectInput, false);
                __result = false;
                return false;
            }

            ChoiceLetter letter = null;
            if (pageConfigFluidIdeoColonistsType != null && pageConfigFluidIdeoColonistsType.IsInstanceOfType(__instance))
                letter = pageConfigFluidLetterField?.GetValue(__instance) as ChoiceLetter;
            else
                letter = pageConfigLetterField?.GetValue(__instance) as ChoiceLetter;

            try
            {
                SyncConfigurePlayerIdeo(bytes, letter?.ID ?? -1);
                __instance.Close(true);
            }
            catch (Exception e)
            {
                Log.Error(VfetLogPrefix + "SyncConfigurePlayerIdeo dispatch failed: " + e);
                Messages.Message("Failed to sync ideoligion in multiplayer.", MessageTypeDefOf.RejectInput, false);
            }
            __result = false;
            return false;
        }

        private static byte[] SerializeExternalIdeo(Ideo ideo)
        {
            if (ideo == null || Scribe.mode != LoadSaveMode.Inactive) return null;
            bool prevExternalIdeo = GameDataSaveLoader.isSavingOrLoadingExternalIdeo;
            GameDataSaveLoader.isSavingOrLoadingExternalIdeo = true;
            try
            {
                using var sw = new StringWriter();
                var settings = new XmlWriterSettings { Indent = false, OmitXmlDeclaration = true };
                using (Scribe.saver.writer = XmlWriter.Create(sw, settings))
                {
                    Scribe.mode = LoadSaveMode.Saving;
                    Scribe.saver.savingForDebug = false;
                    Scribe.saver.EnterNode("savedideo");
                    Scribe_Deep.Look(ref ideo, "ideo");
                    Scribe.saver.ExitNode();
                }
                Scribe.saver.ForceStop();
                byte[] utf8 = Encoding.UTF8.GetBytes(sw.ToString());
                byte[] compressed;
                using (var ms = new MemoryStream())
                {
                    using (var gz = new GZipStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
                        gz.Write(utf8, 0, utf8.Length);
                    compressed = ms.ToArray();
                }
                if (compressed.Length > 60000)
                {
                    Log.Error(VfetLogPrefix + $"SerializeExternalIdeo compressed payload ({compressed.Length} bytes) exceeds 60000 byte limit.");
                    return null;
                }
                return compressed;
            }
            catch (Exception e)
            {
                Log.Error(VfetLogPrefix + "SerializeExternalIdeo failed: " + e);
                Scribe.ForceStop();
                return null;
            }
            finally
            {
                GameDataSaveLoader.isSavingOrLoadingExternalIdeo = prevExternalIdeo;
            }
        }

        private static Ideo DeserializeExternalIdeo(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return null;
            if (Scribe.mode != LoadSaveMode.Inactive) Scribe.ForceStop();

            bool prevExternalIdeo = GameDataSaveLoader.isSavingOrLoadingExternalIdeo;
            string prevLoadedGameVersion = ScribeMetaHeaderUtility.loadedGameVersion;
            LoadedObjectDirectory prevDir = Scribe.loader.crossRefs.loadedObjectDirectory;
            Ideo ideo = null;
            try
            {
                byte[] xmlBytes = bytes;
                if (bytes.Length >= 2 && bytes[0] == 0x1F && bytes[1] == 0x8B)
                {
                    using var input = new MemoryStream(bytes);
                    using var gz = new GZipStream(input, CompressionMode.Decompress);
                    using var output = new MemoryStream();
                    gz.CopyTo(output);
                    xmlBytes = output.ToArray();
                }

                GameDataSaveLoader.isSavingOrLoadingExternalIdeo = true;
                ScribeMetaHeaderUtility.loadedGameVersion = VersionControl.CurrentVersionStringWithRev;
                Scribe.loader.crossRefs.loadedObjectDirectory = new LoadedObjectDirectory();

                string xml = Encoding.UTF8.GetString(xmlBytes);
                var doc = new XmlDocument();
                doc.LoadXml(xml);
                Scribe.loader.curXmlParent = doc.DocumentElement;
                Scribe.loader.curParent = null;
                Scribe.loader.curPathRelToParent = null;
                Scribe.mode = LoadSaveMode.LoadingVars;
                Scribe_Deep.Look(ref ideo, "ideo");
                Scribe.loader.FinalizeLoading();
                if (ideo != null)
                {
                    ideo.id = Find.UniqueIDsManager.GetNextIdeoID();
                    if (ideo.Fluid && ideo.development == null)
                        ideo.development = new IdeoDevelopmentTracker(ideo);

                    var precepts = ideo.PreceptsListForReading;
                    if (precepts != null)
                    {
                        for (int i = 0; i < precepts.Count; i++)
                        {
                            var p = precepts[i];
                            if (p == null) continue;
                            if (p.Id < 0)
                                p.ID = Find.UniqueIDsManager.GetNextPreceptID();
                            if (p is Precept_Ritual ritual)
                            {
                                var roles = ritual.behavior?.def?.roles;
                                if (roles != null)
                                {
                                    for (int r = 0; r < roles.Count; r++)
                                    {
                                        if (roles[r] != null)
                                            roles[r].loadID = Find.UniqueIDsManager.GetNextRitualRoleID();
                                    }
                                }
                            }
                        }
                    }

                    ideo.RecachePrecepts();
                }
                return ideo;
            }
            catch (Exception e)
            {
                Log.Error(VfetLogPrefix + "DeserializeExternalIdeo failed: " + e);
                Scribe.ForceStop();
                return null;
            }
            finally
            {
                Scribe.loader.crossRefs.loadedObjectDirectory = prevDir;
                ScribeMetaHeaderUtility.loadedGameVersion = prevLoadedGameVersion;
                GameDataSaveLoader.isSavingOrLoadingExternalIdeo = prevExternalIdeo;
            }
        }

        private static void CloseConfigureIdeoLetterById(int letterId)
        {
            if (letterId < 0) return;
            var letters = Find.LetterStack?.LettersListForReading;
            if (letters != null)
            {
                for (int i = letters.Count - 1; i >= 0; i--)
                {
                    var l = letters[i];
                    if (l != null && l.ID == letterId && (choiceLetterConfigIdeoType == null || choiceLetterConfigIdeoType.IsInstanceOfType(l)))
                    {
                        Find.Archive?.Remove(l);
                        Find.LetterStack.RemoveLetter(l);
                        break;
                    }
                }
            }
            var archivables = Find.Archive?.ArchivablesListForReading;
            if (archivables != null)
            {
                for (int i = archivables.Count - 1; i >= 0; i--)
                {
                    if (archivables[i] is ChoiceLetter cl
                        && cl.ID == letterId
                        && (choiceLetterConfigIdeoType == null || choiceLetterConfigIdeoType.IsInstanceOfType(cl)))
                    {
                        Find.Archive.Remove(cl);
                    }
                }
            }
            var comp = tribalsGameCompInstance?.Invoke();
            if (comp != null) tryRegisterAdvancementMethod?.Invoke(comp, null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncChooseClassicIdeo(int letterId)
        {
            TribalsEraStore.Ensure();
            var faction = Faction.OfPlayerSilentFail;
            if (!IsRealPlayerFaction(faction)) return;

            if (faction.ideos?.PrimaryIdeo != null)
                faction.ideos.PrimaryIdeo.classicMode = true;

            // Only flip global IdeoManager.classicMode = true if no other real player faction has a non-classic ideology.
            bool anyOtherNonClassic = false;
            var allFactions = Find.FactionManager?.AllFactionsListForReading;
            if (allFactions != null)
            {
                for (int i = 0; i < allFactions.Count; i++)
                {
                    var f = allFactions[i];
                    if (f == null || f == faction || !IsRealPlayerFaction(f)) continue;
                    var prim = f.ideos?.PrimaryIdeo;
                    if (prim != null && !prim.classicMode) { anyOtherNonClassic = true; break; }
                }
            }
            if (!anyOtherNonClassic && Find.IdeoManager != null)
                Find.IdeoManager.classicMode = true;

            CloseConfigureIdeoLetterById(letterId);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncConfigurePlayerIdeo(byte[] ideoXmlBytes, int letterId)
        {
            TribalsEraStore.Ensure();
            var faction = Faction.OfPlayerSilentFail;
            if (!IsRealPlayerFaction(faction) || Find.IdeoManager == null) return;

            Ideo newIdeo = DeserializeExternalIdeo(ideoXmlBytes);
            if (newIdeo == null) return;

            Ideo oldPrimary = faction.ideos?.PrimaryIdeo;

            Find.IdeoManager.classicMode = false;
            newIdeo.classicMode = false;
            newIdeo.initialPlayerIdeo = true;
            Find.IdeoManager.Add(newIdeo);

            faction.ideos.RemoveAll();
            faction.ideos.SetPrimary(newIdeo);

            var pawns = PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive_Colonists.ToList();
            for (int i = 0; i < pawns.Count; i++)
            {
                var p = pawns[i];
                if (p != null && p.Faction == faction && p.ideo != null && p.Ideo != newIdeo)
                    p.ideo.SetIdeo(newIdeo);
            }

            // NEVER delete other factions' initialPlayerIdeos! Only remove oldPrimary if unused across all factions/pawns.
            if (oldPrimary != null && oldPrimary != newIdeo && Find.IdeoManager.CanRemoveIdeo(oldPrimary))
                Find.IdeoManager.Remove(oldPrimary);

            Find.IdeoManager.RemoveUnusedStartingIdeos();
            faction.ideos.RecalculateIdeosBasedOnPlayerPawns();
            CloseConfigureIdeoLetterById(letterId);
        }

        private static bool PreDisableRecalculateIdeosPatch(ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = true;
            return false;
        }

        private static void PreIdeoTrackerClassicImmunity(Pawn_IdeoTracker __instance, ref bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || Find.IdeoManager == null || Find.IdeoManager.classicMode) return;
            if (__instance?.Ideo != null && __instance.Ideo.classicMode)
            {
                Find.IdeoManager.classicMode = true;
                __state = true;
            }
        }

        private static Exception FinalizerIdeoTrackerClassicImmunity(bool __state, Exception __exception)
        {
            if (__state && Find.IdeoManager != null)
                Find.IdeoManager.classicMode = false;
            return __exception;
        }

        private static bool PreIdeoConversionAttemptClassic(Pawn_IdeoTracker __instance, ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__instance?.Ideo != null && __instance.Ideo.classicMode)
            {
                __result = false;
                return false;
            }
            return true;
        }

        private static bool PreIdeoOffsetCertaintyClassic(Pawn_IdeoTracker __instance)
        {
            if (!MP.IsInMultiplayer) return true;
            return __instance?.Ideo == null || !__instance.Ideo.classicMode;
        }

        private static bool PreConvertInteractionWeightClassic(Pawn initiator, Pawn recipient, ref float __result)
        {
            if (!MP.IsInMultiplayer) return true;
            if ((initiator?.Ideo != null && initiator.Ideo.classicMode) || (recipient?.Ideo != null && recipient.Ideo.classicMode))
            {
                __result = 0f;
                return false;
            }
            return true;
        }

        // ---- VFET-3: ChoiceLetter_WildMenJoin UI Rand isolation ----

        private static void PostWildMenChoices(ChoiceLetter __instance, ref IEnumerable<DiaOption> __result)
        {
            if (!MP.IsInMultiplayer || __result == null) return;
            __result = WrapWildMenChoicesRand(__instance, __result);
        }

        private static IEnumerable<DiaOption> WrapWildMenChoicesRand(ChoiceLetter letter, IEnumerable<DiaOption> orig)
        {
            int seed = Gen.HashCombineInt(letter?.ID ?? 0, 0x574D4A);
            using var e = orig.GetEnumerator();
            while (true)
            {
                bool moved;
                Rand.PushState(seed);
                try { moved = e.MoveNext(); }
                finally { Rand.PopState(); }
                if (!moved) yield break;
                yield return e.Current;
            }
        }

        // ---- VFET-4: LargeFire.largeFires cleanup & deterministic map order ----

        private static void PostClearAllMapsAndWorldVfet()
        {
            ideoSandboxDepth = 0;
            try
            {
                var set = largeFiresHashSetField?.GetValue(null);
                if (set != null) largeFiresClearMethod?.Invoke(set, null);
            }
            catch { }
        }

        private static void PostManageLargeFirePotentialWorkThings(ref IEnumerable<Thing> __result)
        {
            if (!MP.IsInMultiplayer || __result == null) return;
            var list = __result.ToList();
            list.Sort((a, b) => (a?.thingIDNumber ?? 0).CompareTo(b?.thingIDNumber ?? 0));
            __result = list;
        }

        public static IEnumerable<Map> SortMapsDeterministically(IEnumerable<Map> maps)
        {
            if (!MP.IsInMultiplayer || maps == null) return maps;
            return maps.OrderBy(m => m.uniqueID);
        }

        private static IEnumerable<CodeInstruction> TranspileIncrementLargeFireCounter(IEnumerable<CodeInstruction> instr)
        {
            var sortM = AccessTools.Method(typeof(VanillaFactionsTribal), nameof(SortMapsDeterministically));
            foreach (var ci in instr)
            {
                if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt)
                    && ci.operand is MethodInfo mi
                    && mi.DeclaringType == typeof(GenCollection)
                    && mi.Name == nameof(GenCollection.RandomElement)
                    && mi.IsGenericMethod
                    && mi.GetGenericArguments().Length == 1
                    && mi.GetGenericArguments()[0] == typeof(Map))
                {
                    var callSort = new CodeInstruction(OpCodes.Call, sortM);
                    callSort.labels.AddRange(ci.labels);
                    callSort.blocks.AddRange(ci.blocks);
                    ci.labels.Clear();
                    ci.blocks.Clear();
                    yield return callSort;
                }
                yield return ci;
            }
        }

        // ---- VFET-6: Per-Faction Disabled Work Types/Tags/Reasons ----

        private static bool IsWorkTypeUnlockedForRm(WorkTypeDef workType, ResearchManager rm, out ResearchProjectDef missing)
        {
            missing = null;
            if (getCachedWorkTypesMethod == null || rm == null) return true;
            if (getCachedWorkTypesMethod.Invoke(null, new object[] { workType }) is IEnumerable list)
            {
                foreach (var obj in list)
                {
                    if (obj is ResearchProjectDef proj && rm.GetProgress(proj) < proj.Cost)
                    {
                        missing = proj;
                        return false;
                    }
                }
            }
            return true;
        }

        private static bool IsWorkTagUnlockedForRm(WorkTags workTag, ResearchManager rm)
        {
            if (getCachedWorkTagsMethod == null || rm == null) return true;
            if (getCachedWorkTagsMethod.Invoke(null, new object[] { workTag }) is IEnumerable list)
            {
                foreach (var obj in list)
                {
                    if (obj is ResearchProjectDef proj && rm.GetProgress(proj) < proj.Cost)
                        return false;
                }
            }
            return true;
        }

        private static bool PreDisabledWorkTypesFillList(Pawn __0, List<WorkTypeDef> __1)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__0 == null || __1 == null || !IsRealPlayerFaction(__0.Faction)) return false;
            var rm = GetResearchManagerForFaction(__0.Faction);
            if (rm == null) return false;
            var all = DefDatabase<WorkTypeDef>.AllDefsListForReading;
            for (int i = 0; i < all.Count; i++)
            {
                var wt = all[i];
                if (!__1.Contains(wt) && !IsWorkTypeUnlockedForRm(wt, rm, out _))
                    __1.Add(wt);
            }
            return false;
        }

        private static bool PreCombinedDisabledWorkTags(Pawn __0, ref WorkTags __1)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__0 == null || !IsRealPlayerFaction(__0.Faction)) return false;
            var rm = GetResearchManagerForFaction(__0.Faction);
            if (rm == null) return false;
            if (vfetUtilsWorkTagsField?.GetValue(null) is List<WorkTags> tags)
            {
                for (int i = 0; i < tags.Count; i++)
                {
                    var wt = tags[i];
                    if (wt != WorkTags.None && !IsWorkTagUnlockedForRm(wt, rm))
                        __1 |= wt;
                }
            }
            return false;
        }

        private static bool PreReasonsForDisabledWorkType(Pawn __0, WorkTypeDef __1, List<string> __2)
        {
            if (!MP.IsInMultiplayer) return true;
            if (__0 == null || __1 == null || __2 == null || !IsRealPlayerFaction(__0.Faction)) return false;
            var rm = GetResearchManagerForFaction(__0.Faction);
            if (rm != null && !IsWorkTypeUnlockedForRm(__1, rm, out var research) && research != null)
            {
                string msg = "VFET.WorkDisabledByMissingResearch".Translate(research.label);
                if (!__2.Contains(msg))
                    __2.Add(msg);
            }
            return false;
        }

        // ---- VFET-7: Per-Faction Cornerstones & FloorPainting TechLevel ----

        private static List<Def> GetCornerstonesForStatReq(StatRequest req)
        {
            if (Find.World == null || Find.FactionManager == null) return null;
            var f = req.Thing?.Faction;
            if (!IsRealPlayerFaction(f)) return null;
            return TribalsEraStore.GetFactionCornerstones(f);
        }

        private static bool PreStatSetOffsets(ref float __0, StatWorker __1, StatRequest __2)
        {
            if (!MP.IsInMultiplayer) return true;
            var cornerstones = GetCornerstonesForStatReq(__2);
            if (cornerstones == null || __1 == null || cornerstoneStatOffsetsField == null) return false;
            for (int i = 0; i < cornerstones.Count; i++)
            {
                if (cornerstoneStatOffsetsField.GetValue(cornerstones[i]) is List<StatModifier> offsets)
                    __0 += StatUtility.GetStatOffsetFromList(offsets, __1.stat);
            }
            return false;
        }

        private static bool PreStatSetFactors(ref float __0, StatWorker __1, StatRequest __2)
        {
            if (!MP.IsInMultiplayer) return true;
            var cornerstones = GetCornerstonesForStatReq(__2);
            if (cornerstones == null || __1 == null || cornerstoneStatFactorsField == null) return false;
            for (int i = 0; i < cornerstones.Count; i++)
            {
                if (cornerstoneStatFactorsField.GetValue(cornerstones[i]) is List<StatModifier> factors)
                    __0 *= StatUtility.GetStatFactorFromList(factors, __1.stat);
            }
            return false;
        }

        private static bool PreStatExplanation(ref string __0, StatWorker __1, StatRequest __2)
        {
            if (!MP.IsInMultiplayer) return true;
            var cornerstones = GetCornerstonesForStatReq(__2);
            if (cornerstones == null || __1 == null || cornerstoneStatOffsetsField == null || cornerstoneStatFactorsField == null) return false;
            bool any = false;
            var sbBody = new StringBuilder();
            for (int i = 0; i < cornerstones.Count; i++)
            {
                var c = cornerstones[i];
                if (cornerstoneStatOffsetsField.GetValue(c) is List<StatModifier> offsets)
                {
                    var match = offsets.FirstOrDefault(x => x.stat == __1.stat);
                    if (match != null)
                    {
                        any = true;
                        sbBody.AppendLine("    " + c.LabelCap + ": " + match.ValueToStringAsOffset);
                    }
                }
                if (cornerstoneStatFactorsField.GetValue(c) is List<StatModifier> factors)
                {
                    var match = factors.FirstOrDefault(x => x.stat == __1.stat);
                    if (match != null)
                    {
                        any = true;
                        sbBody.AppendLine("    " + c.LabelCap + ": " + match.ToStringAsFactor);
                    }
                }
            }
            if (any)
            {
                var sb = new StringBuilder();
                sb.AppendLine("VFET.StatsReport_Cornerstones".Translate());
                sb.AppendLine(sbBody.ToString());
                __0 = __0 + "\n" + sb.ToString();
            }
            return false;
        }

        private static TechLevel ResolveFloorPaintingTechLevel(StatRequest req)
        {
            Faction owner = req.Thing?.Faction;
            if (!IsRealPlayerFaction(owner)) owner = req.Thing?.Map?.ParentFaction;
            if (!IsRealPlayerFaction(owner)) owner = Faction.OfPlayerSilentFail;
            if (!IsRealPlayerFaction(owner)) owner = FullCust3.LowestRealPlayer();
            TechLevel? era = TribalsEraStore.GetFactionEra(owner);
            TechLevel tl = era ?? owner?.def?.techLevel ?? TechLevel.Neolithic;
            return tl < TechLevel.Animal ? TechLevel.Animal : tl;
        }

        private static bool PreFloorPaintingTransformValue(object __instance, StatRequest req, ref float val)
        {
            if (!MP.IsInMultiplayer || floorPaintingBeautyMultMethod == null) return true;
            var floorDef = vfetFloorPaintingField?.GetValue(null) as BuildableDef;
            if (floorDef != null && req.BuildableDef == floorDef)
            {
                TechLevel tl = ResolveFloorPaintingTechLevel(req);
                float mult = (float)floorPaintingBeautyMultMethod.Invoke(__instance, new object[] { tl });
                val += val * mult - val;
            }
            return false;
        }

        private static bool PreFloorPaintingExplanationPart(object __instance, StatRequest req, ref string __result)
        {
            if (!MP.IsInMultiplayer || floorPaintingBeautyMultMethod == null) return true;
            var floorDef = vfetFloorPaintingField?.GetValue(null) as BuildableDef;
            if (floorDef != null && req.BuildableDef == floorDef)
            {
                TechLevel tl = ResolveFloorPaintingTechLevel(req);
                float mult = (float)floorPaintingBeautyMultMethod.Invoke(__instance, new object[] { tl });
                __result = "VFET.StatsReport_BeautyMultiplier".Translate(tl.ToStringHuman()) + ": x" + mult.ToStringPercent();
            }
            else
            {
                __result = null;
            }
            return false;
        }

        // ---- VFET-8: Per-Faction Expectations / VFET_Culture ----

        private static ResearchManager GetCultureRmForPawn(Pawn p)
        {
            if (p != null && IsRealPlayerFaction(p.Faction))
                return GetResearchManagerForFaction(p.Faction);
            if (p?.Map?.ParentFaction != null && IsRealPlayerFaction(p.Map.ParentFaction))
                return GetResearchManagerForFaction(p.Map.ParentFaction);
            return Find.ResearchManager;
        }

        private static bool PreNoExpectations(Pawn p, ref ThoughtState __result)
        {
            if (!MP.IsInMultiplayer) return true;
            if (p == null || p.IsSlave)
            {
                __result = ThoughtState.Inactive;
                return false;
            }
            var culture = vfetCultureField?.GetValue(null) as ResearchProjectDef;
            var rm = GetCultureRmForPawn(p);
            if (culture != null && rm != null && rm.GetProgress(culture) >= culture.Cost)
            {
                __result = ThoughtState.Inactive;
                return false;
            }
            __result = ThoughtState.ActiveAtStage(0);
            return false;
        }

        private static void PostVanillaExpectations(Pawn p, ref ThoughtState __result)
        {
            if (!MP.IsInMultiplayer || !__result.Active) return;
            var culture = vfetCultureField?.GetValue(null) as ResearchProjectDef;
            var rm = GetCultureRmForPawn(p);
            if (culture != null && rm != null && rm.GetProgress(culture) < culture.Cost)
                __result = ThoughtState.Inactive;
        }

        // ---- VFET-9: QuestPart_WildmenPostExpire, Building_AnimalTrap, WandererJoin Finalizer ----

        private static void PreWildmenPostExpire(object __instance, ref Map __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || __instance == null || questPartWildmenMapParentField == null) return;
            var mp = questPartWildmenMapParentField.GetValue(__instance) as MapParent;
            if (mp == null || !mp.HasMap) return;
            var map = mp.Map;
            var f = PlayerFactionForTick.ForMap(map);
            if (IsRealPlayerFaction(f) && f != Faction.OfPlayerSilentFail)
            {
                FullCust3.Push(map, f);
                __state = map;
            }
        }

        private static Exception FinalizerWildmenPostExpire(Map __state, Exception __exception)
        {
            if (__state != null)
                FullCust3.Pop(__state);
            return __exception;
        }

        public static Faction ResolveTrapFaction(Building_Trap trap)
        {
            if (!MP.IsInMultiplayer) return Faction.OfPlayer;
            return trap?.Faction ?? Faction.OfPlayer;
        }

        private static IEnumerable<CodeInstruction> TranspileAnimalTrapKnows(IEnumerable<CodeInstruction> instr)
        {
            var ofPlayer = AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
            var resolve = AccessTools.Method(typeof(VanillaFactionsTribal), nameof(ResolveTrapFaction));
            foreach (var ci in instr)
            {
                if (ci.Calls(ofPlayer))
                {
                    // Postfix(ref bool __result, Building_Trap __instance, Pawn p) -> arg 1 is Building_Trap
                    var load = new CodeInstruction(OpCodes.Ldarg_1);
                    load.labels.AddRange(ci.labels);
                    load.blocks.AddRange(ci.blocks);
                    yield return load;
                    yield return new CodeInstruction(OpCodes.Call, resolve);
                }
                else yield return ci;
            }
        }

        private static IEnumerable<CodeInstruction> TranspileAnimalTrapSpringChance(IEnumerable<CodeInstruction> instr)
        {
            var ofPlayer = AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
            var resolve = AccessTools.Method(typeof(VanillaFactionsTribal), nameof(ResolveTrapFaction));
            foreach (var ci in instr)
            {
                if (ci.Calls(ofPlayer))
                {
                    var load = new CodeInstruction(OpCodes.Ldarg_0);
                    load.labels.AddRange(ci.labels);
                    load.blocks.AddRange(ci.blocks);
                    yield return load;
                    yield return new CodeInstruction(OpCodes.Call, resolve);
                }
                else yield return ci;
            }
        }

        private static bool PreSkipWandererJoinModPrefix(IncidentWorker_WandererJoin __0, out string __1)
        {
            __1 = __0?.def?.letterLabel;
            return !MP.IsInMultiplayer;
        }

        private static void PreWandererJoinLabel(IncidentWorker_WandererJoin __instance, IncidentParms parms, ref string __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || __instance?.def == null) return;
            var sibDef = vfetStrangerInBlackField?.GetValue(null) as IncidentDef;
            var wildMenDef = vfetWildMenFactionDefField?.GetValue(null) as FactionDef;
            if (sibDef == null || wildMenDef == null || __instance.def != sibDef) return;
            Faction f = (parms?.target as Map)?.ParentFaction;
            if (!IsRealPlayerFaction(f)) f = Faction.OfPlayerSilentFail;
            if (f?.def == wildMenDef)
            {
                __state = __instance.def.letterLabel;
                __instance.def.letterLabel = "VFET.ManInBlackLabelReplacement".Translate();
            }
        }

        private static Exception FinalizerWandererJoinLabel(IncidentWorker_WandererJoin __instance, string __state, Exception __exception)
        {
            if (__state != null && __instance?.def != null)
                __instance.def.letterLabel = __state;
            return __exception;
        }

        // ---- VFET-10: StorytellerComp_IncidentChanceFinal & ResearchManager_FinishProject worldTicks ----

        public static Faction ResolveVfetNonSpectatorPlayer()
        {
            var cur = Faction.OfPlayerSilentFail;
            if (!MP.IsInMultiplayer || IsRealPlayerFaction(cur)) return Faction.OfPlayer;
            return FullCust3.LowestRealPlayer() ?? Faction.OfPlayer;
        }

        public static Map ResolveActingFactionHomeMap()
        {
            if (!MP.IsInMultiplayer) return Find.AnyPlayerHomeMap;
            var f = Faction.OfPlayerSilentFail;
            if (IsRealPlayerFaction(f) && Find.Maps != null)
            {
                Map best = null;
                for (int i = 0; i < Find.Maps.Count; i++)
                {
                    var m = Find.Maps[i];
                    if (m != null && m.IsPlayerHome && m.ParentFaction == f && (best == null || m.uniqueID < best.uniqueID))
                        best = m;
                }
                if (best != null) return best;
            }
            return Find.AnyPlayerHomeMap;
        }

        private static IEnumerable<CodeInstruction> TranspileIncidentChanceFinal(IEnumerable<CodeInstruction> instr)
        {
            var getTicks = AccessTools.PropertyGetter(typeof(TickManager), nameof(TickManager.TicksGame));
            var fireClock = AccessTools.Method(typeof(TribalsEraTick), nameof(TribalsEraTick.FireClock));
            var ofPlayer = AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
            var resolveF = AccessTools.Method(typeof(VanillaFactionsTribal), nameof(ResolveVfetNonSpectatorPlayer));
            foreach (var ci in instr)
            {
                if (ci.Calls(getTicks))
                {
                    var pop = new CodeInstruction(OpCodes.Pop);
                    pop.labels.AddRange(ci.labels);
                    pop.blocks.AddRange(ci.blocks);
                    yield return pop;
                    yield return new CodeInstruction(OpCodes.Call, fireClock);
                }
                else if (ci.Calls(ofPlayer))
                {
                    var repl = new CodeInstruction(OpCodes.Call, resolveF);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                }
                else yield return ci;
            }
        }

        private static IEnumerable<CodeInstruction> TranspileFinishProject(IEnumerable<CodeInstruction> instr)
        {
            var getTicks = AccessTools.PropertyGetter(typeof(TickManager), nameof(TickManager.TicksGame));
            var fireClock = AccessTools.Method(typeof(TribalsEraTick), nameof(TribalsEraTick.FireClock));
            var anyHome = AccessTools.PropertyGetter(typeof(Find), nameof(Find.AnyPlayerHomeMap));
            var actingHome = AccessTools.Method(typeof(VanillaFactionsTribal), nameof(ResolveActingFactionHomeMap));
            foreach (var ci in instr)
            {
                if (ci.Calls(getTicks))
                {
                    var pop = new CodeInstruction(OpCodes.Pop);
                    pop.labels.AddRange(ci.labels);
                    pop.blocks.AddRange(ci.blocks);
                    yield return pop;
                    yield return new CodeInstruction(OpCodes.Call, fireClock);
                }
                else if (ci.Calls(anyHome))
                {
                    var repl = new CodeInstruction(OpCodes.Call, actingHome);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                }
                else yield return ci;
            }
        }

        #endregion
    }
}
