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
using Verse.Sound;

namespace Multiplayer.Compat
{
    // FULL1127 L1 batch 4 (FIX_PATCH_2). One class per mod, each logs one line so a boot log shows it.
    // Colored Deep Resources (kikohi.coloreddeepresources): NO-FIX. The 1.7 game dll has DeepResourceGrid.drawer (CellBoolDrawer), so GetField("drawer") is not null.
    // Auto-Extract Genes (nibato.autoextractgenes): NO-FIX. The sim read is a mod setting (class A, same settings file on both PCs)
    // and the extractor loop walks mapPawns.AllPawnsSpawned in list order; the existing AutoExtractGenes module already syncs isEnabled.

    /// <summary>Loading Progress (ilyvion.loadingprogress). Its prefix on LongEventHandler.ExecuteToExecuteWhenFinished returns false and
    /// re-queues the deferred actions as own long events, which displaces Multiplayer's post-load deferred actions. In Multiplayer the
    /// mod's prefix is made to return true so vanilla runs the queue. Outside Multiplayer the mod behaves as before.</summary>
    [MpCompatFor("ilyvion.loadingprogress")]
    public class LoadingProgressFull1127
    {
        public LoadingProgressFull1127(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("ilyvion.LoadingProgress.LongEventHandler_ExecuteToExecuteWhenFinished_Patches");
            var prefix = AccessTools.DeclaredMethod(type, "Prefix");
            MpCompat.harmony.Patch(prefix, prefix: new HarmonyMethod(typeof(LoadingProgressFull1127), nameof(SkipModPrefix)) { priority = Priority.First });
            Log.Message("[MPCompat - FULL1127 L1] Loading Progress: deferred-action replacement disabled in Multiplayer registered");
        }

        private static bool SkipModPrefix(ref bool __result)
        {
            if (!MP.IsInMultiplayer) return true;
            __result = true; // true = run the original ExecuteToExecuteWhenFinished
            return false;
        }
    }

    /// <summary>Discoveries (ferny.discoveries). Full MP determinism compat (DISC-1):
    /// - Selection discovery synced via SyncDiscover.
    /// - MarkResearchDiscovered runs synchronously inside TryDiscover regardless of local IsMuted()/showPopup so CanStartNow never diverges.
    /// - Window_Discovery.Close never mutates simulation state and never pauses in MP; DoSnooze is purely local UI (ExposeSnooze skipped in MP).
    /// - DiscoveryQueue popups gated on RealPlayerFaction.
    /// - DiscoverySettings host-synced with saveToClient forced false in MP; Reset synced; MarkStartingThingsDiscovered guarded for null GameInitData;
    ///   ReadingOutcomeDoerGainResearch.OnReadingTick guaranteed to clear shouldSkip via Finalizer.</summary>
    [MpCompatFor("ferny.discoveries")]
    public class DiscoveriesFull1127
    {
        internal static bool Active;

        private static Type trackerType, queueType, modType, settingsType, winDiscType, winUnlocksType, unlockExtType, unlockObjType, canStartPatchType;
        private static MethodInfo tryDiscover;
        private static MethodInfo tryShowNext;
        private static MethodInfo isDiscoveredThing;
        private static MethodInfo isDiscoveredFaction;
        private static MethodInfo getDiscoveryThing;
        private static MethodInfo shouldExcludeThing;
        private static MethodInfo isResearchDiscovered;
        private static MethodInfo markResearchDiscovered;
        private static MethodInfo shouldObscureResearch;
        private static MethodInfo shouldObscureRecipe;
        private static MethodInfo getUnlockProjects;
        private static MethodInfo buildDiscoveryCache;
        private static MethodInfo enqueueUnlocks;
        private static MethodInfo resetTracker;
        private static MethodInfo invalidateNiceBillTab;
        private static Type excludeExtType;

        private static FieldInfo fModSettings, fPendingRecipeUnlocks, fWinDiscDef, fCanStartShouldSkip;
        private static FieldInfo fDiscoveryEnabled, fExcludeScenario, fExcludeXenos, fExcludeAnimals;
        private static FieldInfo fEnableThings, fEnablePawns, fDisableResearchUnlock, fHideRecipes, fSaveToClient, fPauseAfterClose;
        private static ConstructorInfo discoveryUnlockCtor;
        private static PropertyInfo mpRealPlayerProp;

        internal sealed class DiscSettingsSnapshot
        {
            public bool discoveryEnabled = true;
            public bool excludeStartingScenario = true;
            public bool excludeStartingXenotypes = true;
            public bool excludeStartingAnimals = true;
            public bool enableDiscoveryForThings = true;
            public bool enableDiscoveryForPawns = true;
            public bool disableResearchUnlockSystem;
            public bool hideRecipesWithUndiscoveredIngredients = true;
            public bool saveToClient;
        }

        private static DiscSettingsSnapshot localBackup;
        private static bool sessionApplied;
        [ThreadStatic] private static bool inSettingsWindow;
        [ThreadStatic] private static DiscSettingsSnapshot preDrawLocalSnapshot;
        private static readonly Dictionary<Def, List<ResearchProjectDef>> localUiUnlockedResearch = new Dictionary<Def, List<ResearchProjectDef>>();

