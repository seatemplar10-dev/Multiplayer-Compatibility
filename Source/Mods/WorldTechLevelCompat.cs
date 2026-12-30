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
using Verse.Profile;

namespace Multiplayer.Compat
{
    /// <summary>
    /// World Tech Level (m00nl1ght.worldtechlevel, 3414187030) + 2-Layer Per-Faction Era Model (Solo &amp; Co-op):
    ///
    ///   Layer A (Per-Faction Era):
    ///     Reads each real player faction's authoritative era from TribalsEraStore (rows 523-529) when active,
    ///     or from its own saved per-faction map (Solo / non-VFET). On every FactionContext Push/Pop/Change
    ///     and targeted IncidentWorker.TryExecute, scopes WorldTechLevel.Current + ResearchUtility levels
    ///     to that faction's era (when the world is WTL-capped, i.e., &lt; TechLevel.Archotech).
    ///     Result: a Medieval colony never receives Spacer raids, traders, quests, or research while an allied
    ///     player faction is already Spacer.
    ///
    ///   Layer B (Planet Envelope):
    ///     WorldEra = max(worldBaseEra, manualWorldFloor, max(all real player faction eras)).
    ///     Active during spectator / world ticks and global pools. When the first player advances into a higher
    ///     era via VFE Tribals AdvanceToEra (Solo or Co-op), Layer B automatically raises GameComponent_TechLevel
    ///     and opens WTL's Window_AddFactions so newly unlocked factions can be added cleanly.
    ///     If the world was created uncapped (TechLevel.Archotech / All), WTL stays uncapped.
    ///
    ///   MP Sync:
    ///     - WITab_Planet "Change Tech Level" button routed through [SyncMethod] SetWorldTechLevelSynced(int).
    ///     - Window_AddFactions Confirm button routed through idempotent [SyncMethod] AddWorldFactionsSynced(string[]).
    /// </summary>
    [MpCompatFor("m00nl1ght.worldtechlevel")]
    public class WorldTechLevelCompat
    {
        private const string LogPrefix = "[MPCompat - WorldTechLevel] ";

        private static bool initialized;
        private static bool errorLogged;

        // WorldTechLevel reflection handles (loaded dynamically by LunarLoader.dll -> resolved in ExecuteWhenFinished).
        internal static Type wtlModType;
        internal static PropertyInfo wtlCurrentProp;
        internal static Type gameCompTechLevelType;
        internal static PropertyInfo compWorldTechLevelProp;
        internal static Type researchUtilityType;
        internal static FieldInfo initialResearchLevelField;
        internal static FieldInfo currentResearchLevelField;
        internal static Type settingsType;
        internal static MethodInfo refreshResearchViewWidthMethod;
        internal static Type windowAddFactionsType;
        internal static MethodInfo openIfAnyAvailableMethod;
        internal static FieldInfo windowFactionsField;
        internal static FieldInfo windowSelectedField;
        internal static Type techLevelUtilityType;
        internal static FieldInfo allSelectableTechLevelsField;
        internal static MethodInfo selectionLabelMethod;
        internal static FieldInfo wtlSettingsField;
        internal static MethodInfo applyChangesIfDirtyMethod;
        internal static MethodInfo applyLevelsMethod;
        internal static MethodInfo applyFiltersMethod;
        internal static FieldInfo questRetryStatsField;
        internal static Type questRetryEntryType;
        internal static ConstructorInfo questRetryEntryCtor;
        internal static FieldInfo questRetryEntryCountField;
        internal static FieldInfo questRetryEntryLastTryTickField;

        internal static readonly string[] SyncedFilterFieldNames =
        {
            "Filter_Factions", "Filter_Research", "Filter_Items", "Filter_Quests",
            "Filter_Incidents", "Filter_PawnKinds", "Filter_Apparel", "Filter_Weapons",
            "Filter_Possessions", "Filter_Prosthetics", "Filter_Backstories", "Filter_Traits",
            "Filter_Diseases", "Filter_Addictions", "Filter_DamageTypes", "Filter_Ideoligions",
            "Filter_Xenotypes", "Filter_BuildingMaterials", "Filter_MineableResources",
            "Filter_GenSteps", "Filter_WorldGenSteps", "Filter_UserInterface"
        };

        internal sealed class WtlSettingsSnapshot
        {
            public readonly Dictionary<string, bool> filters = new Dictionary<string, bool>(StringComparer.Ordinal);
            public bool alwaysAllowOffworld;
            public readonly Dictionary<string, TechLevel> overrides = new Dictionary<string, TechLevel>(StringComparer.Ordinal);
            public readonly List<string> factionsExcluded = new List<string>();
        }

        private static WtlSettingsSnapshot localSettingsBackup;
        private static bool sessionSettingsApplied;
        [ThreadStatic] private static bool applyingFromCompat;
        [ThreadStatic] private static bool inSettingsWindow;
        [ThreadStatic] private static WtlSettingsSnapshot preDrawLocalSnapshot;

        // VFE Tribals optional reflection handles (for Solo / AdvanceToEra bridge).
        private static Type vfetCompType;
        private static FieldInfo vfetInstanceField;
        private static FieldInfo vfetPlayerTechLevelField;
        private static FieldInfo eraAdvNewTechLevelField;

        // Multiplayer reflection handles (for Spectator detection when TribalsEraStore is absent).
        private static PropertyInfo mpWorldCompProp;
        private static FieldInfo mpSpectatorField;

        // Compiled fast-path delegates for hot FactionContext swaps (eliminates reflection + enum boxing).
        private static Func<TechLevel> getWtlCurrent;
        private static Action<TechLevel> setWtlCurrent;
        private static Func<object, TechLevel> getCompWorldTechLevel;
        private static Func<TechLevel> getInitialResearchLevel;
        private static Action<TechLevel> setInitialResearchLevel;
        private static Func<TechLevel> getCurrentResearchLevel;
        private static Action<TechLevel> setCurrentResearchLevel;
        private static Func<object> getVfetInstance;
        private static Func<object, TechLevel?> getVfetPlayerTechLevel;
        private static Func<object> getMpWorldComp;
        private static Func<object, Faction> getMpSpectator;
        private static Game cachedWtlCompGame;
        private static List<GameComponent> cachedWtlCompList;
        private static GameComponent cachedWtlComp;

        // Pristine FactionDef.techLevel snapshot taken once at startup.
        private static readonly Dictionary<FactionDef, TechLevel> pristineTechLevels = new Dictionary<FactionDef, TechLevel>();

        private static Vector2 mpAddFactionsScroll;

        public WorldTechLevelCompat(ModContentPack mod)
        {
            // WorldTechLevel.dll is loaded dynamically by LunarLoader.dll, so defer type lookup until startup finishes.
            LongEventHandler.ExecuteWhenFinished(InitLate);
        }

        internal static bool IsReady => initialized && wtlCurrentProp != null;