        public DiscoveriesFull1127(ModContentPack mod)
        {
            trackerType = AccessTools.TypeByName("Discoveries.DiscoveryTracker");
            queueType = AccessTools.TypeByName("Discoveries.DiscoveryQueue");
            modType = AccessTools.TypeByName("Discoveries.DiscoveriesMod");
            settingsType = AccessTools.TypeByName("Discoveries.DiscoverySettings");
            winDiscType = AccessTools.TypeByName("Discoveries.Window_Discovery");
            winUnlocksType = AccessTools.TypeByName("Discoveries.Window_Unlocks");
            unlockExtType = AccessTools.TypeByName("Discoveries.UnlockResearchOnDiscovery");
            unlockObjType = AccessTools.TypeByName("Discoveries.DiscoveryUnlock");
            canStartPatchType = AccessTools.TypeByName("Discoveries.ResearchProjectDef_CanStartNow_Patch");

            tryDiscover = AccessTools.Method(trackerType, "TryDiscover");
            tryShowNext = AccessTools.Method(queueType, "TryShowNext");
            if (tryDiscover == null || tryShowNext == null) throw new Exception("Discoveries members not found");

            isDiscoveredThing = AccessTools.Method(trackerType, "IsDiscovered", new[] { typeof(Thing) });
            isDiscoveredFaction = AccessTools.Method(trackerType, "IsDiscovered", new[] { typeof(FactionDef) });
            getDiscoveryThing = AccessTools.Method(trackerType, "GetDiscoveryThing", new[] { typeof(Thing) });
            shouldExcludeThing = AccessTools.Method(trackerType, "ShouldExcludeThing", new[] { typeof(Thing) });
            isResearchDiscovered = AccessTools.Method(trackerType, "IsResearchDiscovered", new[] { typeof(ResearchProjectDef) });
            markResearchDiscovered = AccessTools.Method(trackerType, "MarkResearchDiscovered", new[] { typeof(ResearchProjectDef) });
            shouldObscureResearch = AccessTools.Method(trackerType, "ShouldObscureResearch", new[] { typeof(ResearchProjectDef) });
            shouldObscureRecipe = AccessTools.Method(trackerType, "ShouldObscureRecipe", new[] { typeof(RecipeDef) });
            buildDiscoveryCache = AccessTools.Method(trackerType, "BuildDiscoveryCache");
            resetTracker = AccessTools.Method(trackerType, "Reset");
            enqueueUnlocks = AccessTools.Method(queueType, "EnqueueUnlocks");
            getUnlockProjects = unlockExtType == null ? null : AccessTools.Method(unlockExtType, "GetProjects");
            excludeExtType = AccessTools.TypeByName("Discoveries.ExcludeFromDiscoveries");
            invalidateNiceBillTab = AccessTools.Method("Discoveries.NiceBillTabCompat:InvalidateRecipeLists");

            fModSettings = modType == null ? null : AccessTools.Field(modType, "settings");
            fPendingRecipeUnlocks = AccessTools.Field(trackerType, "pendingRecipeUnlocks");
            fWinDiscDef = winDiscType == null ? null : AccessTools.Field(winDiscType, "def");
            fCanStartShouldSkip = canStartPatchType == null ? null : AccessTools.Field(canStartPatchType, "shouldSkip");

            if (settingsType != null)
            {
                fDiscoveryEnabled = AccessTools.Field(settingsType, "discoveryEnabled");
                fExcludeScenario = AccessTools.Field(settingsType, "excludeStartingScenario");
                fExcludeXenos = AccessTools.Field(settingsType, "excludeStartingXenotypes");
                fExcludeAnimals = AccessTools.Field(settingsType, "excludeStartingAnimals");
                fEnableThings = AccessTools.Field(settingsType, "enableDiscoveryForThings");
                fEnablePawns = AccessTools.Field(settingsType, "enableDiscoveryForPawns");
                fDisableResearchUnlock = AccessTools.Field(settingsType, "disableResearchUnlockSystem");
                fHideRecipes = AccessTools.Field(settingsType, "hideRecipesWithUndiscoveredIngredients");
                fSaveToClient = AccessTools.Field(settingsType, "saveToClient");
                fPauseAfterClose = AccessTools.Field(settingsType, "pauseAfterDiscoveryClose");
            }
            if (unlockObjType != null)
                discoveryUnlockCtor = AccessTools.Constructor(unlockObjType, new[] { typeof(Def), typeof(bool) });

            var mpType = AccessTools.TypeByName("Multiplayer.Client.Multiplayer");
            mpRealPlayerProp = mpType == null ? null : AccessTools.Property(mpType, "RealPlayerFaction");

            var h = MpCompat.harmony;

            MP.RegisterSyncMethod(typeof(DiscoveriesFull1127), nameof(SyncDiscover));
            MP.RegisterSyncMethod(typeof(DiscoveriesFull1127), nameof(SyncDiscoverySettings));
            MP.RegisterSyncMethod(typeof(DiscoveriesFull1127), nameof(SyncResetDiscoveries));

            h.Patch(AccessTools.Method("Discoveries.Selector_Select_Patch:Postfix"),
                prefix: new HarmonyMethod(typeof(DiscoveriesFull1127), nameof(PreSelectPostfix)) { priority = Priority.First });

            // 1) Synchronous MarkResearchDiscovered inside TryDiscover regardless of IsMuted()/showPopup.
            h.Patch(tryDiscover,
                postfix: new HarmonyMethod(typeof(DiscoveriesFull1127), nameof(PostTryDiscover)));

            // 2) Window_Discovery.Close: no sim mutation, no TickManager.Pause() in MP; local UI shows queued unlocks.
            var winDiscClose = winDiscType == null ? null : AccessTools.DeclaredMethod(winDiscType, "Close", new[] { typeof(bool) });
            if (winDiscClose != null)
                h.Patch(winDiscClose, prefix: new HarmonyMethod(typeof(DiscoveriesFull1127), nameof(PreWindowDiscoveryClose)));

            // 3) Keep DoSnooze purely local UI (never scribe snoozeUntilTick into shared save).
            var exposeSnooze = AccessTools.DeclaredMethod(trackerType, "ExposeSnooze");
            if (exposeSnooze != null)
                h.Patch(exposeSnooze, prefix: new HarmonyMethod(typeof(DiscoveriesFull1127), nameof(SkipInMp)));

            // 4) Gate DiscoveryQueue popups on RealPlayerFaction.
            var enqDisc = AccessTools.DeclaredMethod(queueType, "EnqueueDiscovery");
            if (enqDisc != null)
                h.Patch(enqDisc, prefix: new HarmonyMethod(typeof(DiscoveriesFull1127), nameof(PreQueuePopupGate)));
            if (enqueueUnlocks != null)
                h.Patch(enqueueUnlocks, prefix: new HarmonyMethod(typeof(DiscoveriesFull1127), nameof(PreQueuePopupGate)));

            // 5) Guard MarkStartingThingsDiscovered for Find.GameInitData == null.
            var markStart = AccessTools.DeclaredMethod(trackerType, "MarkStartingThingsDiscovered");
            if (markStart != null)
                h.Patch(markStart, prefix: new HarmonyMethod(typeof(DiscoveriesFull1127), nameof(PreMarkStartingThings)));

            // 6) Finalizer on ReadingOutcomeDoerGainResearch.OnReadingTick so shouldSkip never sticks true on throw.
            var onReading = AccessTools.DeclaredMethod(typeof(ReadingOutcomeDoerGainResearch), nameof(ReadingOutcomeDoerGainResearch.OnReadingTick));
            if (onReading != null && fCanStartShouldSkip != null)
                h.Patch(onReading, finalizer: new HarmonyMethod(typeof(DiscoveriesFull1127), nameof(FinalizerOnReadingTick)));

            // 7) Host-sync DiscoverySettings (forcing saveToClient = false in MP) + sync Reset().
            if (resetTracker != null)
                h.Patch(resetTracker, prefix: new HarmonyMethod(typeof(DiscoveriesFull1127), nameof(PreResetTracker)));

            if (modType != null)
            {
                var doWin = AccessTools.DeclaredMethod(modType, "DoSettingsWindowContents");
                if (doWin != null)
                    h.Patch(doWin,
                        prefix: new HarmonyMethod(typeof(DiscoveriesFull1127), nameof(PreDoSettingsWindow)),
                        finalizer: new HarmonyMethod(typeof(DiscoveriesFull1127), nameof(FinalizerDoSettingsWindow)));

                var writeSet = AccessTools.DeclaredMethod(modType, "WriteSettings");
                if (writeSet != null)
                    h.Patch(writeSet, postfix: new HarmonyMethod(typeof(DiscoveriesFull1127), nameof(PostWriteSettings)));
            }

            var clearAll = AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
            if (clearAll != null)
                h.Patch(clearAll, postfix: new HarmonyMethod(typeof(DiscoveriesFull1127), nameof(PostClearAllMapsAndWorld)));

            Active = true;
            Log.Message("[MPCompat - FULL1127 L1] Discoveries: DISC-1 full compat active (sync select, immediate research unlock, local-only snooze/UI, settings sync, OnReadingTick finalizer)");
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;

        private static bool IsLocalRealPlayer()
        {
            if (!MP.IsInMultiplayer) return true;
            var cur = Faction.OfPlayerSilentFail;
            if (cur == null || TribalsEraStore.IsSpectator(cur, TribalsEraStore.Spectator())) return false;
            try
            {
                var real = mpRealPlayerProp?.GetValue(null) as Faction;
                return real == null || real.loadID == cur.loadID;
            }
            catch { return true; }
        }

        private static bool PreQueuePopupGate()
        {
            if (!MP.IsInMultiplayer) return true;
            if (MP.InInterface && !MP.IsExecutingSyncCommand) return true;
            return IsLocalRealPlayer();
        }

        private static bool PreMarkStartingThings()
        {
            if (MP.IsInMultiplayer && Find.GameInitData == null) return false;
            return true;
        }

        private static Exception FinalizerOnReadingTick(Exception __exception)
        {
            if (fCanStartShouldSkip != null)
                fCanStartShouldSkip.SetValue(null, false);
            return __exception;
        }

        private static void MarkAllUnlockedResearchForDef(Def def, bool recordForLocalUi)
        {
            if (def == null || unlockExtType == null || getUnlockProjects == null || def.modExtensions == null) return;
            List<ResearchProjectDef> newlyUnlocked = null;
            for (int i = 0; i < def.modExtensions.Count; i++)
            {
                var ext = def.modExtensions[i];
                if (!unlockExtType.IsInstanceOfType(ext)) continue;
                if (getUnlockProjects.Invoke(ext, null) is IEnumerable projs)
                {
                    foreach (var obj in projs)
                    {
                        if (!(obj is ResearchProjectDef proj)) continue;
                        bool already = isResearchDiscovered != null && (bool)isResearchDiscovered.Invoke(null, new object[] { proj });
                        if (!already)
                        {
                            markResearchDiscovered?.Invoke(null, new object[] { proj });
                            if (recordForLocalUi)
                            {
                                newlyUnlocked ??= new List<ResearchProjectDef>();
                                if (!newlyUnlocked.Contains(proj)) newlyUnlocked.Add(proj);
                            }
                        }
                    }
                }
            }
            if (newlyUnlocked != null && newlyUnlocked.Count > 0)
            {
                if (!localUiUnlockedResearch.TryGetValue(def, out var list))
                    localUiUnlockedResearch[def] = list = new List<ResearchProjectDef>();
                for (int i = 0; i < newlyUnlocked.Count; i++)
                    if (!list.Contains(newlyUnlocked[i])) list.Add(newlyUnlocked[i]);
            }
        }

        private static void PostTryDiscover(Thing thing)
        {
            if (!MP.IsInMultiplayer || thing == null) return;
            var discoveryThing = getDiscoveryThing != null ? (Thing)getDiscoveryThing.Invoke(null, new object[] { thing }) : thing;
            if (discoveryThing == null || discoveryThing.def == null) return;

            bool recordUi = IsLocalRealPlayer();
            Def targetDef = discoveryThing.def;
            if (discoveryThing is Pawn pawn && pawn.genes?.Xenotype != null)
                targetDef = pawn.genes.Xenotype;

            MarkAllUnlockedResearchForDef(targetDef, recordUi);

            var fac = discoveryThing.Faction;
            if (fac != null && fac.def != null && !fac.IsPlayer
                && (excludeExtType == null || fac.def.modExtensions == null || !fac.def.modExtensions.Any(e => excludeExtType.IsInstanceOfType(e))))
            {
                MarkAllUnlockedResearchForDef(fac.def, recordUi);
            }
        }

        private static bool PreWindowDiscoveryClose(Window __instance, bool doCloseSound)
        {
            if (!MP.IsInMultiplayer) return true;
            // Close window directly via WindowStack.TryRemove (avoiding Window_Discovery.Close recursion, TickManager.Pause(), and sim mutation!).
            Find.WindowStack?.TryRemove(__instance, doCloseSound);

            Def def = fWinDiscDef?.GetValue(__instance) as Def;
            if (def != null && unlockObjType != null && discoveryUnlockCtor != null)
            {
                var listType = typeof(List<>).MakeGenericType(unlockObjType);
                var unlocks = (IList)Activator.CreateInstance(listType);

                if (localUiUnlockedResearch.TryGetValue(def, out var resList))
                {
                    localUiUnlockedResearch.Remove(def);
                    for (int i = 0; i < resList.Count; i++)
                    {
                        bool obs = shouldObscureResearch != null && (bool)shouldObscureResearch.Invoke(null, new object[] { resList[i] });
                        unlocks.Add(discoveryUnlockCtor.Invoke(new object[] { resList[i], obs }));
                    }
                }
                if (fPendingRecipeUnlocks?.GetValue(null) is Dictionary<Def, List<RecipeDef>> pending && pending.TryGetValue(def, out var recs))
                {
                    pending.Remove(def);
                    for (int i = 0; i < recs.Count; i++)
                    {
                        bool obs = shouldObscureRecipe != null && (bool)shouldObscureRecipe.Invoke(null, new object[] { recs[i] });
                        unlocks.Add(discoveryUnlockCtor.Invoke(new object[] { recs[i], obs }));
                    }
                }
                if (unlocks.Count > 0)
                    enqueueUnlocks?.Invoke(null, new object[] { unlocks });
            }

            tryShowNext?.Invoke(null, null);
            return false;
        }

        private static bool PreResetTracker()
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            SyncResetDiscoveries();
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncResetDiscoveries()
        {
            localUiUnlockedResearch.Clear();
            resetTracker?.Invoke(null, null);
        }

        // ---- Settings Sync ----

        internal static DiscSettingsSnapshot CaptureLiveSettings()
        {
            var snap = new DiscSettingsSnapshot();
            var s = fModSettings?.GetValue(null);
            if (s == null) return snap;
            if (fDiscoveryEnabled != null) snap.discoveryEnabled = (bool)fDiscoveryEnabled.GetValue(s);
            if (fExcludeScenario != null) snap.excludeStartingScenario = (bool)fExcludeScenario.GetValue(s);
            if (fExcludeXenos != null) snap.excludeStartingXenotypes = (bool)fExcludeXenos.GetValue(s);
            if (fExcludeAnimals != null) snap.excludeStartingAnimals = (bool)fExcludeAnimals.GetValue(s);
            if (fEnableThings != null) snap.enableDiscoveryForThings = (bool)fEnableThings.GetValue(s);
            if (fEnablePawns != null) snap.enableDiscoveryForPawns = (bool)fEnablePawns.GetValue(s);
            if (fDisableResearchUnlock != null) snap.disableResearchUnlockSystem = (bool)fDisableResearchUnlock.GetValue(s);
            if (fHideRecipes != null) snap.hideRecipesWithUndiscoveredIngredients = (bool)fHideRecipes.GetValue(s);
            if (fSaveToClient != null) snap.saveToClient = (bool)fSaveToClient.GetValue(s);
            return snap;
        }

        internal static void ApplySettingsSnapshot(DiscSettingsSnapshot snap, bool isSessionApply, bool rebuildCaches = true)
        {
            if (snap == null || !Active) return;
            var s = fModSettings?.GetValue(null);
            if (s == null) return;

            if (isSessionApply && localBackup == null)
                localBackup = CaptureLiveSettings();

            fDiscoveryEnabled?.SetValue(s, snap.discoveryEnabled);
            fExcludeScenario?.SetValue(s, snap.excludeStartingScenario);
            fExcludeXenos?.SetValue(s, snap.excludeStartingXenotypes);
            fExcludeAnimals?.SetValue(s, snap.excludeStartingAnimals);
            fEnableThings?.SetValue(s, snap.enableDiscoveryForThings);
            fEnablePawns?.SetValue(s, snap.enableDiscoveryForPawns);
            fDisableResearchUnlock?.SetValue(s, snap.disableResearchUnlockSystem);
            fHideRecipes?.SetValue(s, snap.hideRecipesWithUndiscoveredIngredients);
            // Force saveToClient = false in MP so discoveries live strictly in the shared world save!
            fSaveToClient?.SetValue(s, isSessionApply ? false : snap.saveToClient);

            if (isSessionApply) sessionApplied = true;

            if (rebuildCaches)
            {
                try
                {
                    buildDiscoveryCache?.Invoke(null, null);
                    invalidateNiceBillTab?.Invoke(null, null);
                }
                catch { }
            }
        }

        private static bool SettingsEqual(DiscSettingsSnapshot a, DiscSettingsSnapshot b)
        {
            if (a == null || b == null) return false;
            return a.discoveryEnabled == b.discoveryEnabled
                && a.excludeStartingScenario == b.excludeStartingScenario
                && a.excludeStartingXenotypes == b.excludeStartingXenotypes
                && a.excludeStartingAnimals == b.excludeStartingAnimals
                && a.enableDiscoveryForThings == b.enableDiscoveryForThings
                && a.enableDiscoveryForPawns == b.enableDiscoveryForPawns
                && a.disableResearchUnlockSystem == b.disableResearchUnlockSystem
                && a.hideRecipesWithUndiscoveredIngredients == b.hideRecipesWithUndiscoveredIngredients;
        }

        private static void RestoreLocalSettings()
        {
            if (!sessionApplied || localBackup == null) return;
            var b = localBackup;
            sessionApplied = false;
            localBackup = null;
            ApplySettingsSnapshot(b, isSessionApply: false);
        }

        private static void PreDoSettingsWindow()
        {
            if (!MP.IsInMultiplayer || !sessionApplied || localBackup == null || inSettingsWindow) return;
            inSettingsWindow = true;
            preDrawLocalSnapshot = localBackup;
            ApplySettingsSnapshot(localBackup, isSessionApply: false, rebuildCaches: false);
        }

        private static Exception FinalizerDoSettingsWindow(Exception __exception)
        {
            if (inSettingsWindow)
            {
                inSettingsWindow = false;
                var afterLocal = CaptureLiveSettings();
                bool localChanged = preDrawLocalSnapshot == null
                    || !SettingsEqual(preDrawLocalSnapshot, afterLocal)
                    || preDrawLocalSnapshot.saveToClient != afterLocal.saveToClient;
                preDrawLocalSnapshot = null;
                localBackup = afterLocal;
                var comp = GameComponent_DiscoveriesMp.Instance;
                if (MP.IsInMultiplayer && comp != null && comp.settingsCaptured)
                    ApplySettingsSnapshot(comp.ToSnapshot(), isSessionApply: true, rebuildCaches: localChanged);
            }
            return __exception;
        }

        private static void PostWriteSettings()
        {
            if (!Active || Current.Game == null) return;
            var comp = GameComponent_DiscoveriesMp.Instance;
            if (comp == null) return;

            var localSnap = (MP.IsInMultiplayer && localBackup != null) ? localBackup : CaptureLiveSettings();
            if (!MP.IsInMultiplayer)
            {
                comp.StoreSettings(localSnap);
                return;
            }
            if (!MP.InInterface) return;
            if (comp.settingsCaptured && SettingsEqual(localSnap, comp.ToSnapshot())) return;

            SyncDiscoverySettings(new[]
            {
                localSnap.discoveryEnabled,
                localSnap.excludeStartingScenario,
                localSnap.excludeStartingXenotypes,
                localSnap.excludeStartingAnimals,
                localSnap.enableDiscoveryForThings,
                localSnap.enableDiscoveryForPawns,
                localSnap.disableResearchUnlockSystem,
                localSnap.hideRecipesWithUndiscoveredIngredients
            });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncDiscoverySettings(bool[] flags)
        {
            var comp = GameComponent_DiscoveriesMp.Instance;
            if (comp == null || flags == null || flags.Length < 8) return;
            var snap = new DiscSettingsSnapshot
            {
                discoveryEnabled = flags[0],
                excludeStartingScenario = flags[1],
                excludeStartingXenotypes = flags[2],
                excludeStartingAnimals = flags[3],
                enableDiscoveryForThings = flags[4],
                enableDiscoveryForPawns = flags[5],
                disableResearchUnlockSystem = flags[6],
                hideRecipesWithUndiscoveredIngredients = flags[7],
                saveToClient = false
            };
            comp.ApplySyncedSettings(snap);
        }

        private static void PostClearAllMapsAndWorld()
        {
            localUiUnlockedResearch.Clear();
            RestoreLocalSettings();
            GameComponent_DiscoveriesMp.Instance = null;
        }

        private static bool PreSelectPostfix(object obj)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            if (obj is Thing thing && Find.Selector?.SingleSelectedThing == thing && thing.def != null)
            {
                var discoveryThing = getDiscoveryThing != null ? (Thing)getDiscoveryThing.Invoke(null, new object[] { thing }) : thing;
                if (discoveryThing == null || discoveryThing.def == null) return false;

                bool thingDone = isDiscoveredThing != null
                    && ((bool)isDiscoveredThing.Invoke(null, new object[] { discoveryThing })
                        || (shouldExcludeThing != null && (bool)shouldExcludeThing.Invoke(null, new object[] { discoveryThing })));

                var faction = discoveryThing.Faction;
                var factionDef = faction?.def;
                bool factionDone = faction == null || factionDef == null || faction.IsPlayer
                    || (isDiscoveredFaction != null && (bool)isDiscoveredFaction.Invoke(null, new object[] { factionDef }))
                    || (excludeExtType != null && factionDef.modExtensions != null && factionDef.modExtensions.Any(e => excludeExtType.IsInstanceOfType(e)));

                if (thingDone && factionDone)
                    return false;

                SyncDiscover(thing);
            }
            return false;
        }

        [SyncMethod]
        private static void SyncDiscover(Thing thing)
        {
            if (thing == null) return;
            if ((bool)tryDiscover.Invoke(null, new object[] { thing, false }))
                tryShowNext.Invoke(null, null);
        }
    }

    public class GameComponent_DiscoveriesMp : GameComponent
    {
        public static GameComponent_DiscoveriesMp Instance;

        public bool settingsCaptured;
        private bool discoveryEnabled = true;
        private bool excludeStartingScenario = true;
        private bool excludeStartingXenotypes = true;
        private bool excludeStartingAnimals = true;
        private bool enableDiscoveryForThings = true;
        private bool enableDiscoveryForPawns = true;
        private bool disableResearchUnlockSystem;
        private bool hideRecipesWithUndiscoveredIngredients = true;

        public GameComponent_DiscoveriesMp(Game game)
        {
            Instance = this;
        }

        internal void StoreSettings(DiscoveriesFull1127.DiscSettingsSnapshot snap)
        {
            settingsCaptured = true;
            discoveryEnabled = snap.discoveryEnabled;
            excludeStartingScenario = snap.excludeStartingScenario;
            excludeStartingXenotypes = snap.excludeStartingXenotypes;
            excludeStartingAnimals = snap.excludeStartingAnimals;
            enableDiscoveryForThings = snap.enableDiscoveryForThings;
            enableDiscoveryForPawns = snap.enableDiscoveryForPawns;
            disableResearchUnlockSystem = snap.disableResearchUnlockSystem;
            hideRecipesWithUndiscoveredIngredients = snap.hideRecipesWithUndiscoveredIngredients;
        }