        private static void InitLate()
        {
            if (initialized)
                return;

            // Snapshot pristine FactionDef.techLevel before any game loads.
            pristineTechLevels.Clear();
            foreach (FactionDef fdef in DefDatabase<FactionDef>.AllDefsListForReading)
                pristineTechLevels[fdef] = fdef.techLevel;

            wtlModType = AccessTools.TypeByName("WorldTechLevel.WorldTechLevel");
            if (wtlModType == null)
            {
                Log.Warning(LogPrefix + "WorldTechLevel.WorldTechLevel type not found (LunarLoader did not load component).");
                return;
            }

            wtlCurrentProp = AccessTools.Property(wtlModType, "Current");
            gameCompTechLevelType = AccessTools.TypeByName("WorldTechLevel.GameComponent_TechLevel");
            compWorldTechLevelProp = AccessTools.Property(gameCompTechLevelType, "WorldTechLevel");
            researchUtilityType = AccessTools.TypeByName("WorldTechLevel.ResearchUtility");
            initialResearchLevelField = AccessTools.Field(researchUtilityType, "InitialResearchLevel");
            currentResearchLevelField = AccessTools.Field(researchUtilityType, "CurrentResearchLevel");
            settingsType = AccessTools.TypeByName("WorldTechLevel.WorldTechLevelSettings");
            refreshResearchViewWidthMethod = AccessTools.Method(settingsType, "RefreshResearchViewWidth");
            windowAddFactionsType = AccessTools.TypeByName("WorldTechLevel.Window_AddFactions");
            openIfAnyAvailableMethod = AccessTools.Method(windowAddFactionsType, "OpenIfAnyAvailable", new[] { typeof(TechLevel) });
            windowFactionsField = AccessTools.Field(windowAddFactionsType, "_factions");
            windowSelectedField = AccessTools.Field(windowAddFactionsType, "_selected");
            techLevelUtilityType = AccessTools.TypeByName("WorldTechLevel.TechLevelUtility");
            allSelectableTechLevelsField = AccessTools.Field(techLevelUtilityType, "AllSelectableTechLevels");
            selectionLabelMethod = AccessTools.Method(techLevelUtilityType, "SelectionLabel", new[] { typeof(TechLevel) });
            wtlSettingsField = AccessTools.Field(wtlModType, "Settings");
            applyChangesIfDirtyMethod = settingsType != null ? AccessTools.Method(settingsType, "ApplyChangesIfDirty") : null;
            applyLevelsMethod = settingsType != null ? AccessTools.Method(settingsType, "ApplyLevels") : null;
            applyFiltersMethod = settingsType != null ? AccessTools.Method(settingsType, "ApplyFilters") : null;
            var retryType = AccessTools.TypeByName("WorldTechLevel.QuestRetrySafeguard");
            questRetryStatsField = retryType != null ? AccessTools.Field(retryType, "_retryStats") : null;
            questRetryEntryType = retryType != null ? AccessTools.Inner(retryType, "Entry") : null;
            questRetryEntryCtor = questRetryEntryType != null ? AccessTools.Constructor(questRetryEntryType, new[] { typeof(int), typeof(int) }) : null;
            questRetryEntryCountField = questRetryEntryType != null ? AccessTools.Field(questRetryEntryType, "count") : null;
            questRetryEntryLastTryTickField = questRetryEntryType != null ? AccessTools.Field(questRetryEntryType, "lastTryTick") : null;

            // Optional VFE Tribals handles.
            vfetCompType = AccessTools.TypeByName("VFETribals.GameComponent_Tribals");
            if (vfetCompType != null)
            {
                vfetInstanceField = AccessTools.DeclaredField(vfetCompType, "Instance");
                vfetPlayerTechLevelField = AccessTools.DeclaredField(vfetCompType, "playerTechLevel");
                eraAdvNewTechLevelField = AccessTools.Field(AccessTools.TypeByName("VFETribals.EraAdvancementDef"), "newTechLevel");
            }

            // Multiplayer spectator lookup (cached once).
            Type mpType = AccessTools.TypeByName("Multiplayer.Client.Multiplayer");
            mpWorldCompProp = mpType != null ? AccessTools.Property(mpType, "WorldComp") : null;
            mpSpectatorField = AccessTools.Field("Multiplayer.Client.MultiplayerWorldComp:spectatorFaction");

            // Compile hot-path delegates for FactionContext swaps.
            var wtlGet = wtlCurrentProp?.GetGetMethod(true);
            if (wtlGet != null && wtlGet.IsStatic && wtlGet.ReturnType == typeof(TechLevel))
            {
                try { getWtlCurrent = (Func<TechLevel>)Delegate.CreateDelegate(typeof(Func<TechLevel>), wtlGet); }
                catch { getWtlCurrent = null; }
            }
            var wtlSet = wtlCurrentProp?.GetSetMethod(true);
            if (wtlSet != null && wtlSet.IsStatic)
            {
                try { setWtlCurrent = (Action<TechLevel>)Delegate.CreateDelegate(typeof(Action<TechLevel>), wtlSet); }
                catch { setWtlCurrent = null; }
            }
            getCompWorldTechLevel = FastField.MakeInstanceFunc0<TechLevel>(compWorldTechLevelProp?.GetGetMethod(true));
            getInitialResearchLevel = FastField.MakeStaticGetter<TechLevel>(initialResearchLevelField);
            setInitialResearchLevel = FastField.MakeStaticSetter<TechLevel>(initialResearchLevelField);
            getCurrentResearchLevel = FastField.MakeStaticGetter<TechLevel>(currentResearchLevelField);
            setCurrentResearchLevel = FastField.MakeStaticSetter<TechLevel>(currentResearchLevelField);
            getVfetInstance = FastField.MakeStaticGetter<object>(vfetInstanceField);
            getVfetPlayerTechLevel = FastField.MakeGetter<TechLevel?>(vfetPlayerTechLevelField);
            var mpWcGet = mpWorldCompProp?.GetGetMethod(true);
            if (mpWcGet != null && mpWcGet.IsStatic)
            {
                try { getMpWorldComp = (Func<object>)Delegate.CreateDelegate(typeof(Func<object>), mpWcGet); }
                catch { getMpWorldComp = null; }
            }
            getMpSpectator = FastField.MakeGetter<Faction>(mpSpectatorField);

            // 1) Sync methods (primitive/string[] arguments -> 100% serializer-safe).
            MP.RegisterSyncMethod(typeof(WorldTechLevelCompat), nameof(SetWorldTechLevelSynced));
            MP.RegisterSyncMethod(typeof(WorldTechLevelCompat), nameof(AddWorldFactionsSynced));
            MP.RegisterSyncMethod(typeof(WorldTechLevelCompat), nameof(SyncWtlSettingsSynced));

            // 2) Patch WTL UI: Planet tab tech-level button & description + Window_AddFactions confirm.
            var wiTabFill = AccessTools.Method("WorldTechLevel.Patches.Patch_WITab_Planet:FillTab_Postfix");
            if (wiTabFill != null)
            {
                MpCompat.harmony.Patch(
                    wiTabFill,
                    prefix: new HarmonyMethod(typeof(WorldTechLevelCompat), nameof(PreWiTabFillTab)));
            }

            var wiTabDesc = AccessTools.PropertyGetter(typeof(WITab_Planet), "Desc");
            if (wiTabDesc != null)
            {
                MpCompat.harmony.Patch(
                    wiTabDesc,
                    postfix: new HarmonyMethod(typeof(WorldTechLevelCompat), nameof(PostWiTabGetDesc)) { priority = Priority.Last });
            }

            var addFactionsDoWindow = AccessTools.Method(windowAddFactionsType, "DoWindowContents", new[] { typeof(Rect) });
            if (addFactionsDoWindow != null)
            {
                MpCompat.harmony.Patch(
                    addFactionsDoWindow,
                    prefix: new HarmonyMethod(typeof(WorldTechLevelCompat), nameof(PreAddFactionsDoWindowContents)));
            }

            // 2b) WTL-1: QuestRetrySafeguard worldTicks transpiler + BanditCamp non-Spectator player + host-synced settings.
            if (retryType != null)
            {
                var getRetry = AccessTools.Method(retryType, "GetRetryCount", new[] { typeof(QuestScriptDef) });
                var checkRetry = AccessTools.Method(retryType, "Check", new[] { typeof(QuestScriptDef), typeof(bool) });
                var retryTr = new HarmonyMethod(typeof(WorldTechLevelCompat), nameof(TranspileRetryTicks));
                if (getRetry != null) MpCompat.harmony.Patch(getRetry, transpiler: retryTr);
                if (checkRetry != null) MpCompat.harmony.Patch(checkRetry, transpiler: retryTr);
            }

            var banditCanUse = AccessTools.Method("WorldTechLevel.Patches.Patch_QuestNode_Root_Mission_BanditCamp:CanUseFaction");
            if (banditCanUse != null)
            {
                MpCompat.harmony.Patch(
                    banditCanUse,
                    transpiler: new HarmonyMethod(typeof(WorldTechLevelCompat), nameof(TranspileBanditCanUseFaction)));
            }

            var doSettings = AccessTools.Method(wtlModType, "DoSettingsWindowContents", new[] { typeof(Rect) });
            if (doSettings != null)
            {
                MpCompat.harmony.Patch(
                    doSettings,
                    prefix: new HarmonyMethod(typeof(WorldTechLevelCompat), nameof(PreDoSettingsWindow)),
                    finalizer: new HarmonyMethod(typeof(WorldTechLevelCompat), nameof(FinalizerDoSettingsWindow)));
            }

            var writeSettings = AccessTools.Method(wtlModType, "WriteSettings");
            if (writeSettings != null)
            {
                MpCompat.harmony.Patch(
                    writeSettings,
                    postfix: new HarmonyMethod(typeof(WorldTechLevelCompat), nameof(PostWriteSettings)));
            }

            var blockApply = new HarmonyMethod(typeof(WorldTechLevelCompat), nameof(PreBlockUnsyncedSettingsApply)) { priority = Priority.First };
            if (applyChangesIfDirtyMethod != null) MpCompat.harmony.Patch(applyChangesIfDirtyMethod, prefix: blockApply);
            if (applyLevelsMethod != null) MpCompat.harmony.Patch(applyLevelsMethod, prefix: blockApply);
            if (applyFiltersMethod != null) MpCompat.harmony.Patch(applyFiltersMethod, prefix: blockApply);

            // 3) Subscribe to MpLifecycleBridge.OnFactionContextChanged with Late priority
            //    so TribalsEraStore (Early) swaps first and we read its updated era.
            MpLifecycleBridge.SubscribeFactionContextChanged(OnFactionContextChanged, LifecyclePriority.Late, MpCompat.harmony);

            // 4) Patch IncidentWorker.TryExecute so world-tick incidents targeting a player map ALWAYS use that map's Layer A era.
            var tryExecute = AccessTools.Method(typeof(IncidentWorker), nameof(IncidentWorker.TryExecute), new[] { typeof(IncidentParms) });
            if (tryExecute != null)
            {
                MpCompat.harmony.Patch(
                    tryExecute,
                    prefix: new HarmonyMethod(typeof(WorldTechLevelCompat), nameof(PreIncidentTryExecute)),
                    finalizer: new HarmonyMethod(typeof(WorldTechLevelCompat), nameof(FinalizerIncidentTryExecute)));
            }

            // 5) Patch VFE Tribals AdvanceToEra so advancing an era (Solo or Co-op) raises Layer B automatically.
            if (vfetCompType != null)
            {
                var advance = AccessTools.DeclaredMethod(vfetCompType, "AdvanceToEra");
                if (advance != null)
                {
                    MpCompat.harmony.Patch(
                        advance,
                        postfix: new HarmonyMethod(typeof(WorldTechLevelCompat), nameof(PostTribalsAdvanceToEra)));
                }
            }

            // 6) Clear static GameComponent reference cleanly on return to main menu.
            var clearAll = AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
            if (clearAll != null)
            {
                MpCompat.harmony.Patch(
                    clearAll,
                    postfix: new HarmonyMethod(typeof(WorldTechLevelCompat), nameof(PostClearAllMapsAndWorld)));
            }

            initialized = true;
            Log.Message(LogPrefix + "Active: synced WITab_Planet + Window_AddFactions, plus 2-Layer Per-Faction Era bridge (Layer A per-faction WTL + Layer B planet envelope).");
        }

        // ---- WTL Reflection Helpers ----

        private static GameComponent GetWtlGameComp()
        {
            var g = Current.Game;
            if (g == null || gameCompTechLevelType == null) return null;
            var comps = g.components;
            if (ReferenceEquals(g, cachedWtlCompGame) && ReferenceEquals(comps, cachedWtlCompList) && cachedWtlComp != null)
                return cachedWtlComp;
            cachedWtlCompGame = g;
            cachedWtlCompList = comps;
            return cachedWtlComp = g.GetComponent(gameCompTechLevelType);
        }

        internal static void InvalidateWtlCompCache()
        {
            cachedWtlCompGame = null;
            cachedWtlCompList = null;
            cachedWtlComp = null;
        }

        internal static TechLevel GetCurrentWtl()
        {
            if (!IsReady) return TechLevel.Archotech;
            return getWtlCurrent != null ? getWtlCurrent() : (TechLevel)wtlCurrentProp.GetValue(null);
        }

        internal static TechLevel ClampForWtl(TechLevel level)
        {
            if (level == TechLevel.Undefined) return TechLevel.Archotech;
            return level < TechLevel.Neolithic ? TechLevel.Neolithic : level;
        }

        internal static void SetCurrentWtl(TechLevel level)
        {
            if (!IsReady) return;
            var clamped = ClampForWtl(level);
            if (setWtlCurrent != null) setWtlCurrent(clamped);
            else wtlCurrentProp.SetValue(null, clamped);
        }

        internal static TechLevel GetSavedWorldTechLevel()
        {
            if (!IsReady || Current.Game == null || gameCompTechLevelType == null || compWorldTechLevelProp == null)
                return GetCurrentWtl();
            var comp = GetWtlGameComp();
            if (comp == null) return GetCurrentWtl();
            return getCompWorldTechLevel != null ? getCompWorldTechLevel(comp) : (TechLevel)compWorldTechLevelProp.GetValue(comp);
        }

        internal static void SetSavedWorldTechLevel(TechLevel level)
        {
            if (!IsReady || Current.Game == null || gameCompTechLevelType == null || compWorldTechLevelProp == null)
                return;
            var comp = GetWtlGameComp();
            if (comp != null)
                compWorldTechLevelProp.SetValue(comp, level);
        }

        internal static TechLevel GetInitialResearchLevel()
        {
            if (!IsReady || initialResearchLevelField == null) return TechLevel.Undefined;
            return getInitialResearchLevel != null ? getInitialResearchLevel() : (TechLevel)initialResearchLevelField.GetValue(null);
        }

        internal static void SetInitialResearchLevel(TechLevel level)
        {
            if (!IsReady || initialResearchLevelField == null) return;
            if (setInitialResearchLevel != null) setInitialResearchLevel(level);
            else initialResearchLevelField.SetValue(null, level);
        }

        internal static TechLevel GetCurrentResearchLevel()
        {
            if (!IsReady || currentResearchLevelField == null) return TechLevel.Undefined;
            return getCurrentResearchLevel != null ? getCurrentResearchLevel() : (TechLevel)currentResearchLevelField.GetValue(null);
        }

        internal static void SetCurrentResearchLevel(TechLevel level)
        {
            if (!IsReady || currentResearchLevelField == null) return;
            if (setCurrentResearchLevel != null) setCurrentResearchLevel(level);
            else currentResearchLevelField.SetValue(null, level);
        }

        internal static TechLevel GetPristineTechLevel(FactionDef def)
        {
            if (def != null)
            {
                TechLevel? fromTribals = TribalsEraStore.Pristine?.Invoke(def);
                if (fromTribals.HasValue && fromTribals.Value != TechLevel.Undefined)
                    return fromTribals.Value;
                if (pristineTechLevels.TryGetValue(def, out TechLevel snap))
                    return snap;
                return def.techLevel;
            }
            return TechLevel.Industrial;
        }

        internal static bool IsSpectator(Faction faction)
        {
            if (faction == null)
                return false;
            try
            {
                Faction spec = TribalsEraStore.HooksInstalled ? TribalsEraStore.Spectator?.Invoke() : null;
                if (spec == null && mpWorldCompProp != null && mpSpectatorField != null)
                {
                    object wc = getMpWorldComp != null ? getMpWorldComp() : mpWorldCompProp.GetValue(null);
                    spec = wc != null ? (getMpSpectator != null ? getMpSpectator(wc) : mpSpectatorField.GetValue(wc) as Faction) : null;
                }
                if (spec != null)
                    return faction.loadID == spec.loadID;
                return MP.IsInMultiplayer && faction.IsPlayer && faction.Hidden && faction.Name == "Spectator";
            }
            catch
            {
                return false;
            }
        }