        internal void ApplySyncedSettings(DiscoveriesFull1127.DiscSettingsSnapshot snap)
        {
            StoreSettings(snap);
            if (MP.IsInMultiplayer)
                DiscoveriesFull1127.ApplySettingsSnapshot(snap, isSessionApply: true);
        }

        internal DiscoveriesFull1127.DiscSettingsSnapshot ToSnapshot() => new DiscoveriesFull1127.DiscSettingsSnapshot
        {
            discoveryEnabled = discoveryEnabled,
            excludeStartingScenario = excludeStartingScenario,
            excludeStartingXenotypes = excludeStartingXenotypes,
            excludeStartingAnimals = excludeStartingAnimals,
            enableDiscoveryForThings = enableDiscoveryForThings,
            enableDiscoveryForPawns = enableDiscoveryForPawns,
            disableResearchUnlockSystem = disableResearchUnlockSystem,
            hideRecipesWithUndiscoveredIngredients = hideRecipesWithUndiscoveredIngredients,
            saveToClient = false
        };

        private void InitSession()
        {
            if (!DiscoveriesFull1127.Active) return;
            if (!MP.IsInMultiplayer)
            {
                StoreSettings(DiscoveriesFull1127.CaptureLiveSettings());
                return;
            }
            if (!settingsCaptured && MP.IsHosting)
                StoreSettings(DiscoveriesFull1127.CaptureLiveSettings());
            if (settingsCaptured)
                DiscoveriesFull1127.ApplySettingsSnapshot(ToSnapshot(), isSessionApply: true);
        }

        public override void StartedNewGame() { base.StartedNewGame(); Instance = this; InitSession(); }
        public override void LoadedGame() { base.LoadedGame(); Instance = this; InitSession(); }
        public override void FinalizeInit() { base.FinalizeInit(); Instance = this; InitSession(); }

        public override void ExposeData()
        {
            base.ExposeData();
            Instance = this;
            if (!DiscoveriesFull1127.Active) return;
            Scribe_Values.Look(ref settingsCaptured, "discSettingsCaptured", false, true);
            Scribe_Values.Look(ref discoveryEnabled, "discEnabled", true, true);
            Scribe_Values.Look(ref excludeStartingScenario, "discExclScen", true, true);
            Scribe_Values.Look(ref excludeStartingXenotypes, "discExclXeno", true, true);
            Scribe_Values.Look(ref excludeStartingAnimals, "discExclAnim", true, true);
            Scribe_Values.Look(ref enableDiscoveryForThings, "discEnableThings", true, true);
            Scribe_Values.Look(ref enableDiscoveryForPawns, "discEnablePawns", true, true);
            Scribe_Values.Look(ref disableResearchUnlockSystem, "discDisableUnlock", false, true);
            Scribe_Values.Look(ref hideRecipesWithUndiscoveredIngredients, "discHideRecipes", true, true);
        }
    }