        internal static bool IsSpectatorId(int factionId)
        {
            try
            {
                Faction spec = TribalsEraStore.HooksInstalled ? TribalsEraStore.Spectator?.Invoke() : null;
                if (spec == null && mpWorldCompProp != null && mpSpectatorField != null)
                {
                    object wc = getMpWorldComp != null ? getMpWorldComp() : mpWorldCompProp.GetValue(null);
                    spec = wc != null ? (getMpSpectator != null ? getMpSpectator(wc) : mpSpectatorField.GetValue(wc) as Faction) : null;
                }
                if (spec != null)
                    return factionId == spec.loadID;
                if (!MP.IsInMultiplayer || Find.World == null || Find.World.factionManager == null)
                    return false;
                var list = Find.World.factionManager.AllFactionsListForReading;
                for (int i = 0; i < list.Count; i++)
                {
                    var f = list[i];
                    if (f != null && f.loadID == factionId)
                        return f.IsPlayer && f.Hidden && f.Name == "Spectator";
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        public static int WorldTicks() => TribalsEraTick.FireClock();

        public static Faction ResolveBanditCampPlayer()
        {
            var cur = Faction.OfPlayer;
            if (!MP.IsInMultiplayer || cur == null || !IsSpectator(cur))
                return cur;
            Faction best = null;
            var all = Find.World?.factionManager?.AllFactionsListForReading;
            if (all != null)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    var f = all[i];
                    if (f != null && f.IsPlayer && !IsSpectator(f) && (best == null || f.loadID < best.loadID))
                        best = f;
                }
            }
            return best ?? cur;
        }

        private static IEnumerable<CodeInstruction> TranspileRetryTicks(IEnumerable<CodeInstruction> instr)
        {
            var getTicks = AccessTools.PropertyGetter(typeof(TickManager), nameof(TickManager.TicksGame));
            var worldTicks = AccessTools.Method(typeof(WorldTechLevelCompat), nameof(WorldTicks));
            foreach (var ci in instr)
            {
                if (ci.Calls(getTicks))
                {
                    var pop = new CodeInstruction(OpCodes.Pop);
                    pop.labels.AddRange(ci.labels);
                    pop.blocks.AddRange(ci.blocks);
                    yield return pop;
                    yield return new CodeInstruction(OpCodes.Call, worldTicks);
                }
                else
                {
                    yield return ci;
                }
            }
        }

        private static IEnumerable<CodeInstruction> TranspileBanditCanUseFaction(IEnumerable<CodeInstruction> instr)
        {
            var ofPlayer = AccessTools.PropertyGetter(typeof(Faction), nameof(Faction.OfPlayer));
            var resolve = AccessTools.Method(typeof(WorldTechLevelCompat), nameof(ResolveBanditCampPlayer));
            foreach (var ci in instr)
            {
                if (ci.Calls(ofPlayer))
                {
                    var repl = new CodeInstruction(OpCodes.Call, resolve);
                    repl.labels.AddRange(ci.labels);
                    repl.blocks.AddRange(ci.blocks);
                    yield return repl;
                }
                else
                {
                    yield return ci;
                }
            }
        }

        // ---- WTL Host-Synced Settings Helpers ----

        private static object GetEntryObj(object settings, string fieldName)
        {
            if (settings == null || settingsType == null) return null;
            return AccessTools.Field(settingsType, fieldName)?.GetValue(settings);
        }

        private static object ReadEntryValue(object entry)
        {
            if (entry == null) return null;
            var t = entry.GetType();
            var f = AccessTools.Field(t, "Value");
            if (f != null) return f.GetValue(entry);
            var p = AccessTools.Property(t, "Value");
            return p?.GetValue(entry);
        }

        private static void WriteEntryValue(object entry, object value)
        {
            if (entry == null) return;
            var t = entry.GetType();
            var f = AccessTools.Field(t, "Value");
            if (f != null) { f.SetValue(entry, value); return; }
            var p = AccessTools.Property(t, "Value");
            p?.SetValue(entry, value);
        }

        internal static WtlSettingsSnapshot CaptureLiveSettings()
        {
            var snap = new WtlSettingsSnapshot();
            var settings = wtlSettingsField?.GetValue(null);
            if (settings == null) return snap;

            for (int i = 0; i < SyncedFilterFieldNames.Length; i++)
            {
                var name = SyncedFilterFieldNames[i];
                var val = ReadEntryValue(GetEntryObj(settings, name));
                snap.filters[name] = val is bool b ? b : true;
            }
            var off = ReadEntryValue(GetEntryObj(settings, "AlwaysAllowOffworld"));
            snap.alwaysAllowOffworld = off is bool ob && ob;

            if (ReadEntryValue(GetEntryObj(settings, "Overrides")) is Dictionary<string, TechLevel> ov)
            {
                foreach (var kv in ov)
                    snap.overrides[kv.Key] = kv.Value;
            }
            if (ReadEntryValue(GetEntryObj(settings, "FactionsExcluded")) is List<string> ex)
            {
                snap.factionsExcluded.AddRange(ex);
            }
            return snap;
        }

        private static bool SnapshotsEqual(WtlSettingsSnapshot a, WtlSettingsSnapshot b)
        {
            if (a == null || b == null) return false;
            if (a.alwaysAllowOffworld != b.alwaysAllowOffworld) return false;
            if (a.filters.Count != b.filters.Count) return false;
            foreach (var kv in a.filters)
            {
                if (!b.filters.TryGetValue(kv.Key, out var bv) || bv != kv.Value) return false;
            }
            if (a.overrides.Count != b.overrides.Count) return false;
            foreach (var kv in a.overrides)
            {
                if (!b.overrides.TryGetValue(kv.Key, out var bv) || bv != kv.Value) return false;
            }
            if (a.factionsExcluded.Count != b.factionsExcluded.Count) return false;
            for (int i = 0; i < a.factionsExcluded.Count; i++)
            {
                if (!string.Equals(a.factionsExcluded[i], b.factionsExcluded[i], StringComparison.Ordinal)) return false;
            }
            return true;
        }

        internal static void ApplySettingsSnapshot(WtlSettingsSnapshot snap, bool isSessionApply, bool rebuildCaches = true, bool forceRebuild = false)
        {
            if (snap == null || !IsReady) return;
            var settings = wtlSettingsField?.GetValue(null);
            if (settings == null) return;

            if (isSessionApply && localSettingsBackup == null)
                localSettingsBackup = CaptureLiveSettings();

            var before = CaptureLiveSettings();
            bool filtersChanged = false;
            bool levelsChanged = false;

            for (int i = 0; i < SyncedFilterFieldNames.Length; i++)
            {
                var name = SyncedFilterFieldNames[i];
                if (!snap.filters.TryGetValue(name, out var targetVal)) continue;
                if (!before.filters.TryGetValue(name, out var curVal) || curVal != targetVal)
                {
                    WriteEntryValue(GetEntryObj(settings, name), targetVal);
                    filtersChanged = true;
                }
            }

            if (before.alwaysAllowOffworld != snap.alwaysAllowOffworld)
            {
                WriteEntryValue(GetEntryObj(settings, "AlwaysAllowOffworld"), snap.alwaysAllowOffworld);
                levelsChanged = true;
            }

            if (ReadEntryValue(GetEntryObj(settings, "Overrides")) is Dictionary<string, TechLevel> liveOv)
            {
                bool ovDiff = liveOv.Count != snap.overrides.Count;
                if (!ovDiff)
                {
                    foreach (var kv in snap.overrides)
                    {
                        if (!liveOv.TryGetValue(kv.Key, out var cur) || cur != kv.Value) { ovDiff = true; break; }
                    }
                }
                if (ovDiff)
                {
                    liveOv.Clear();
                    foreach (var kv in snap.overrides)
                        liveOv[kv.Key] = kv.Value;
                    levelsChanged = true;
                }
            }

            if (ReadEntryValue(GetEntryObj(settings, "FactionsExcluded")) is List<string> liveEx)
            {
                bool exDiff = liveEx.Count != snap.factionsExcluded.Count;
                if (!exDiff)
                {
                    for (int i = 0; i < liveEx.Count; i++)
                    {
                        if (!string.Equals(liveEx[i], snap.factionsExcluded[i], StringComparison.Ordinal))
                        {
                            exDiff = true;
                            break;
                        }
                    }
                }
                if (exDiff)
                {
                    liveEx.Clear();
                    liveEx.AddRange(snap.factionsExcluded);
                    levelsChanged = true;
                }
            }

            if (isSessionApply) sessionSettingsApplied = true;

            if (rebuildCaches)
            {
                bool prevApplying = applyingFromCompat;
                applyingFromCompat = true;
                try
                {
                    if (levelsChanged || forceRebuild) applyLevelsMethod?.Invoke(settings, null);
                    if (filtersChanged || forceRebuild) applyFiltersMethod?.Invoke(settings, null);
                }
                catch (Exception e)
                {
                    LogOnce("ApplySettingsSnapshot refresh failed: " + e.Message);
                }
                finally
                {
                    applyingFromCompat = prevApplying;
                }
            }
        }

        private static bool PreBlockUnsyncedSettingsApply()
        {
            if (MP.IsInMultiplayer && sessionSettingsApplied && !applyingFromCompat)
                return false;
            return true;
        }

        private static void RestoreLocalSettings()
        {
            if (!sessionSettingsApplied || localSettingsBackup == null) return;
            var backup = localSettingsBackup;
            sessionSettingsApplied = false;
            localSettingsBackup = null;
            ApplySettingsSnapshot(backup, isSessionApply: false);
        }

        private static void PreDoSettingsWindow()
        {
            if (!MP.IsInMultiplayer || !sessionSettingsApplied || localSettingsBackup == null || inSettingsWindow)
                return;
            inSettingsWindow = true;
            preDrawLocalSnapshot = localSettingsBackup;
            ApplySettingsSnapshot(localSettingsBackup, isSessionApply: false, rebuildCaches: false);
        }

        private static Exception FinalizerDoSettingsWindow(Exception __exception)
        {
            if (inSettingsWindow)
            {
                inSettingsWindow = false;
                var afterLocal = CaptureLiveSettings();
                bool localChanged = preDrawLocalSnapshot == null || !SnapshotsEqual(preDrawLocalSnapshot, afterLocal);
                preDrawLocalSnapshot = null;
                localSettingsBackup = afterLocal;
                var comp = GameComponent_WorldTechLevelEras.Instance;
                if (MP.IsInMultiplayer && comp != null && comp.HasSyncedSettings)
                    ApplySettingsSnapshot(comp.ToSettingsSnapshot(), isSessionApply: true, rebuildCaches: localChanged, forceRebuild: localChanged);
            }
            return __exception;
        }

        private static void PostWriteSettings()
        {
            try
            {
                if (!IsReady || Current.Game == null) return;
                var comp = GameComponent_WorldTechLevelEras.Instance;
                if (comp == null) return;

                if (!MP.IsInMultiplayer)
                {
                    comp.CaptureLocalSettings();
                    return;
                }
                if (!MP.InInterface) return;

                var localSnap = localSettingsBackup ?? CaptureLiveSettings();
                if (comp.HasSyncedSettings && SnapshotsEqual(localSnap, comp.ToSettingsSnapshot()))
                    return;

                var fNames = new List<string>(SyncedFilterFieldNames.Length);
                var fVals = new List<bool>(SyncedFilterFieldNames.Length);
                for (int i = 0; i < SyncedFilterFieldNames.Length; i++)
                {
                    var n = SyncedFilterFieldNames[i];
                    fNames.Add(n);
                    fVals.Add(localSnap.filters.TryGetValue(n, out var v) ? v : true);
                }
                var ovOrdered = localSnap.overrides.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
                var ovKeys = ovOrdered.Select(kv => kv.Key).ToArray();
                var ovVals = ovOrdered.Select(kv => (int)kv.Value).ToArray();
                var excl = localSnap.factionsExcluded.ToArray();

                SyncWtlSettingsSynced(fNames.ToArray(), fVals.ToArray(), localSnap.alwaysAllowOffworld, ovKeys, ovVals, excl);
            }
            catch (Exception e)
            {
                LogOnce("PostWriteSettings failed: " + e.Message);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncWtlSettingsSynced(string[] filterNames, bool[] filterVals, bool alwaysAllowOffworld, string[] overrideKeys, int[] overrideVals, string[] factionsExcluded)
        {
            var comp = GameComponent_WorldTechLevelEras.Instance;
            if (comp == null || !IsReady) return;
            var snap = new WtlSettingsSnapshot { alwaysAllowOffworld = alwaysAllowOffworld };
            if (filterNames != null && filterVals != null)
            {
                int n = Math.Min(filterNames.Length, filterVals.Length);
                for (int i = 0; i < n; i++)
                    if (!filterNames[i].NullOrEmpty()) snap.filters[filterNames[i]] = filterVals[i];
            }
            if (overrideKeys != null && overrideVals != null)
            {
                int n = Math.Min(overrideKeys.Length, overrideVals.Length);
                for (int i = 0; i < n; i++)
                    if (!overrideKeys[i].NullOrEmpty()) snap.overrides[overrideKeys[i]] = (TechLevel)overrideVals[i];
            }
            if (factionsExcluded != null)
            {
                for (int i = 0; i < factionsExcluded.Length; i++)
                    if (!factionsExcluded[i].NullOrEmpty()) snap.factionsExcluded.Add(factionsExcluded[i]);
            }
            comp.ApplyFromSyncedSnapshot(snap);
        }

        /// <summary>
        /// Reads the authoritative TechLevel for a player faction:
        /// 1) TribalsEraStore record when multifaction VFE Tribals store is active,
        /// 2) live GameComponent_Tribals.playerTechLevel when single-faction VFE Tribals is active,
        /// 3) null otherwise (caller falls back to GameComponent_WorldTechLevelEras / pristine def).
        /// </summary>
        internal static TechLevel? TryReadTribalsEra(Faction faction)
        {
            if (faction == null || !faction.IsPlayer || IsSpectator(faction))
                return null;

            if (TribalsEraStore.HooksInstalled && TribalsEraStore.IsActive())
            {
                object comp = TribalsEraStore.CompInstance?.Invoke();
                var store = TribalsEraStore.StoreOf(comp);
                if (store != null)
                {
                    if (store.eraCurrentFactionId == faction.loadID && comp != null && vfetPlayerTechLevelField != null)
                    {
                        var live = getVfetPlayerTechLevel != null ? getVfetPlayerTechLevel(comp) : vfetPlayerTechLevelField.GetValue(comp) as TechLevel?;
                        if (live.HasValue && live.Value != TechLevel.Undefined)
                            return live.Value;
                    }
                    if (store.records.TryGetValue(faction.loadID, out var rec) && rec.playerTechLevel.HasValue && rec.playerTechLevel.Value != TechLevel.Undefined)
                        return rec.playerTechLevel.Value;
                }
            }
            else if (vfetInstanceField != null && vfetPlayerTechLevelField != null)
            {
                object comp = getVfetInstance != null ? getVfetInstance() : vfetInstanceField.GetValue(null);
                if (comp != null && faction == Faction.OfPlayerSilentFail)
                {
                    var live = getVfetPlayerTechLevel != null ? getVfetPlayerTechLevel(comp) : vfetPlayerTechLevelField.GetValue(comp) as TechLevel?;
                    if (live.HasValue && live.Value != TechLevel.Undefined)
                        return live.Value;
                }
            }

            return null;
        }

        internal static void RefreshResearchUi()
        {
            try
            {
                refreshResearchViewWidthMethod?.Invoke(null, null);
                if (MainButtonDefOf.Research?.TabWindow is MainTabWindow_Research researchTab)
                    researchTab.cachedVisibleResearchProjects = null;
            }
            catch (Exception e)
            {
                LogOnce("RefreshResearchUi failed: " + e.Message);
            }
        }

        internal static void OpenAddFactionsPopup(TechLevel prevWorldEra, TechLevel newWorldEra)
        {
            if (!IsReady || openIfAnyAvailableMethod == null || Find.WindowStack == null)
                return;
            if (windowAddFactionsType != null && Find.WindowStack.Windows.Any(w => windowAddFactionsType.IsInstanceOfType(w)))
                return;

            TechLevel savedCurrent = GetCurrentWtl();
            SetCurrentWtl(newWorldEra);
            try
            {
                openIfAnyAvailableMethod.Invoke(null, new object[] { prevWorldEra });
            }
            catch (Exception e)
            {
                LogOnce("OpenIfAnyAvailable failed: " + e.Message);
            }
            finally
            {
                SetCurrentWtl(savedCurrent);
            }
        }

        internal static string SelectionLabel(TechLevel tl)
        {
            if (selectionLabelMethod != null)
            {
                try { return (string)selectionLabelMethod.Invoke(null, new object[] { tl }); }
                catch { }
            }
            return tl.ToStringHuman();
        }

        private static void LogOnce(string msg)
        {
            if (errorLogged) return;
            errorLogged = true;
            Log.Error(LogPrefix + msg);
        }

        // ---- Harmony Patches ----

        private static void OnFactionContextChanged(Faction faction)
        {
            if (Scribe.mode == LoadSaveMode.Inactive)
                GameComponent_WorldTechLevelEras.Instance?.ApplyFactionContext(faction ?? Faction.OfPlayerSilentFail);
        }

        private static void PostClearAllMapsAndWorld()
        {
            try
            {
                (questRetryStatsField?.GetValue(null) as IDictionary)?.Clear();
            }
            catch { }
            InvalidateWtlCompCache();
            RestoreLocalSettings();
            GameComponent_WorldTechLevelEras.Instance = null;
        }

        private static void PostTribalsAdvanceToEra(object def)
        {
            var comp = GameComponent_WorldTechLevelEras.Instance;
            if (comp == null || def == null || eraAdvNewTechLevelField == null)
                return;

            Faction activeFaction = Faction.OfPlayerSilentFail;
            if (activeFaction == null || !activeFaction.IsPlayer || IsSpectator(activeFaction))
                return;

            TechLevel newTl = (TechLevel)eraAdvNewTechLevelField.GetValue(def);
            comp.OnPlayerEraAdvanced(activeFaction, newTl);
        }

        private static void PreIncidentTryExecute(IncidentParms parms, ref TechLevel? __state)
        {
            __state = null;
            var comp = GameComponent_WorldTechLevelEras.Instance;
            if (comp == null || !comp.IsWorldCapped || !IsReady)
                return;

            if (parms?.target is Map targetMap && targetMap.ParentFaction is { IsPlayer: true } targetFaction && !IsSpectator(targetFaction))
            {
                TechLevel targetEra = comp.GetFactionEra(targetFaction);
                TechLevel cur = GetCurrentWtl();
                if (cur != targetEra)
                {
                    __state = cur;
                    comp.InvalidateAppliedContext();
                    SetCurrentWtl(targetEra);
                }
            }
        }

        private static void FinalizerIncidentTryExecute(TechLevel? __state)
        {
            if (__state.HasValue && IsReady)
            {
                GameComponent_WorldTechLevelEras.Instance?.InvalidateAppliedContext();
                SetCurrentWtl(__state.Value);
            }
        }

        private static bool PreWiTabFillTab(WITab_Planet __0)
        {
            if (!MP.IsInMultiplayer)
                return true;

            if (Current.ProgramState != ProgramState.Playing || __0 == null)
                return false;

            var rect = new Rect(10f, __0.size.y - 40f, 200f, 30f);
            string label = "WorldTechLevel.ChangeTechLevel".Translate().CapitalizeFirst();
            if (!Widgets.ButtonText(rect, label))
                return false;

            var selectable = allSelectableTechLevelsField?.GetValue(null) as IEnumerable<TechLevel>;
            if (selectable == null)
                return false;

            var options = new List<FloatMenuOption>();
            foreach (TechLevel tl in selectable)
            {
                int capturedInt = (int)tl;
                options.Add(new FloatMenuOption(SelectionLabel(tl), () => SetWorldTechLevelSynced(capturedInt)));
            }
            Find.WindowStack.Add(new FloatMenu(options));
            return false;
        }

        private static void PostWiTabGetDesc(ref string __result)
        {
            var comp = GameComponent_WorldTechLevelEras.Instance;
            if (comp == null || !IsReady || !comp.IsWorldCapped)
                return;

            Faction localFaction = Faction.OfPlayerSilentFail;
            if (localFaction == null || !localFaction.IsPlayer || IsSpectator(localFaction))
                return;

            TechLevel worldEra = comp.GetEffectiveWorldEra();
            TechLevel factionEra = comp.GetFactionEra(localFaction);
            if (worldEra != factionEra)
            {
                __result += $"Planet Era Cap: {SelectionLabel(worldEra)} (Your faction: {SelectionLabel(factionEra)})\n";
            }
        }

        private static bool PreAddFactionsDoWindowContents(Window __instance, Rect rect)
        {
            if (!MP.IsInMultiplayer)
                return true;

            var factions = windowFactionsField?.GetValue(__instance) as FactionDef[];
            var selected = windowSelectedField?.GetValue(__instance) as bool[];
            if (factions == null || selected == null)
                return true;

            float curY = rect.y;
            string msg = "WorldTechLevel.AddFactions.Message".Translate();
            float msgH = Text.CalcHeight(msg, rect.width);
            Widgets.Label(new Rect(rect.x, curY, rect.width, msgH), msg);
            curY += msgH + 8f;

            float footerH = 40f;
            var outRect = new Rect(rect.x, curY, rect.width, Mathf.Max(60f, rect.yMax - curY - footerH));
            var viewRect = new Rect(0f, 0f, outRect.width - 16f, factions.Length * 30f);

            Widgets.BeginScrollView(outRect, ref mpAddFactionsScroll, viewRect);
            for (int i = 0; i < factions.Length; i++)
            {
                FactionDef fdef = factions[i];
                var rowRect = new Rect(0f, i * 30f, viewRect.width, 28f);
                if (i % 2 == 0)
                    Widgets.DrawLightHighlight(rowRect);
                TooltipHandler.TipRegion(rowRect, fdef.Description);
                bool alreadyPresent = Find.FactionManager.AllFactions.Any(f => f.def == fdef);
                string rowLabel = alreadyPresent ? $"{fdef.LabelCap} (already added)" : (string)fdef.LabelCap;
                Widgets.CheckboxLabeled(rowRect, rowLabel, ref selected[i], disabled: alreadyPresent);
            }
            Widgets.EndScrollView();

            float btnY = rect.yMax - 32f;
            float halfW = (rect.width - 10f) * 0.5f;
            if (Widgets.ButtonText(new Rect(rect.x, btnY, halfW, 30f), "Cancel".Translate()))
            {
                __instance.Close();
            }
            if (Widgets.ButtonText(new Rect(rect.x + halfW + 10f, btnY, halfW, 30f), "Confirm".Translate()))
            {
                var chosenNames = new List<string>();
                for (int i = 0; i < factions.Length; i++)
                {
                    if (selected[i] && factions[i] != null && !Find.FactionManager.AllFactions.Any(f => f.def == factions[i]))
                        chosenNames.Add(factions[i].defName);
                }
                if (chosenNames.Count > 0)
                    AddWorldFactionsSynced(chosenNames.ToArray());
                __instance.Close();
            }

            return false;
        }

        // ---- Synced Commands ----

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SetWorldTechLevelSynced(int techLevelInt)
        {
            if (!IsReady || Current.Game == null)
                return;

            TechLevel value = (TechLevel)techLevelInt;
            var comp = GameComponent_WorldTechLevelEras.Instance;
            TechLevel prevWorldEra = comp != null ? comp.GetEffectiveWorldEra() : GetSavedWorldTechLevel();

            if (comp != null)
            {
                comp.SetManualWorldFloor(value);
            }
            else
            {
                SetCurrentWtl(value);
                SetSavedWorldTechLevel(value);
            }

            Log.Message(LogPrefix + $"Synced world tech level changed from {SelectionLabel(prevWorldEra)} to {SelectionLabel(value)}.");
            RefreshResearchUi();

            TechLevel newWorldEra = comp != null ? comp.GetEffectiveWorldEra() : value;
            if (newWorldEra > prevWorldEra)
                OpenAddFactionsPopup(prevWorldEra, newWorldEra);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void AddWorldFactionsSynced(string[] factionDefNames)
        {
            if (factionDefNames == null || factionDefNames.Length == 0 || Find.World == null || Find.World.factionManager == null)
                return;

            var comp = GameComponent_WorldTechLevelEras.Instance;
            TechLevel prevCurrent = GetCurrentWtl();
            if (comp != null && IsReady)
                SetCurrentWtl(comp.GetEffectiveWorldEra());

            try
            {
                var created = new List<Faction>();
                foreach (string defName in factionDefNames.Where(s => !s.NullOrEmpty()).Distinct().OrderBy(s => s, StringComparer.Ordinal))
                {
                    FactionDef fdef = DefDatabase<FactionDef>.GetNamedSilentFail(defName);
                    if (fdef == null || Find.FactionManager.AllFactions.Any(f => f.def == fdef))
                        continue;

                    try
                    {
                        FactionGenerator.CreateFactionAndAddToManager(fdef);
                        Faction added = Find.FactionManager.AllFactionsListForReading.LastOrDefault(f => f.def == fdef);
                        if (added != null)
                        {
                            created.Add(added);
                            Log.Message(LogPrefix + $"Synced add faction: {fdef.defName} (loadID={added.loadID})");
                        }
                    }
                    catch (Exception e)
                    {
                        Log.Error(LogPrefix + $"Failed to add faction {fdef.defName}: {e}");
                        Messages.Message("WorldTechLevel.AddFactions.Error".Translate(fdef.LabelCap), MessageTypeDefOf.RejectInput, false);
                    }
                }

                if (created.Count > 0)
                {
                    Find.IdeoManager.SortIdeos();
                    foreach (Faction faction in created)
                    {
                        if (faction.def.hidden)
                            continue;

                        int settlementCount = Rand.RangeInclusive(3, 7);
                        for (int i = 0; i < settlementCount; i++)
                        {
                            PlanetTile tile = TileFinder.RandomSettlementTileFor(faction);
                            if (!tile.Valid)
                                continue;
                            var settlement = (Settlement)WorldObjectMaker.MakeWorldObject(WorldObjectDefOf.Settlement);
                            settlement.SetFaction(faction);
                            settlement.Tile = tile;
                            settlement.Name = SettlementNameGenerator.GenerateSettlementName(settlement);
                            Find.WorldObjects.Add(settlement);
                        }
                    }

                    Messages.Message("WorldTechLevel.AddFactions.Success".Translate(created.Count), MessageTypeDefOf.NeutralEvent, false);
                }

                // Close any open Window_AddFactions on all clients once handled.
                if (windowAddFactionsType != null && Find.WindowStack != null)
                {
                    var openWindows = Find.WindowStack.Windows.Where(w => windowAddFactionsType.IsInstanceOfType(w)).ToList();
                    foreach (var w in openWindows)
                        w.Close(doCloseSound: false);
                }
            }
            finally
            {
                if (IsReady)
                    SetCurrentWtl(prevCurrent);
            }
        }
    }

    /// <summary>
    /// Per-faction WTL era &amp; ResearchUtility snapshot record saved in GameComponent_WorldTechLevelEras.
    /// </summary>
    public class WtlFactionEraRecord : IExposable
    {
        public TechLevel techLevel = TechLevel.Undefined;
        public TechLevel initialResearchLevel = TechLevel.Undefined;
        public TechLevel currentResearchLevel = TechLevel.Undefined;

        public void ExposeData()
        {
            Scribe_Values.Look(ref techLevel, "techLevel", TechLevel.Undefined);
            Scribe_Values.Look(ref initialResearchLevel, "initialResearchLevel", TechLevel.Undefined);
            Scribe_Values.Look(ref currentResearchLevel, "currentResearchLevel", TechLevel.Undefined);
        }
    }

    /// <summary>
    /// Persistent GameComponent backing Layer A (per-faction WTL era + ResearchUtility levels) and
    /// Layer B (Planet Envelope = max(worldBaseEra, manualWorldFloor, max(real player eras))).
    /// Inert when WorldTechLevel is not loaded.
    /// </summary>
    public class GameComponent_WorldTechLevelEras : GameComponent
    {
        public static GameComponent_WorldTechLevelEras Instance;

        private SortedDictionary<int, WtlFactionEraRecord> records = new SortedDictionary<int, WtlFactionEraRecord>();
        private TechLevel worldBaseEra = TechLevel.Undefined;
        private TechLevel manualWorldFloor = TechLevel.Undefined;
        private TechLevel lastAppliedWorldEra = TechLevel.Undefined;

        private int activeFactionId = -1;
        private int lastResearchUiFactionId = -1;
        private bool contextApplied;
        private TechLevel lastAppliedCurrentWtl = TechLevel.Undefined;

        internal void InvalidateAppliedContext()
        {
            contextApplied = false;
            lastAppliedCurrentWtl = TechLevel.Undefined;
        }

        // Host-synced WorldTechLevelSettings persisted with the game.
        private bool settingsCaptured;
        private List<string> syncedFilterNames;
        private List<bool> syncedFilterValues;
        private bool syncedAlwaysAllowOffworld;
        private List<string> syncedOverrideKeys;
        private List<int> syncedOverrideValues;
        private List<string> syncedFactionsExcluded;

        public bool HasSyncedSettings => settingsCaptured;

        public void CaptureLocalSettings()
        {
            var snap = WorldTechLevelCompat.CaptureLiveSettings();
            StoreSnapshot(snap);
        }

        internal void ApplyFromSyncedSnapshot(WorldTechLevelCompat.WtlSettingsSnapshot snap)
        {
            StoreSnapshot(snap);
            if (MP.IsInMultiplayer)
                WorldTechLevelCompat.ApplySettingsSnapshot(snap, isSessionApply: true);
        }

        private void StoreSnapshot(WorldTechLevelCompat.WtlSettingsSnapshot snap)
        {
            settingsCaptured = true;
            syncedFilterNames = new List<string>(WorldTechLevelCompat.SyncedFilterFieldNames.Length);
            syncedFilterValues = new List<bool>(WorldTechLevelCompat.SyncedFilterFieldNames.Length);
            for (int i = 0; i < WorldTechLevelCompat.SyncedFilterFieldNames.Length; i++)
            {
                var n = WorldTechLevelCompat.SyncedFilterFieldNames[i];
                syncedFilterNames.Add(n);
                syncedFilterValues.Add(snap.filters.TryGetValue(n, out var v) ? v : true);
            }
            syncedAlwaysAllowOffworld = snap.alwaysAllowOffworld;
            var ov = snap.overrides.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
            syncedOverrideKeys = ov.Select(kv => kv.Key).ToList();
            syncedOverrideValues = ov.Select(kv => (int)kv.Value).ToList();
            syncedFactionsExcluded = new List<string>(snap.factionsExcluded);
        }

        internal WorldTechLevelCompat.WtlSettingsSnapshot ToSettingsSnapshot()
        {
            var snap = new WorldTechLevelCompat.WtlSettingsSnapshot
            {
                alwaysAllowOffworld = syncedAlwaysAllowOffworld
            };
            if (syncedFilterNames != null && syncedFilterValues != null)
            {
                int n = Math.Min(syncedFilterNames.Count, syncedFilterValues.Count);
                for (int i = 0; i < n; i++)
                    if (!syncedFilterNames[i].NullOrEmpty()) snap.filters[syncedFilterNames[i]] = syncedFilterValues[i];
            }
            if (syncedOverrideKeys != null && syncedOverrideValues != null)
            {
                int n = Math.Min(syncedOverrideKeys.Count, syncedOverrideValues.Count);
                for (int i = 0; i < n; i++)
                    if (!syncedOverrideKeys[i].NullOrEmpty()) snap.overrides[syncedOverrideKeys[i]] = (TechLevel)syncedOverrideValues[i];
            }
            if (syncedFactionsExcluded != null)
                snap.factionsExcluded.AddRange(syncedFactionsExcluded);
            return snap;
        }

        private void SyncSessionSettingsOnLoad()
        {
            if (!WorldTechLevelCompat.IsReady) return;
            if (!MP.IsInMultiplayer)
            {
                CaptureLocalSettings();
                return;
            }
            if (!settingsCaptured && MP.IsHosting)
                CaptureLocalSettings();
            if (settingsCaptured)
                WorldTechLevelCompat.ApplySettingsSnapshot(ToSettingsSnapshot(), isSessionApply: true);
        }

        private void StripSpectatorRecords()
        {
            if (records == null || records.Count == 0) return;
            List<int> bad = null;
            foreach (var kv in records)
            {
                if (WorldTechLevelCompat.IsSpectatorId(kv.Key))
                {
                    if (bad == null) bad = new List<int>();
                    bad.Add(kv.Key);
                }
            }
            if (bad != null)
            {
                for (int i = 0; i < bad.Count; i++)
                    records.Remove(bad[i]);
            }
            if (activeFactionId >= 0 && WorldTechLevelCompat.IsSpectatorId(activeFactionId))
                activeFactionId = -1;
        }

        public GameComponent_WorldTechLevelEras(Game game)
        {
            Instance = this;
        }

        public bool IsWorldCapped
        {
            get
            {
                if (!WorldTechLevelCompat.IsReady)
                    return false;
                EnsureWorldBaseCaptured();
                if (manualWorldFloor == TechLevel.Archotech || worldBaseEra == TechLevel.Archotech)
                    return false;
                TechLevel eff = GetEffectiveWorldEra();
                return eff != TechLevel.Undefined && eff < TechLevel.Archotech;
            }
        }

        public void SetManualWorldFloor(TechLevel floor)
        {
            manualWorldFloor = floor;
            worldBaseEra = floor;
            TechLevel newWorldEra = GetEffectiveWorldEra();
            lastAppliedWorldEra = newWorldEra;
            contextApplied = false;
            WorldTechLevelCompat.SetSavedWorldTechLevel(newWorldEra);
            ReapplyCurrentContext();
        }

        public TechLevel GetEffectiveWorldEra()
        {
            EnsureWorldBaseCaptured();
            if (manualWorldFloor == TechLevel.Archotech || worldBaseEra == TechLevel.Archotech)
                return TechLevel.Archotech;

            TechLevel best = worldBaseEra;
            if (manualWorldFloor > best)
                best = manualWorldFloor;

            if (Find.World?.factionManager != null)
            {
                var factions = Find.World.factionManager.AllFactionsListForReading;
                for (int i = 0; i < factions.Count; i++)
                {
                    Faction f = factions[i];
                    if (f == null || !f.IsPlayer || WorldTechLevelCompat.IsSpectator(f))
                        continue;
                    TechLevel fEra = GetFactionEra(f);
                    if (fEra > best)
                        best = fEra;
                }
            }

            if (best == TechLevel.Undefined)
                best = WorldTechLevelCompat.IsReady ? WorldTechLevelCompat.GetSavedWorldTechLevel() : TechLevel.Archotech;

            return best;
        }

        public TechLevel GetFactionEra(Faction faction)
        {
            if (faction == null || !faction.IsPlayer || WorldTechLevelCompat.IsSpectator(faction))
                return GetEffectiveWorldEra();

            TechLevel? tribalsEra = WorldTechLevelCompat.TryReadTribalsEra(faction);
            WtlFactionEraRecord rec = GetOrCreateRecord(faction);
            if (tribalsEra.HasValue && tribalsEra.Value != TechLevel.Undefined)
            {
                rec.techLevel = tribalsEra.Value;
                return tribalsEra.Value;
            }
            if (rec.techLevel != TechLevel.Undefined)
                return rec.techLevel;
            return WorldTechLevelCompat.GetPristineTechLevel(faction.def);
        }

        private WtlFactionEraRecord GetOrCreateRecord(Faction faction)
        {
            if (records.TryGetValue(faction.loadID, out var existing))
                return existing;

            TechLevel start = WorldTechLevelCompat.TryReadTribalsEra(faction)
                ?? WorldTechLevelCompat.GetPristineTechLevel(faction.def);
            var rec = new WtlFactionEraRecord
            {
                techLevel = start,
                initialResearchLevel = start,
                currentResearchLevel = start,
            };
            records[faction.loadID] = rec;
            return rec;
        }

        private void FlushActiveResearchLevels()
        {
            if (activeFactionId < 0 || !WorldTechLevelCompat.IsReady)
                return;
            if (!records.TryGetValue(activeFactionId, out var rec))
                return;

            TechLevel initR = WorldTechLevelCompat.GetInitialResearchLevel();
            TechLevel currR = WorldTechLevelCompat.GetCurrentResearchLevel();
            if (initR != TechLevel.Undefined) rec.initialResearchLevel = initR;
            if (currR != TechLevel.Undefined) rec.currentResearchLevel = currR;
        }

        public void ApplyFactionContext(Faction newFaction)
        {
            if (Scribe.mode != LoadSaveMode.Inactive || !WorldTechLevelCompat.IsReady || Find.World == null || Find.World.factionManager == null)
                return;

            bool isRealPlayer = newFaction != null && newFaction.IsPlayer && !WorldTechLevelCompat.IsSpectator(newFaction);
            int targetId = isRealPlayer ? newFaction.loadID : -1;
            if (contextApplied
                && targetId == activeFactionId
                && lastAppliedCurrentWtl != TechLevel.Undefined
                && WorldTechLevelCompat.GetCurrentWtl() == lastAppliedCurrentWtl)
                return;

            FlushActiveResearchLevels();
            EnsureWorldBaseCaptured();

            // Spectator / world tick -> Layer B (Planet Envelope).
            if (!isRealPlayer)
            {
                activeFactionId = -1;
                TechLevel worldEra = GetEffectiveWorldEra();
                WorldTechLevelCompat.SetCurrentWtl(worldEra);
                lastAppliedCurrentWtl = WorldTechLevelCompat.ClampForWtl(worldEra);
                contextApplied = true;
                return;
            }

            // Real player faction -> Layer A (Per-faction era + ResearchUtility levels).
            activeFactionId = targetId;
            WtlFactionEraRecord rec = GetOrCreateRecord(newFaction);
            TechLevel fEra = GetFactionEra(newFaction);

            bool capped;
            if (manualWorldFloor == TechLevel.Archotech || worldBaseEra == TechLevel.Archotech)
            {
                capped = false;
            }
            else
            {
                TechLevel eff = GetEffectiveWorldEra();
                capped = eff != TechLevel.Undefined && eff < TechLevel.Archotech;
            }

            TechLevel desiredWtl = capped ? fEra : TechLevel.Archotech;
            WorldTechLevelCompat.SetCurrentWtl(desiredWtl);
            lastAppliedCurrentWtl = WorldTechLevelCompat.ClampForWtl(desiredWtl);

            if (rec.initialResearchLevel != TechLevel.Undefined)
                WorldTechLevelCompat.SetInitialResearchLevel(rec.initialResearchLevel);
            if (rec.currentResearchLevel != TechLevel.Undefined)
                WorldTechLevelCompat.SetCurrentResearchLevel(rec.currentResearchLevel);

            if (lastResearchUiFactionId != activeFactionId)
            {
                lastResearchUiFactionId = activeFactionId;
                if (MainButtonDefOf.Research?.TabWindow is MainTabWindow_Research researchTab)
                    researchTab.cachedVisibleResearchProjects = null;
            }
            contextApplied = true;
        }

        public void OnPlayerEraAdvanced(Faction faction, TechLevel newTechLevel)
        {
            if (!WorldTechLevelCompat.IsReady || faction == null || !faction.IsPlayer || WorldTechLevelCompat.IsSpectator(faction))
                return;

            contextApplied = false;
            EnsureWorldBaseCaptured();
            // Compare against lastAppliedWorldEra BEFORE updating records, because AdvanceToEra already wrote
            // playerTechLevel on GameComponent_Tribals before this postfix ran.
            TechLevel prevWorldEra = lastAppliedWorldEra != TechLevel.Undefined ? lastAppliedWorldEra : worldBaseEra;

            WtlFactionEraRecord rec = GetOrCreateRecord(faction);
            rec.techLevel = newTechLevel;
            if (rec.currentResearchLevel < newTechLevel)
                rec.currentResearchLevel = newTechLevel;

            TechLevel newWorldEra = GetEffectiveWorldEra();
            if (IsWorldCapped)
            {
                WorldTechLevelCompat.SetSavedWorldTechLevel(newWorldEra);
                WorldTechLevelCompat.SetCurrentWtl(activeFactionId == faction.loadID ? newTechLevel : newWorldEra);
            }

            WorldTechLevelCompat.RefreshResearchUi();

            if (IsWorldCapped && newWorldEra > prevWorldEra)
            {
                lastAppliedWorldEra = newWorldEra;
                Log.Message($"[MPCompat - WorldTechLevel] Layer B Planet Era raised {WorldTechLevelCompat.SelectionLabel(prevWorldEra)} -> {WorldTechLevelCompat.SelectionLabel(newWorldEra)} (triggered by {faction.Name}).");
                if (Current.ProgramState == ProgramState.Playing)
                    WorldTechLevelCompat.OpenAddFactionsPopup(prevWorldEra, newWorldEra);
            }
        }

        public void ReapplyCurrentContext()
        {
            contextApplied = false;
            ApplyFactionContext(Faction.OfPlayerSilentFail);
        }

        private void EnsureWorldBaseCaptured()
        {
            if (worldBaseEra == TechLevel.Undefined && WorldTechLevelCompat.IsReady)
            {
                worldBaseEra = WorldTechLevelCompat.GetSavedWorldTechLevel();
                if (worldBaseEra == TechLevel.Undefined)
                    worldBaseEra = WorldTechLevelCompat.GetCurrentWtl();
                if (lastAppliedWorldEra == TechLevel.Undefined)
                    lastAppliedWorldEra = worldBaseEra;
            }
        }

        private void SeedAllPlayerFactions()
        {
            if (Scribe.mode != LoadSaveMode.Inactive || !WorldTechLevelCompat.IsReady || Find.World == null || Find.World.factionManager == null)
                return;
            StripSpectatorRecords();
            EnsureWorldBaseCaptured();
            var factions = Find.FactionManager.AllFactionsListForReading;
            for (int i = 0; i < factions.Count; i++)
            {
                Faction f = factions[i];
                if (f != null && f.IsPlayer && !WorldTechLevelCompat.IsSpectator(f))
                    GetOrCreateRecord(f);
            }
            if (lastAppliedWorldEra == TechLevel.Undefined)
                lastAppliedWorldEra = GetEffectiveWorldEra();
        }

        public override void StartedNewGame()
        {
            base.StartedNewGame();
            Instance = this;
            WorldTechLevelCompat.InvalidateWtlCompCache();
            activeFactionId = -1;
            contextApplied = false;
            SyncSessionSettingsOnLoad();
            SeedAllPlayerFactions();
            ReapplyCurrentContext();
        }

        public override void LoadedGame()
        {
            base.LoadedGame();
            Instance = this;
            WorldTechLevelCompat.InvalidateWtlCompCache();
            activeFactionId = -1;
            contextApplied = false;
            SyncSessionSettingsOnLoad();
            SeedAllPlayerFactions();
            ReapplyCurrentContext();
        }

        public override void FinalizeInit()
        {
            base.FinalizeInit();
            Instance = this;
            WorldTechLevelCompat.InvalidateWtlCompCache();
            contextApplied = false;
            SyncSessionSettingsOnLoad();
            SeedAllPlayerFactions();
            ReapplyCurrentContext();
        }

        public override void ExposeData()
        {
            base.ExposeData();
            Instance = this;
            if (!WorldTechLevelCompat.IsReady)
                return;

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                FlushActiveResearchLevels();
                StripSpectatorRecords();
            }

            List<int> ids = null;
            List<WtlFactionEraRecord> vals = null;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                ids = new List<int>(records.Count);
                vals = new List<WtlFactionEraRecord>(records.Count);
                foreach (var kv in records)
                {
                    if (WorldTechLevelCompat.IsSpectatorId(kv.Key))
                        continue;
                    ids.Add(kv.Key);
                    vals.Add(kv.Value);
                }
            }

            Scribe_Collections.Look(ref ids, "wtlFactionIds", LookMode.Value);
            Scribe_Collections.Look(ref vals, "wtlFactionRecords", LookMode.Deep);
            Scribe_Values.Look(ref worldBaseEra, "worldBaseEra", TechLevel.Undefined);
            Scribe_Values.Look(ref manualWorldFloor, "manualWorldFloor", TechLevel.Undefined);
            Scribe_Values.Look(ref lastAppliedWorldEra, "lastAppliedWorldEra", TechLevel.Undefined);

            Scribe_Values.Look(ref settingsCaptured, "wtlSettingsCaptured", false, true);
            Scribe_Collections.Look(ref syncedFilterNames, "wtlFilterNames", LookMode.Value);
            Scribe_Collections.Look(ref syncedFilterValues, "wtlFilterValues", LookMode.Value);
            Scribe_Values.Look(ref syncedAlwaysAllowOffworld, "wtlAlwaysAllowOffworld", false, true);
            Scribe_Collections.Look(ref syncedOverrideKeys, "wtlOverrideKeys", LookMode.Value);
            Scribe_Collections.Look(ref syncedOverrideValues, "wtlOverrideValues", LookMode.Value);
            Scribe_Collections.Look(ref syncedFactionsExcluded, "wtlFactionsExcluded", LookMode.Value);

            List<string> retryKeys = null;
            List<int> retryCounts = null;
            List<int> retryTicks = null;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                if (WorldTechLevelCompat.questRetryStatsField?.GetValue(null) is IDictionary retryDict
                    && retryDict.Count > 0
                    && WorldTechLevelCompat.questRetryEntryCountField != null
                    && WorldTechLevelCompat.questRetryEntryLastTryTickField != null)
                {
                    var pairs = new List<KeyValuePair<string, object>>(retryDict.Count);
                    foreach (DictionaryEntry de in retryDict)
                    {
                        if (de.Key is string key && de.Value != null)
                            pairs.Add(new KeyValuePair<string, object>(key, de.Value));
                    }
                    pairs.Sort((a, b) => StringComparer.Ordinal.Compare(a.Key, b.Key));
                    retryKeys = new List<string>(pairs.Count);
                    retryCounts = new List<int>(pairs.Count);
                    retryTicks = new List<int>(pairs.Count);
                    for (int i = 0; i < pairs.Count; i++)
                    {
                        retryKeys.Add(pairs[i].Key);
                        retryCounts.Add((int)WorldTechLevelCompat.questRetryEntryCountField.GetValue(pairs[i].Value));
                        retryTicks.Add((int)WorldTechLevelCompat.questRetryEntryLastTryTickField.GetValue(pairs[i].Value));
                    }
                }
            }

            Scribe_Collections.Look(ref retryKeys, "wtlRetryKeys", LookMode.Value);
            Scribe_Collections.Look(ref retryCounts, "wtlRetryCounts", LookMode.Value);
            Scribe_Collections.Look(ref retryTicks, "wtlRetryTicks", LookMode.Value);

            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                var rebuilt = new SortedDictionary<int, WtlFactionEraRecord>();
                if (ids != null && vals != null)
                {
                    int n = Math.Min(ids.Count, vals.Count);
                    for (int i = 0; i < n; i++)
                    {
                        if (vals[i] != null)
                            rebuilt[ids[i]] = vals[i];
                    }
                }
                records = rebuilt;

                if (WorldTechLevelCompat.questRetryStatsField?.GetValue(null) is IDictionary retryDict
                    && WorldTechLevelCompat.questRetryEntryCtor != null)
                {
                    retryDict.Clear();
                    if (retryKeys != null && retryCounts != null && retryTicks != null)
                    {
                        int n = Math.Min(retryKeys.Count, Math.Min(retryCounts.Count, retryTicks.Count));
                        for (int i = 0; i < n; i++)
                        {
                            if (!retryKeys[i].NullOrEmpty())
                                retryDict[retryKeys[i]] = WorldTechLevelCompat.questRetryEntryCtor.Invoke(new object[] { retryCounts[i], retryTicks[i] });
                        }
                    }
                }
            }

            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                WorldTechLevelCompat.InvalidateWtlCompCache();
                records ??= new SortedDictionary<int, WtlFactionEraRecord>();
                activeFactionId = -1;
                contextApplied = false;
                StripSpectatorRecords();
            }
        }
    }
}