    /// <summary>Keep Converting (linnun.keepconverting). The gizmo actions write comp.convertTarget, add a comp and register the watcher on the
    /// clicking PC only. The actions are replaced with synced static setters taking (guide, target).</summary>
    [MpCompatFor("linnun.keepconverting")]
    public class KeepConvertingFull1127
    {
        private static Type compType, propsType, watcherType;
        private static FieldInfo targetField, ideoField, tickNowField;
        private static MethodInfo registerPawn;
        private static string cancelDesc, setDesc;

        public KeepConvertingFull1127(ModContentPack mod)
        {
            compType = AccessTools.TypeByName("KeepConverting.CompConvertAuto");
            propsType = AccessTools.TypeByName("KeepConverting.CompProperties_ConvertAuto");
            watcherType = AccessTools.TypeByName("KeepConverting.GameComponent_ConvertWatcher");
            targetField = AccessTools.Field(compType, "convertTarget");
            ideoField = AccessTools.Field(compType, "convertIdeo");
            tickNowField = AccessTools.Field(watcherType, "tickNow");
            registerPawn = AccessTools.Method(watcherType, "RegisterPawn");
            if (targetField == null || ideoField == null || tickNowField == null || registerPawn == null) throw new Exception("KeepConverting members not found");
            MP.RegisterSyncMethod(typeof(KeepConvertingFull1127), nameof(SyncSetTarget));
            MP.RegisterSyncMethod(typeof(KeepConvertingFull1127), nameof(SyncCancel));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.GetGizmos)),
                postfix: new HarmonyMethod(typeof(KeepConvertingFull1127), nameof(WrapGizmos)) { priority = Priority.Last });
            Log.Message("[MPCompat - FULL1127 L1] Keep Converting: set and cancel gizmo actions synced");
        }

        private static IEnumerable<Gizmo> WrapGizmos(IEnumerable<Gizmo> __result, Pawn __instance)
        {
            foreach (var g in __result)
            {
                if (MP.IsInMultiplayer && g is Command c)
                {
                    cancelDesc ??= "KC_GizmoKeepConvertingCancelDesc".Translate().ToString();
                    setDesc ??= "KC_GizmoKeepConvertingDesc".Translate().ToString();
                    var pawn = __instance;
                    if (g is Command_Action ca && ca.defaultDesc == cancelDesc)
                        ca.action = () => { SyncCancel(pawn); SoundDefOf.Tick_Low.PlayOneShotOnCamera(); };
                    else if (g is Command_Target ct && ct.defaultDesc == setDesc)
                        ct.action = t => { if (t.Thing is Pawn target) SyncSetTarget(pawn, target); };
                }
                yield return g;
            }
        }

        [SyncMethod]
        private static void SyncSetTarget(Pawn guide, Pawn target)
        {
            if (guide == null || target == null) return;
            var comp = guide.AllComps.FirstOrDefault(x => x.GetType() == compType);
            if (comp == null)
            {
                comp = (ThingComp)Activator.CreateInstance(compType);
                comp.parent = guide;
                comp.Initialize((CompProperties)Activator.CreateInstance(propsType));
                guide.AllComps.Add(comp);
            }
            targetField.SetValue(comp, target);
            ideoField.SetValue(comp, guide.Ideo);
            tickNowField.SetValue(null, true);
            registerPawn.Invoke(Current.Game.components.First(x => x.GetType() == watcherType), new object[] { guide });
        }

        [SyncMethod]
        private static void SyncCancel(Pawn guide)
        {
            var comp = guide?.AllComps.FirstOrDefault(x => x.GetType() == compType);
            if (comp != null) targetField.SetValue(comp, null);
        }
    }

    /// <summary>Naname Floors (oels.nanamefloors). Designator_Build.DesignateSingleCell prefix swaps entDef using the per-client
    /// UI.selectedMask / UI.rotation. The chosen mask name and rotation are sent as one synced call before the designator command
    /// and the UI statics are set from them on every PC while the designator command runs (blended defs are then created in the same
    /// order everywhere). On the issuing PC the mask is hidden while Multiplayer serialises the designator so the plain terrain is sent.</summary>
    [MpCompatFor("oels.nanamefloors")]
    public class NanameFloorsFull1127
    {
        private static object ui;
        private static FieldInfo uiField, maskField, rotField, masksField, entDefField;
        private static string pendingMask;
        private static int pendingRot;
        [ThreadStatic] private static int multiCellDepth;

        public NanameFloorsFull1127(ModContentPack mod)
        {
            var main = AccessTools.TypeByName("NanameFloors.NanameFloors");
            uiField = AccessTools.Field(main, "UI");
            var uiType = AccessTools.TypeByName("NanameFloors.UI_SelectTerrainShape");
            maskField = AccessTools.Field(uiType, "selectedMask");
            rotField = AccessTools.Field(uiType, "rotation");
            masksField = AccessTools.Field(uiType, "terrainMasks");
            entDefField = AccessTools.Field(typeof(Designator_Build), "entDef");
            if (uiField == null || maskField == null || rotField == null || masksField == null || entDefField == null)
                throw new Exception("NanameFloors members not found");
            MP.RegisterSyncMethod(typeof(NanameFloorsFull1127), nameof(SyncPending));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(Designator_Build), "DesignateSingleCell"),
                prefix: new HarmonyMethod(typeof(NanameFloorsFull1127), nameof(PreDesignate)) { priority = Priority.First, before = new[] { "multiplayer" } },
                finalizer: new HarmonyMethod(typeof(NanameFloorsFull1127), nameof(PostDesignate)) { priority = Priority.Last });
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(Designator), nameof(Designator.DesignateMultiCell)),
                prefix: new HarmonyMethod(typeof(NanameFloorsFull1127), nameof(PreDesignateMulti)) { priority = Priority.First, before = new[] { "multiplayer" } },
                finalizer: new HarmonyMethod(typeof(NanameFloorsFull1127), nameof(PostDesignateMulti)) { priority = Priority.Last });
            // Live co-op fix (30 Nov): Multiplayer's priority-801 DesignateSingleCell prefix returns false on the issuing PC,
            // skipping NanameFloors's Prefix (leaving __state == null). NanameFloors's Postfix still ran and executed
            // ___entDef = __state, wiping Designator_Build.entDef to null and trapping OnGUI in an infinite UpdateIcon NRE loop.
            var nanamePostfix = AccessTools.Method("NanameFloors.Patch_Designator_Build_DesignateSingleCell:Postfix");
            if (nanamePostfix != null)
                MpCompat.harmony.Patch(nanamePostfix,
                    prefix: new HarmonyMethod(typeof(NanameFloorsFull1127), nameof(GuardNanamePostfix)));
            Log.Message("[MPCompat - FULL1127 L1] Naname Floors: mask and rotation synced with single and multi-cell designators");
        }

        // Positional __1 = NanameFloors Postfix's `BuildableDef __state` parameter (cannot name it __state in Harmony).
        private static bool GuardNanamePostfix(BuildableDef __1) => __1 != null;

        private struct Saved { public bool active; public bool enteredMulti; public object mask; public Rot4 rot; }

        private static void BeginDesignate(Designator_Build instance, bool skipSyncPending, out Saved state)
        {
            state = default;
            if (!MP.IsInMultiplayer) return;
            ui = uiField.GetValue(null);
            if (ui == null) return;
            state = new Saved { active = true, mask = maskField.GetValue(ui), rot = (Rot4)rotField.GetValue(ui) };
            if (MP.IsExecutingSyncCommand)
            {
                // every PC: the issuer's choice, not the local UI
                var masks = (List<Texture2D>)masksField.GetValue(ui);
                maskField.SetValue(ui, pendingMask == null ? null : masks?.FirstOrDefault(m => m.name == pendingMask));
                rotField.SetValue(ui, new Rot4(pendingRot));
            }
            else
            {
                // issuing PC, before the command is sent
                if (!skipSyncPending)
                {
                    var mask = state.mask as Texture2D;
                    if (mask != null && entDefField.GetValue(instance) is TerrainDef)
                        SyncPending(mask.name, state.rot.AsInt);
                }
                maskField.SetValue(ui, null); // MP serialises the plain terrain def
            }
        }

        private static Exception EndDesignate(Saved state, Exception exception)
        {
            if (state.enteredMulti && multiCellDepth > 0)
                multiCellDepth--;
            if (state.active)
            {
                maskField.SetValue(ui, state.mask);
                rotField.SetValue(ui, state.rot);
                if (MP.IsExecutingSyncCommand && multiCellDepth == 0)
                    pendingMask = null;
            }
            return exception;
        }

        private static void PreDesignate(Designator_Build __instance, out Saved __state)
            => BeginDesignate(__instance, skipSyncPending: multiCellDepth > 0, out __state);

        private static Exception PostDesignate(Saved __state, Exception __exception)
            => EndDesignate(__state, __exception);

        private static void PreDesignateMulti(Designator __instance, IEnumerable<IntVec3> __0, out Saved __state)
        {
            __state = default;
            if (!MP.IsInMultiplayer || !(__instance is Designator_Build buildDes)) return;
            if (!MP.IsExecutingSyncCommand && (__0 == null || (__0 is ICollection<IntVec3> col && col.Count == 0))) return;
            BeginDesignate(buildDes, skipSyncPending: multiCellDepth > 0, out __state);
            if (__state.active)
            {
                __state.enteredMulti = true;
                multiCellDepth++;
            }
        }

        private static Exception PostDesignateMulti(Saved __state, Exception __exception)
            => EndDesignate(__state, __exception);

        [SyncMethod]
        private static void SyncPending(string maskName, int rot)
        {
            pendingMask = maskName;
            pendingRot = rot;
        }
    }

    /// <summary>I Will Be Back (hailuan.iwbb). IncidentWork_ComeBack keeps a static candidates list (never cleared, not saved) and rolls Rand.Chance
    /// in CanFireNowSub, so a PC that joined later or restarted rolls differently. The list is emptied before every CanFireNow and after every
    /// TryExecuteWorker so the choice depends on game state and the synced RNG only.</summary>
    [MpCompatFor("hailuan.iwbb")]
    public class IwbbFull1127
    {
        private static FieldInfo candidates;

        public IwbbFull1127(ModContentPack mod)
        {
            var type = AccessTools.TypeByName("ComeBackColony.IncidentWork_ComeBack");
            candidates = AccessTools.Field(type, "candidates");
            if (candidates == null) throw new Exception("candidates not found");
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, "CanFireNowSub"), prefix: new HarmonyMethod(typeof(IwbbFull1127), nameof(ClearList)));
            MpCompat.harmony.Patch(AccessTools.DeclaredMethod(type, "TryExecuteWorker"), finalizer: new HarmonyMethod(typeof(IwbbFull1127), nameof(ClearAfter)));
            Log.Message("[MPCompat - FULL1127 L1] I Will Be Back: static candidates list cleared per call registered");
        }

        private static void ClearList() { (candidates.GetValue(null) as IList)?.Clear(); }
        private static Exception ClearAfter(Exception __exception) { ClearList(); return __exception; }
    }
}
