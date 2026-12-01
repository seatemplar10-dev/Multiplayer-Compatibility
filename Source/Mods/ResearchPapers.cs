using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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
    /// Research Papers (ChaoticEnrico.ResearchPapers, 3492739424) full multifaction &amp; MP determinism compat (RP-1).
    /// </summary>
    [MpCompatFor("ChaoticEnrico.ResearchPapers")]
    public class ResearchPapersCompat
    {
        private const string LogPrefix = "[MPCompat - ResearchPapers] ";

        internal static bool Active;

        private static Type gcType, compType, modType, settingsType, utilType, thingDefOfType;
        private static Type finishPatchType, vpePatchType;

        private static FieldInfo fPapers, fProjects, fIgnored;
        private static FieldInfo fCompProjects;
        private static FieldInfo fModSettings, fInGameInitNewGame, fResearchPaperDef;
        private static FieldInfo fSpawnMissing, fLetterLost, fMessageLost, fMinTech, fRetainPct, fExcluded;

        private static MethodInfo mUpdateProjects, mUpdateResearchProgress, mIgnoreProject, mCreatePaper;
        private static MethodInfo mIgnoreTribal, mIgnoreGravtech, mIgnoreEmergence, mIgnoreCommission, mIgnoreMissing;
        private static MethodInfo mPosNearBench, mPosNearCenter;
        private static MethodInfo mIsAlwaysExcluded, mIsBelowMinTech, mIsExcluded;
        private static MethodInfo mFinishShouldSkip;

        internal sealed class RpSettingsSnapshot
        {
            public bool spawnMissingPapers = true;
            public bool letterForLostResearch = true;
            public bool messageForLostResearch;
            public TechLevel minTechLevelForPapers;
            public int lostResearchRetainPercent = 75;
            public readonly List<string> excludedResearches = new List<string>();
        }

        private static RpSettingsSnapshot localSettingsBackup;
        private static bool sessionSettingsApplied;
        [ThreadStatic] private static bool inSettingsWindow;
        [ThreadStatic] private static bool inRpSwap;

        public ResearchPapersCompat(ModContentPack mod)
        {
            gcType = AccessTools.TypeByName("ResearchPapers.ResearchPapersGameComponent");
            compType = AccessTools.TypeByName("ResearchPapers.CompResearchPaper");
            modType = AccessTools.TypeByName("ResearchPapers.ResearchPapersMod");
            settingsType = AccessTools.TypeByName("ResearchPapers.ResearchPapersSettings");
            utilType = AccessTools.TypeByName("ResearchPapers.Utilities");
            thingDefOfType = AccessTools.TypeByName("ResearchPapers.ThingDefOf");
            finishPatchType = AccessTools.TypeByName("ResearchPapers.Harmony_ResearchManager_FinishProject");
            vpePatchType = AccessTools.TypeByName("ResearchPapers.Harmony_VPE_ReverseEngineer");

            if (gcType == null || compType == null || modType == null || settingsType == null)
            {
                Log.Error(LogPrefix + "core types not found, compat inactive");
                return;
            }

            fPapers = AccessTools.Field(gcType, "papers");
            fProjects = AccessTools.Field(gcType, "projects");
            fIgnored = AccessTools.Field(gcType, "ignored");
            fCompProjects = AccessTools.Field(compType, "projects");
            fModSettings = AccessTools.Field(modType, "settings");
            fInGameInitNewGame = utilType == null ? null : AccessTools.Field(utilType, "InGameInitNewGame");
            fResearchPaperDef = thingDefOfType == null ? null : AccessTools.Field(thingDefOfType, "ResearchPaper");

            fSpawnMissing = AccessTools.Field(settingsType, "spawnMissingPapers");
            fLetterLost = AccessTools.Field(settingsType, "letterForLostResearch");
            fMessageLost = AccessTools.Field(settingsType, "messageForLostResearch");
            fMinTech = AccessTools.Field(settingsType, "minTechLevelForPapers");
            fRetainPct = AccessTools.Field(settingsType, "lostResearchRetainPercent");
            fExcluded = AccessTools.Field(settingsType, "excludedResearches");

            mUpdateProjects = AccessTools.DeclaredMethod(gcType, "UpdateProjects");
            mUpdateResearchProgress = AccessTools.DeclaredMethod(gcType, "UpdateResearchProgress");
            mIgnoreProject = AccessTools.DeclaredMethod(gcType, "IgnoreProject");
            mCreatePaper = AccessTools.DeclaredMethod(gcType, "CreatePaper");
            mIgnoreTribal = AccessTools.DeclaredMethod(gcType, "IgnoreTribalProjects");
            mIgnoreGravtech = AccessTools.DeclaredMethod(gcType, "IgnoreGravtechProjects");
            mIgnoreEmergence = AccessTools.DeclaredMethod(gcType, "IgnoreEmergenceProjects");
            mIgnoreCommission = AccessTools.DeclaredMethod(gcType, "IgnoreCommissionProjects");
            mIgnoreMissing = AccessTools.DeclaredMethod(gcType, "IgnoreMissingPapers");
            mPosNearBench = AccessTools.DeclaredMethod(gcType, "PositionNearResearchBench");
            mPosNearCenter = AccessTools.DeclaredMethod(gcType, "PositionNearCenter");

            if (utilType != null)
            {
                mIsAlwaysExcluded = AccessTools.DeclaredMethod(utilType, "IsAlwaysExcluded");
                mIsBelowMinTech = AccessTools.DeclaredMethod(utilType, "IsBelowMinTechLevel");
                mIsExcluded = AccessTools.DeclaredMethod(utilType, "IsExcluded");
            }
            if (finishPatchType != null)
                mFinishShouldSkip = AccessTools.DeclaredMethod(finishPatchType, "ShouldSkip");

            var h = MpCompat.harmony;

            MP.RegisterSyncMethod(typeof(ResearchPapersCompat), nameof(SyncSettings));

            // 1) FactionContext swap hooks for per-faction (papers, projects, ignored).
            var push = AccessTools.DeclaredMethod("Multiplayer.Client.FactionContext:Push");
            var pop = AccessTools.DeclaredMethod("Multiplayer.Client.FactionContext:Pop");
            var change = AccessTools.DeclaredMethod("Multiplayer.Client.MultiplayerGame:ChangeRealPlayerFaction", new[] { typeof(Faction), typeof(bool) });
            if (push != null) h.Patch(push, postfix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PostFactionPush)));
            if (pop != null) h.Patch(pop, postfix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PostFactionPop)));
            if (change != null) h.Patch(change, postfix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PostFactionChange)));

            // 2) ResearchPapersGameComponent hooks: FinalizeInit, CleanUpPapers, AddPaper, RemovePaper, UpdateResearchProgress, ResetGrowingZones, DeleteBills, ResetPapers.
            var finInit = AccessTools.DeclaredMethod(gcType, "FinalizeInit");
            if (finInit != null)
                h.Patch(finInit, prefix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PreFinalizeInit)));

            var cleanUp = AccessTools.DeclaredMethod(gcType, "CleanUpPapers");
            if (cleanUp != null)
                h.Patch(cleanUp, prefix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PreCleanUpPapers)));

            var addPaper = AccessTools.DeclaredMethod(gcType, "AddPaper");
            if (addPaper != null)
                h.Patch(addPaper, prefix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PreAddPaper)));

            var remPaper = AccessTools.DeclaredMethod(gcType, "RemovePaper");
            if (remPaper != null)
                h.Patch(remPaper, prefix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PreRemovePaper)));

            if (mUpdateResearchProgress != null)
                h.Patch(mUpdateResearchProgress, prefix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PreUpdateResearchProgress)));

            var resetZones = AccessTools.DeclaredMethod(gcType, "ResetGrowingZones");
            if (resetZones != null)
                h.Patch(resetZones, prefix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PreResetGrowingZones)));

            var delBills = AccessTools.DeclaredMethod(gcType, "DeleteBills");
            if (delBills != null)
                h.Patch(delBills, prefix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PreDeleteBills)));

            var resetPapers = AccessTools.DeclaredMethod(gcType, "ResetPapers");
            if (resetPapers != null)
                h.Patch(resetPapers,
                    prefix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PreResetPapers)),
                    postfix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PostResetPapers)));

            // 3) CompResearchPaper hooks: ignore trader/loot papers in Initialize; own-faction routing in PostDestroy & PrePreTraded; track spawned papers on player maps.
            var compInit = AccessTools.DeclaredMethod(compType, "Initialize");
            if (compInit != null)
                h.Patch(compInit, prefix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PreCompInitialize)));

            var compDestroy = AccessTools.DeclaredMethod(compType, "PostDestroy");
            if (compDestroy != null)
                h.Patch(compDestroy, prefix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PreCompPostDestroy)));

            var compTraded = AccessTools.DeclaredMethod(compType, "PrePreTraded");
            if (compTraded != null)
                h.Patch(compTraded, prefix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PreCompPrePreTraded)));

            var spawnSetup = AccessTools.DeclaredMethod(typeof(ThingWithComps), nameof(ThingWithComps.SpawnSetup));
            if (spawnSetup != null)
                h.Patch(spawnSetup, postfix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PostThingSpawnSetup)));

            // 4) Harmony_ResearchManager_FinishProject & Harmony_VPE_ReverseEngineer Spectator/map guards.
            if (finishPatchType != null)
            {
                var fpPre = AccessTools.DeclaredMethod(finishPatchType, "Prefix");
                if (fpPre != null)
                    h.Patch(fpPre, prefix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PreFinishProjectPatch)));
            }
            if (vpePatchType != null)
            {
                var vpePost = AccessTools.DeclaredMethod(vpePatchType, "Postfix");
                if (vpePost != null)
                    h.Patch(vpePost, prefix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PreVpeReverseEngineerPostfix)));
            }

            // 5) FactionCreator.InitNewGame -> set Utilities.InGameInitNewGame = true so new factions don't spam papers when spawnMissingPapers == false.
            var newFacInit = AccessTools.DeclaredMethod("Multiplayer.Client.Factions.FactionCreator:InitNewGame")
                          ?? AccessTools.DeclaredMethod("Multiplayer.Client.FactionCreator:InitNewGame");
            if (newFacInit != null)
                h.Patch(newFacInit,
                    prefix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PreFactionCreatorInit)),
                    finalizer: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(FinalizerFactionCreatorInit)));

            // 6) Host-sync ResearchPapersSettings.
            var doWin = AccessTools.DeclaredMethod(modType, "DoSettingsWindowContents");
            if (doWin != null)
                h.Patch(doWin,
                    prefix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PreDoSettingsWindow)),
                    finalizer: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(FinalizerDoSettingsWindow)));

            h.Patch(AccessTools.DeclaredMethod(typeof(Mod), nameof(Mod.WriteSettings)),
                postfix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PostWriteSettings)));

            var clearAll = AccessTools.Method(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
            if (clearAll != null)
                h.Patch(clearAll, postfix: new HarmonyMethod(typeof(ResearchPapersCompat), nameof(PostClearAllMapsAndWorld)));

            Active = true;
            Log.Message(LogPrefix + "Per-faction paper tracking, caravan-safe cleanup, scoped zone/bill reset, deterministic FinalizeInit, and settings sync installed.");
        }

        // ---- Faction & Ownership Helpers ----

        internal static bool IsRealPlayer(Faction f)
            => f != null && f.IsPlayer && !TribalsEraStore.IsSpectator(f, TribalsEraStore.Spectator());

        private static GameComponent GetModComp() => Current.Game?.GetComponent(gcType);

        internal static ThingDef GetPaperDef() => fResearchPaperDef?.GetValue(null) as ThingDef;

        private static Map ResolveOwnHomeMap(Faction f)
        {
            if (!IsRealPlayer(f) || Find.Maps == null) return null;
            Map best = null;
            for (int i = 0; i < Find.Maps.Count; i++)
            {
                var m = Find.Maps[i];
                if (m != null && m.IsPlayerHome && m.ParentFaction == f && (best == null || m.uniqueID < best.uniqueID))
                    best = m;
            }
            if (best != null) return best;
            for (int i = 0; i < Find.Maps.Count; i++)
            {
                var m = Find.Maps[i];
                if (m != null && m.ParentFaction == f && (best == null || m.uniqueID < best.uniqueID))
                    best = m;
            }
            return best;
        }

        internal static Faction ResolvePaperOwner(Book paper, Map fallbackMap = null)
        {
            if (paper == null) return null;
            if (paper.MapHeld != null && IsRealPlayer(paper.MapHeld.ParentFaction))
                return paper.MapHeld.ParentFaction;

            IThingHolder cur = paper.ParentHolder;
            int guard = 0;
            while (cur != null && guard++ < 16)
            {
                if (cur is Pawn_InventoryTracker inv && IsRealPlayer(inv.pawn?.Faction)) return inv.pawn.Faction;
                if (cur is Pawn_CarryTracker carry && IsRealPlayer(carry.pawn?.Faction)) return carry.pawn.Faction;
                if (cur is Pawn p && IsRealPlayer(p.Faction)) return p.Faction;
                if (cur is Caravan c && IsRealPlayer(c.Faction)) return c.Faction;
                if (cur is Map m && IsRealPlayer(m.ParentFaction)) return m.ParentFaction;
                if (cur is Thing t)
                {
                    if (IsRealPlayer(t.Faction)) return t.Faction;
                    if (t.MapHeld != null && IsRealPlayer(t.MapHeld.ParentFaction)) return t.MapHeld.ParentFaction;
                }
                cur = cur.ParentHolder;
            }

            if (fallbackMap != null && IsRealPlayer(fallbackMap.ParentFaction))
                return fallbackMap.ParentFaction;
            return null;
        }

        private static bool IsPaperStillHeldByFaction(Book paper, Faction owner)
        {
            if (paper == null || paper.Destroyed || paper.Discarded || !IsRealPlayer(owner)) return false;
            var resolved = ResolvePaperOwner(paper);
            return resolved != null && resolved.loadID == owner.loadID;
        }

        // ---- FactionContext Swap ----

        private static void PostFactionPush(Faction __result)
        {
            if (__result != null && Scribe.mode == LoadSaveMode.Inactive && MP.IsInMultiplayer)
                GameComponent_ResearchPapersMp.Instance?.SwapToFaction(Faction.OfPlayerSilentFail);
        }

        private static void PostFactionPop(Faction __result)
        {
            if (__result != null && Scribe.mode == LoadSaveMode.Inactive && MP.IsInMultiplayer)
                GameComponent_ResearchPapersMp.Instance?.SwapToFaction(Faction.OfPlayerSilentFail);
        }

        private static void PostFactionChange()
        {
            if (Scribe.mode == LoadSaveMode.Inactive && MP.IsInMultiplayer)
                GameComponent_ResearchPapersMp.Instance?.SwapToFaction(Faction.OfPlayerSilentFail);
        }

        // ---- Deterministic Per-Faction FinalizeInit & Caravan-Safe CleanUp ----

        private static void ReconcileWorldPapers(GameComponent_ResearchPapersMp mpComp)
        {
            var paperDef = GetPaperDef();
            if (paperDef == null || mpComp == null) return;

            var found = new List<(Book book, Faction owner)>();
            var seen = new HashSet<int>();

            void TryRegister(Thing t)
            {
                if (t is Book b && b.def == paperDef && !b.Destroyed && !b.Discarded && seen.Add(b.thingIDNumber))
                {
                    var owner = ResolvePaperOwner(b);
                    if (IsRealPlayer(owner)) found.Add((b, owner));
                }
            }

            // 1) Spawned/stored papers on player maps (sorted by map.uniqueID).
            if (Find.Maps != null)
            {
                var maps = Find.Maps.Where(m => m != null && IsRealPlayer(m.ParentFaction)).OrderBy(m => m.uniqueID).ToList();
                for (int i = 0; i < maps.Count; i++)
                {
                    var m = maps[i];
                    var spawned = m.listerThings?.ThingsOfDef(paperDef);
                    if (spawned != null)
                    {
                        for (int j = 0; j < spawned.Count; j++) TryRegister(spawned[j]);
                    }
                    // Also check shelves/bookcases/pawn inventories on the map.
                    var holders = new List<IThingHolder>();
                    m.GetChildHolders(holders);
                    ScanHoldersRecursive(holders, paperDef, TryRegister, 0);
                }
            }

            // 2) Player caravans on world map.
            if (Find.WorldObjects?.Caravans != null)
            {
                var caravans = Find.WorldObjects.Caravans.Where(c => c != null && IsRealPlayer(c.Faction)).OrderBy(c => c.ID).ToList();
                for (int i = 0; i < caravans.Count; i++)
                {
                    var things = CaravanInventoryUtility.AllInventoryItems(caravans[i]);
                    for (int j = 0; j < things.Count; j++) TryRegister(things[j]);
                }
            }

            found.Sort((a, b) => a.book.thingIDNumber.CompareTo(b.book.thingIDNumber));
            for (int i = 0; i < found.Count; i++)
            {
                var rec = mpComp.GetOrCreate(found[i].owner.loadID);
                if (!rec.papers.Contains(found[i].book))
                    rec.papers.Add(found[i].book);
            }
        }

        private static void ScanHoldersRecursive(List<IThingHolder> holders, ThingDef paperDef, Action<Thing> visitor, int depth)
        {
            if (holders == null || depth > 6) return;
            for (int i = 0; i < holders.Count; i++)
            {
                var h = holders[i];
                if (h == null) continue;
                var held = h.GetDirectlyHeldThings();
                if (held != null)
                {
                    for (int j = 0; j < held.Count; j++)
                    {
                        var t = held[j];
                        if (t != null && t.def == paperDef) visitor(t);
                    }
                }
                var sub = new List<IThingHolder>();
                h.GetChildHolders(sub);
                if (sub.Count > 0) ScanHoldersRecursive(sub, paperDef, visitor, depth + 1);
            }
        }

        private static bool PreFinalizeInit(object __instance)
        {
            if (!MP.IsInMultiplayer) return true;
            var mpComp = GameComponent_ResearchPapersMp.Instance;
            if (mpComp == null || Find.FactionManager == null) return false;

            // Ensure host settings are synced BEFORE SpawnMissingPapers inspects them.
            mpComp.EnsureSettingsSynced();
            ReconcileWorldPapers(mpComp);

            var factions = Find.FactionManager.AllFactionsListForReading
                .Where(IsRealPlayer)
                .OrderBy(f => f.loadID)
                .ToList();

            var orderedDefs = DefDatabase<ResearchProjectDef>.AllDefsListForReading
                .OrderBy(d => d.defName, StringComparer.Ordinal)
                .ToList();

            var settings = fModSettings?.GetValue(null);
            bool spawnMissing = settings != null && fSpawnMissing != null && (bool)fSpawnMissing.GetValue(settings);

            for (int i = 0; i < factions.Count; i++)
            {
                var f = factions[i];
                FullCust3.Push(null, f);
                try
                {
                    TribalsEraStore.Ensure();
                    mpComp.SwapToFaction(f);

                    CleanUpLivePapersFor(f, __instance);
                    mIgnoreTribal?.Invoke(__instance, null);
                    mIgnoreGravtech?.Invoke(__instance, null);
                    mIgnoreEmergence?.Invoke(__instance, null);
                    mIgnoreCommission?.Invoke(__instance, null);

                    if (spawnMissing)
                    {
                        var homeMap = ResolveOwnHomeMap(f);
                        if (homeMap != null)
                        {
                            var projects = fProjects.GetValue(__instance) as HashSet<ResearchProjectDef>;
                            var missing = new List<ResearchProjectDef>();
                            for (int d = 0; d < orderedDefs.Count; d++)
                            {
                                var proj = orderedDefs[d];
                                if (!proj.IsFinished) continue;
                                if (projects != null && projects.Contains(proj)) continue;
                                if (mIsAlwaysExcluded != null && (bool)mIsAlwaysExcluded.Invoke(null, new object[] { proj })) continue;
                                if (mIsBelowMinTech != null && (bool)mIsBelowMinTech.Invoke(null, new object[] { proj })) continue;
                                if (mIsExcluded != null && (bool)mIsExcluded.Invoke(null, new object[] { proj })) continue;
                                missing.Add(proj);
                            }
                            if (missing.Count > 0)
                            {
                                var benchPos = mPosNearBench?.Invoke(null, new object[] { homeMap }) as IntVec3?;
                                var centerPos = benchPos ?? (mPosNearCenter?.Invoke(null, new object[] { homeMap }) as IntVec3?);
                                IntVec3 spawnPos = centerPos ?? homeMap.Center;
                                for (int m = 0; m < missing.Count; m++)
                                    mCreatePaper?.Invoke(__instance, new object[] { null, missing[m], homeMap, spawnPos });
                            }
                        }
                    }

                    mIgnoreMissing?.Invoke(__instance, null);
                    mpComp.FlushActiveFaction();
                }
                finally
                {
                    FullCust3.Pop(null);
                }
            }
            return false;
        }

        private static void CleanUpLivePapersFor(Faction owner, object modComp)
        {
            if (modComp == null || !(fPapers.GetValue(modComp) is HashSet<Book> papers)) return;
            var snapshot = papers.ToList();
            for (int i = 0; i < snapshot.Count; i++)
            {
                var b = snapshot[i];
                if (!IsPaperStillHeldByFaction(b, owner))
                    papers.Remove(b);
            }
            mUpdateProjects?.Invoke(modComp, null);
        }

        private static bool PreCleanUpPapers(object __instance)
        {
            if (!MP.IsInMultiplayer) return true;
            var f = Faction.OfPlayerSilentFail;
            if (!IsRealPlayer(f)) return false;
            CleanUpLivePapersFor(f, __instance);
            return false;
        }

        // ---- CompResearchPaper & Add/Remove/Progress Ownership Routing ----

        private static bool PreCompInitialize()
        {
            // Do not register unspawned / trader / enemy loot papers at ThingComp.Initialize time in MP.
            return !MP.IsInMultiplayer;
        }

        private static void PostThingSpawnSetup(ThingWithComps __instance, Map map, bool respawningAfterLoad)
        {
            if (!MP.IsInMultiplayer || respawningAfterLoad || __instance == null || map == null) return;
            var paperDef = GetPaperDef();
            if (paperDef == null || __instance.def != paperDef || !(__instance is Book book)) return;
            if (!IsRealPlayer(map.ParentFaction)) return;

            var mpComp = GameComponent_ResearchPapersMp.Instance;
            var modComp = GetModComp();
            if (mpComp == null || modComp == null) return;

            var owner = map.ParentFaction;
            var rec = mpComp.GetOrCreate(owner.loadID);
            if (rec.papers.Contains(book)) return;

            bool pushed = Faction.OfPlayerSilentFail != owner;
            if (pushed) FullCust3.Push(map, owner);
            try
            {
                TribalsEraStore.Ensure();
                mpComp.SwapToFaction(owner);
                (fPapers.GetValue(modComp) as HashSet<Book>)?.Add(book);
                mUpdateProjects?.Invoke(modComp, null);
                if (Scribe.mode == LoadSaveMode.Inactive && Current.ProgramState == ProgramState.Playing)
                    mUpdateResearchProgress?.Invoke(modComp, null);
                mpComp.FlushActiveFaction();
            }
            finally
            {
                if (pushed) FullCust3.Pop(map);
            }
        }

        private static bool PreCompPostDestroy(ThingComp __instance, DestroyMode mode, Map previousMap)
        {
            if (!MP.IsInMultiplayer) return true;
            if (!(__instance?.parent is Book book)) return false;
            var mpComp = GameComponent_ResearchPapersMp.Instance;
            var modComp = GetModComp();
            if (mpComp == null || modComp == null) return false;

            // Find every faction that tracked this paper (normally 0 or 1).
            var affectedIds = mpComp.FindFactionIdsContaining(book);
            var fallbackOwner = ResolvePaperOwner(book, previousMap);
            if (affectedIds.Count == 0 && IsRealPlayer(fallbackOwner))
                affectedIds.Add(fallbackOwner.loadID);
            affectedIds.Sort();

            for (int i = 0; i < affectedIds.Count; i++)
            {
                var f = Find.FactionManager?.AllFactionsListForReading.FirstOrDefault(x => x != null && x.loadID == affectedIds[i]);
                if (!IsRealPlayer(f)) continue;
                bool pushed = Faction.OfPlayerSilentFail != f;
                if (pushed) FullCust3.Push(previousMap, f);
                try
                {
                    TribalsEraStore.Ensure();
                    mpComp.SwapToFaction(f);
                    (fPapers.GetValue(modComp) as HashSet<Book>)?.Remove(book);
                    mUpdateProjects?.Invoke(modComp, null);
                    mUpdateResearchProgress?.Invoke(modComp, null);
                    mpComp.FlushActiveFaction();
                }
                finally
                {
                    if (pushed) FullCust3.Pop(previousMap);
                }
            }
            return false;
        }

        private static bool PreCompPrePreTraded(ThingComp __instance, TradeAction action, Pawn playerNegotiator, ITrader trader)
        {
            if (!MP.IsInMultiplayer) return true;
            if (!(__instance?.parent is Book book)) return false;
            var owner = playerNegotiator?.Faction;
            if (!IsRealPlayer(owner)) owner = Faction.OfPlayerSilentFail;
            if (!IsRealPlayer(owner)) return false;

            var mpComp = GameComponent_ResearchPapersMp.Instance;
            var modComp = GetModComp();
            if (mpComp == null || modComp == null) return false;

            bool pushed = Faction.OfPlayerSilentFail != owner;
            if (pushed) FullCust3.Push(playerNegotiator?.Map, owner);
            try
            {
                TribalsEraStore.Ensure();
                mpComp.SwapToFaction(owner);
                var papers = fPapers.GetValue(modComp) as HashSet<Book>;
                if (action == TradeAction.PlayerBuys)
                {
                    papers?.Add(book);
                    mUpdateProjects?.Invoke(modComp, null);
                    mUpdateResearchProgress?.Invoke(modComp, null);
                }
                else if (action == TradeAction.PlayerSells)
                {
                    papers?.Remove(book);
                    mUpdateProjects?.Invoke(modComp, null);
                    mUpdateResearchProgress?.Invoke(modComp, null);
                }
                mpComp.FlushActiveFaction();
            }
            finally
            {
                if (pushed) FullCust3.Pop(playerNegotiator?.Map);
            }
            return false;
        }

        private static bool PreAddPaper(object __instance, Book paper, bool updateResearchProgress)
        {
            if (!MP.IsInMultiplayer) return true;
            if (paper == null) return false;
            var owner = ResolvePaperOwner(paper) ?? Faction.OfPlayerSilentFail;
            if (!IsRealPlayer(owner)) return false;
            var mpComp = GameComponent_ResearchPapersMp.Instance;
            mpComp?.EnsureActiveFaction(owner);
            return true;
        }

        private static bool PreRemovePaper(object __instance, Book paper)
        {
            if (!MP.IsInMultiplayer) return true;
            if (paper == null) return false;
            var owner = ResolvePaperOwner(paper) ?? Faction.OfPlayerSilentFail;
            if (!IsRealPlayer(owner)) return false;
            var mpComp = GameComponent_ResearchPapersMp.Instance;
            mpComp?.EnsureActiveFaction(owner);
            return true;
        }

        private static bool PreUpdateResearchProgress()
        {
            if (!MP.IsInMultiplayer) return true;
            var f = Faction.OfPlayerSilentFail;
            if (!IsRealPlayer(f)) return false;
            GameComponent_ResearchPapersMp.Instance?.EnsureActiveFaction(f);
            return true;
        }

        private static bool PreResetPapers()
        {
            if (!MP.IsInMultiplayer) return true;
            var f = Faction.OfPlayerSilentFail;
            if (!IsRealPlayer(f)) return false;
            GameComponent_ResearchPapersMp.Instance?.EnsureActiveFaction(f);
            return true;
        }

        private static void PostResetPapers()
        {
            if (MP.IsInMultiplayer)
                GameComponent_ResearchPapersMp.Instance?.FlushActiveFaction();
        }

        // ---- Scoped ResetGrowingZones & DeleteBills ----

        private static bool PreResetGrowingZones()
        {
            if (!MP.IsInMultiplayer) return true;
            var activeFaction = Faction.OfPlayerSilentFail;
            if (!IsRealPlayer(activeFaction)) return false;

            var maps = Current.Game?.Maps;
            if (maps == null) return false;
            for (int m = 0; m < maps.Count; m++)
            {
                var map = maps[m];
                if (map == null || !map.IsPlayerHome || map.ParentFaction != activeFaction) continue;
                var zones = map.zoneManager?.AllZones;
                if (zones == null) continue;
                for (int z = 0; z < zones.Count; z++)
                {
                    if (!(zones[z] is Zone_Growing grow)) continue;
                    var plantDef = grow.PlantDefToGrow;
                    var prereqs = plantDef?.plant?.sowResearchPrerequisites;
                    if (prereqs == null || prereqs.Count == 0) continue;
                    for (int p = 0; p < prereqs.Count; p++)
                    {
                        if (!prereqs[p].IsFinished)
                        {
                            grow.SetPlantDefToGrow(null);
                            break;
                        }
                    }
                }
            }
            return false;
        }

        private static bool BillBelongsToFaction(Bill bill, Faction faction)
        {
            var giver = bill?.billStack?.billGiver;
            if (giver == null) return false;
            if (giver is Thing t)
            {
                if (t.Faction != null) return t.Faction == faction;
                if (t.Map != null) return t.Map.ParentFaction == faction;
            }
            if (giver.Map != null) return giver.Map.ParentFaction == faction;
            return false;
        }

        private static bool PreDeleteBills()
        {
            if (!MP.IsInMultiplayer) return true;
            var activeFaction = Faction.OfPlayerSilentFail;
            if (!IsRealPlayer(activeFaction)) return false;

            var bills = BillUtility.GlobalBills().ToList();
            for (int i = 0; i < bills.Count; i++)
            {
                var bill = bills[i];
                if (!BillBelongsToFaction(bill, activeFaction)) continue;
                var recipe = bill?.recipe;
                if (recipe == null) continue;
                bool missing = recipe.researchPrerequisite != null && !recipe.researchPrerequisite.IsFinished;
                if (!missing && recipe.researchPrerequisites != null)
                {
                    for (int j = 0; j < recipe.researchPrerequisites.Count; j++)
                    {
                        if (!recipe.researchPrerequisites[j].IsFinished) { missing = true; break; }
                    }
                }
                if (missing)
                    bill.billStack.Delete(bill);
            }
            return false;
        }

        // ---- FinishProject & VPE ReverseEngineer Guards ----

        private static bool PreFinishProjectPatch(ResearchProjectDef proj, Pawn researcher)
        {
            if (!MP.IsInMultiplayer) return true;
            var activeFaction = Faction.OfPlayerSilentFail;
            if (!IsRealPlayer(activeFaction)) return false;

            var modComp = GetModComp();
            var mpComp = GameComponent_ResearchPapersMp.Instance;
            if (modComp == null || mpComp == null || proj == null) return false;

            mpComp.EnsureActiveFaction(activeFaction);
            if (mFinishShouldSkip != null && (bool)mFinishShouldSkip.Invoke(null, new object[] { proj }))
            {
                mIgnoreProject?.Invoke(modComp, new object[] { proj });
                mpComp.FlushActiveFaction();
                return false;
            }

            Map map = (researcher?.Map != null && researcher.Map.ParentFaction == activeFaction)
                ? researcher.Map
                : ResolveOwnHomeMap(activeFaction);
            if (map == null) return false;

            IntVec3 pos;
            if (researcher != null && researcher.Map == map)
                pos = researcher.Position;
            else
            {
                var benchPos = mPosNearBench?.Invoke(null, new object[] { map }) as IntVec3?;
                var centerPos = benchPos ?? (mPosNearCenter?.Invoke(null, new object[] { map }) as IntVec3?);
                pos = centerPos ?? map.Center;
            }

            mCreatePaper?.Invoke(modComp, new object[] { researcher, proj, map, pos });
            mpComp.FlushActiveFaction();
            return false;
        }

        private static bool PreVpeReverseEngineerPostfix(object __0, HashSet<string> __1)
        {
            if (!MP.IsInMultiplayer) return true;
            var modComp = GetModComp();
            var mpComp = GameComponent_ResearchPapersMp.Instance;
            if (modComp == null || mpComp == null || __1 == null) return false;

            Pawn pawn = __0 != null ? Traverse.Create(__0).Field("pawn").GetValue<Pawn>() : null;
            Faction owner = IsRealPlayer(pawn?.Faction) ? pawn.Faction : Faction.OfPlayerSilentFail;
            if (!IsRealPlayer(owner)) return false;

            Map map = (pawn?.Map != null && pawn.Map.ParentFaction == owner)
                ? pawn.Map
                : ResolveOwnHomeMap(owner);
            if (map == null) return false;

            bool pushed = Faction.OfPlayerSilentFail != owner;
            if (pushed) FullCust3.Push(map, owner);
            try
            {
                TribalsEraStore.Ensure();
                mpComp.SwapToFaction(owner);

                IntVec3 pos;
                if (pawn != null && pawn.Map == map)
                    pos = pawn.Position;
                else
                {
                    var benchPos = mPosNearBench?.Invoke(null, new object[] { map }) as IntVec3?;
                    var centerPos = benchPos ?? (mPosNearCenter?.Invoke(null, new object[] { map }) as IntVec3?);
                    pos = centerPos ?? map.Center;
                }

                var ordered = DefDatabase<ResearchProjectDef>.AllDefsListForReading
                    .OrderBy(d => d.defName, StringComparer.Ordinal)
                    .ToList();
                for (int i = 0; i < ordered.Count; i++)
                {
                    var proj = ordered[i];
                    if (!proj.IsFinished || __1.Contains(proj.defName)) continue;
                    bool below = mIsBelowMinTech != null && (bool)mIsBelowMinTech.Invoke(null, new object[] { proj });
                    bool excl = mIsExcluded != null && (bool)mIsExcluded.Invoke(null, new object[] { proj });
                    if (below || excl)
                        mIgnoreProject?.Invoke(modComp, new object[] { proj });
                    else
                        mCreatePaper?.Invoke(modComp, new object[] { pawn, proj, map, pos });
                }
                mpComp.FlushActiveFaction();
            }
            finally
            {
                if (pushed) FullCust3.Pop(map);
            }
            return false;
        }

        private static void PreFactionCreatorInit(ref bool __state)
        {
            __state = fInGameInitNewGame != null && (bool)fInGameInitNewGame.GetValue(null);
            if (MP.IsInMultiplayer) fInGameInitNewGame?.SetValue(null, true);
        }

        private static Exception FinalizerFactionCreatorInit(bool __state, Exception __exception)
        {
            if (MP.IsInMultiplayer) fInGameInitNewGame?.SetValue(null, __state);
            return __exception;
        }

        // ---- Settings Sync ----

        internal static RpSettingsSnapshot CaptureLiveSettings()
        {
            var snap = new RpSettingsSnapshot();
            var s = fModSettings?.GetValue(null);
            if (s == null) return snap;
            if (fSpawnMissing != null) snap.spawnMissingPapers = (bool)fSpawnMissing.GetValue(s);
            if (fLetterLost != null) snap.letterForLostResearch = (bool)fLetterLost.GetValue(s);
            if (fMessageLost != null) snap.messageForLostResearch = (bool)fMessageLost.GetValue(s);
            if (fMinTech != null) snap.minTechLevelForPapers = (TechLevel)fMinTech.GetValue(s);
            if (fRetainPct != null) snap.lostResearchRetainPercent = (int)fRetainPct.GetValue(s);
            if (fExcluded?.GetValue(s) is HashSet<string> ex)
                snap.excludedResearches.AddRange(ex.OrderBy(x => x, StringComparer.Ordinal));
            return snap;
        }

        internal static void ApplySettingsSnapshot(RpSettingsSnapshot snap, bool isSessionApply)
        {
            if (snap == null || !Active) return;
            var s = fModSettings?.GetValue(null);
            if (s == null) return;

            if (isSessionApply && localSettingsBackup == null)
                localSettingsBackup = CaptureLiveSettings();

            fSpawnMissing?.SetValue(s, snap.spawnMissingPapers);
            fLetterLost?.SetValue(s, snap.letterForLostResearch);
            fMessageLost?.SetValue(s, snap.messageForLostResearch);
            fMinTech?.SetValue(s, snap.minTechLevelForPapers);
            fRetainPct?.SetValue(s, snap.lostResearchRetainPercent);
            if (fExcluded != null)
            {
                var set = fExcluded.GetValue(s) as HashSet<string> ?? new HashSet<string>();
                set.Clear();
                for (int i = 0; i < snap.excludedResearches.Count; i++)
                    if (!snap.excludedResearches[i].NullOrEmpty()) set.Add(snap.excludedResearches[i]);
                fExcluded.SetValue(s, set);
            }
            if (isSessionApply) sessionSettingsApplied = true;
        }

        private static bool SettingsEqual(RpSettingsSnapshot a, RpSettingsSnapshot b)
        {
            if (a == null || b == null) return false;
            if (a.spawnMissingPapers != b.spawnMissingPapers
                || a.letterForLostResearch != b.letterForLostResearch
                || a.messageForLostResearch != b.messageForLostResearch
                || a.minTechLevelForPapers != b.minTechLevelForPapers
                || a.lostResearchRetainPercent != b.lostResearchRetainPercent
                || a.excludedResearches.Count != b.excludedResearches.Count)
                return false;
            for (int i = 0; i < a.excludedResearches.Count; i++)
                if (!string.Equals(a.excludedResearches[i], b.excludedResearches[i], StringComparison.Ordinal)) return false;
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
            if (!MP.IsInMultiplayer || !sessionSettingsApplied || localSettingsBackup == null || inSettingsWindow) return;
            inSettingsWindow = true;
            ApplySettingsSnapshot(localSettingsBackup, isSessionApply: false);
        }

        private static Exception FinalizerDoSettingsWindow(Exception __exception)
        {
            if (inSettingsWindow)
            {
                inSettingsWindow = false;
                localSettingsBackup = CaptureLiveSettings();
                var mpComp = GameComponent_ResearchPapersMp.Instance;
                if (MP.IsInMultiplayer && mpComp != null && mpComp.settingsCaptured)
                    ApplySettingsSnapshot(mpComp.ToSettingsSnapshot(), isSessionApply: true);
            }
            return __exception;
        }

        private static void PostWriteSettings(Mod __instance)
        {
            if (!Active || Current.Game == null || __instance == null || __instance.GetType() != modType) return;
            var mpComp = GameComponent_ResearchPapersMp.Instance;
            if (mpComp == null) return;

            var localSnap = (MP.IsInMultiplayer && localSettingsBackup != null) ? localSettingsBackup : CaptureLiveSettings();
            if (!MP.IsInMultiplayer)
            {
                mpComp.StoreSettings(localSnap);
                return;
            }
            if (!MP.InInterface) return;
            if (mpComp.settingsCaptured && SettingsEqual(localSnap, mpComp.ToSettingsSnapshot())) return;

            SyncSettings(
                new[] { localSnap.spawnMissingPapers, localSnap.letterForLostResearch, localSnap.messageForLostResearch },
                (int)localSnap.minTechLevelForPapers,
                localSnap.lostResearchRetainPercent,
                localSnap.excludedResearches.ToArray());
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void SyncSettings(bool[] flags, int minTechInt, int retainPct, string[] excluded)
        {
            var mpComp = GameComponent_ResearchPapersMp.Instance;
            if (mpComp == null || flags == null || flags.Length < 3) return;
            var snap = new RpSettingsSnapshot
            {
                spawnMissingPapers = flags[0],
                letterForLostResearch = flags[1],
                messageForLostResearch = flags[2],
                minTechLevelForPapers = (TechLevel)minTechInt,
                lostResearchRetainPercent = retainPct
            };
            if (excluded != null)
            {
                for (int i = 0; i < excluded.Length; i++)
                    if (!excluded[i].NullOrEmpty()) snap.excludedResearches.Add(excluded[i]);
            }
            mpComp.ApplySyncedSettings(snap);
        }

        // ---- Live Comp <-> Record Helpers ----

        internal static void SnapshotLiveComp(RpFactionRecord rec)
        {
            if (rec == null || !Active) return;
            var comp = GetModComp();
            if (comp == null) return;
            rec.papers.Clear();
            if (fPapers.GetValue(comp) is HashSet<Book> ps)
            {
                foreach (var b in ps.Where(x => x != null && !x.Destroyed).OrderBy(x => x.thingIDNumber))
                    rec.papers.Add(b);
            }
            rec.ignored.Clear();
            if (fIgnored.GetValue(comp) is HashSet<ResearchProjectDef> ig)
            {
                foreach (var d in ig.Where(x => x != null).OrderBy(x => x.defName, StringComparer.Ordinal))
                    rec.ignored.Add(d);
            }
        }

        internal static void LoadLiveComp(RpFactionRecord rec)
        {
            if (!Active) return;
            var comp = GetModComp();
            if (comp == null) return;

            var ps = fPapers.GetValue(comp) as HashSet<Book>;
            if (ps == null) { ps = new HashSet<Book>(); fPapers.SetValue(comp, ps); }
            ps.Clear();
            if (rec?.papers != null)
            {
                for (int i = 0; i < rec.papers.Count; i++)
                    if (rec.papers[i] != null && !rec.papers[i].Destroyed) ps.Add(rec.papers[i]);
            }

            var ig = fIgnored.GetValue(comp) as HashSet<ResearchProjectDef>;
            if (ig == null) { ig = new HashSet<ResearchProjectDef>(); fIgnored.SetValue(comp, ig); }
            ig.Clear();
            if (rec?.ignored != null)
            {
                for (int i = 0; i < rec.ignored.Count; i++)
                    if (rec.ignored[i] != null) ig.Add(rec.ignored[i]);
            }

            mUpdateProjects?.Invoke(comp, null);
        }

        internal static bool InSwap
        {
            get => inRpSwap;
            set => inRpSwap = value;
        }

        private static void PostClearAllMapsAndWorld()
        {
            inRpSwap = false;
            RestoreLocalSettings();
            GameComponent_ResearchPapersMp.Instance = null;
        }
    }

    public sealed class RpFactionRecord : IExposable
    {
        public List<Book> papers = new List<Book>();
        public List<ResearchProjectDef> ignored = new List<ResearchProjectDef>();

        public void ExposeData()
        {
            Scribe_Collections.Look(ref papers, "papers", LookMode.Reference);
            Scribe_Collections.Look(ref ignored, "ignored", LookMode.Def);
            papers ??= new List<Book>();
            ignored ??= new List<ResearchProjectDef>();
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                papers.RemoveAll(b => b == null || b.Destroyed || b.Discarded);
                ignored.RemoveAll(d => d == null);
            }
        }
    }

    public class GameComponent_ResearchPapersMp : GameComponent
    {
        public static GameComponent_ResearchPapersMp Instance;

        private SortedDictionary<int, RpFactionRecord> records = new SortedDictionary<int, RpFactionRecord>();
        private int activeFactionId = -1;

        public bool settingsCaptured;
        private bool spawnMissingPapers = true;
        private bool letterForLostResearch = true;
        private bool messageForLostResearch;
        private TechLevel minTechLevelForPapers;
        private int lostResearchRetainPercent = 75;
        private List<string> excludedResearches = new List<string>();

        public GameComponent_ResearchPapersMp(Game game)
        {
            Instance = this;
        }

        internal void StoreSettings(ResearchPapersCompat.RpSettingsSnapshot snap)
        {
            settingsCaptured = true;
            spawnMissingPapers = snap.spawnMissingPapers;
            letterForLostResearch = snap.letterForLostResearch;
            messageForLostResearch = snap.messageForLostResearch;
            minTechLevelForPapers = snap.minTechLevelForPapers;
            lostResearchRetainPercent = snap.lostResearchRetainPercent;
            excludedResearches = new List<string>(snap.excludedResearches);
        }

        internal void ApplySyncedSettings(ResearchPapersCompat.RpSettingsSnapshot snap)
        {
            StoreSettings(snap);
            if (MP.IsInMultiplayer)
                ResearchPapersCompat.ApplySettingsSnapshot(snap, isSessionApply: true);
        }

        internal ResearchPapersCompat.RpSettingsSnapshot ToSettingsSnapshot()
        {
            var s = new ResearchPapersCompat.RpSettingsSnapshot
            {
                spawnMissingPapers = spawnMissingPapers,
                letterForLostResearch = letterForLostResearch,
                messageForLostResearch = messageForLostResearch,
                minTechLevelForPapers = minTechLevelForPapers,
                lostResearchRetainPercent = lostResearchRetainPercent
            };
            if (excludedResearches != null) s.excludedResearches.AddRange(excludedResearches);
            return s;
        }

        internal void EnsureSettingsSynced()
        {
            if (!ResearchPapersCompat.Active) return;
            if (!MP.IsInMultiplayer)
            {
                StoreSettings(ResearchPapersCompat.CaptureLiveSettings());
                return;
            }
            if (!settingsCaptured && MP.IsHosting)
                StoreSettings(ResearchPapersCompat.CaptureLiveSettings());
            if (settingsCaptured)
                ResearchPapersCompat.ApplySettingsSnapshot(ToSettingsSnapshot(), isSessionApply: true);
        }

        internal RpFactionRecord GetOrCreate(int factionId)
        {
            if (!records.TryGetValue(factionId, out var r) || r == null)
            {
                r = new RpFactionRecord();
                records[factionId] = r;
            }
            return r;
        }

        internal List<int> FindFactionIdsContaining(Book book)
        {
            FlushActiveFaction();
            var res = new List<int>();
            if (book == null) return res;
            foreach (var kv in records)
            {
                if (kv.Value != null && kv.Value.papers.Contains(book))
                    res.Add(kv.Key);
            }
            return res;
        }

        internal void FlushActiveFaction()
        {
            if (!ResearchPapersCompat.Active || !MP.IsInMultiplayer || activeFactionId < 0) return;
            if (TribalsEraStore.IsSpectatorId(activeFactionId, TribalsEraStore.Spectator())) return;
            ResearchPapersCompat.SnapshotLiveComp(GetOrCreate(activeFactionId));
        }

        internal void EnsureActiveFaction(Faction f)
        {
            if (!ResearchPapersCompat.Active || !MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Inactive) return;
            if (!ResearchPapersCompat.IsRealPlayer(f)) return;
            if (activeFactionId != f.loadID)
                SwapToFaction(f);
        }

        internal void SwapToFaction(Faction newFaction)
        {
            if (!ResearchPapersCompat.Active || !MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Inactive) return;
            if (ResearchPapersCompat.InSwap) return;
            ResearchPapersCompat.InSwap = true;
            try
            {
                if (activeFactionId >= 0 && !TribalsEraStore.IsSpectatorId(activeFactionId, TribalsEraStore.Spectator()))
                    ResearchPapersCompat.SnapshotLiveComp(GetOrCreate(activeFactionId));

                if (!ResearchPapersCompat.IsRealPlayer(newFaction))
                {
                    activeFactionId = -1;
                    ResearchPapersCompat.LoadLiveComp(null);
                    return;
                }

                activeFactionId = newFaction.loadID;
                ResearchPapersCompat.LoadLiveComp(GetOrCreate(activeFactionId));
            }
            finally
            {
                ResearchPapersCompat.InSwap = false;
            }
        }

        private void StripSpectator()
        {
            var spec = TribalsEraStore.Spectator();
            var bad = records.Keys.Where(id => TribalsEraStore.IsSpectatorId(id, spec)).ToList();
            for (int i = 0; i < bad.Count; i++) records.Remove(bad[i]);
            if (activeFactionId >= 0 && TribalsEraStore.IsSpectatorId(activeFactionId, spec))
                activeFactionId = -1;
        }

        public override void StartedNewGame() { base.StartedNewGame(); Instance = this; EnsureSettingsSynced(); activeFactionId = -1; SwapToFaction(Faction.OfPlayerSilentFail); }
        public override void LoadedGame() { base.LoadedGame(); Instance = this; EnsureSettingsSynced(); StripSpectator(); activeFactionId = -1; SwapToFaction(Faction.OfPlayerSilentFail); }
        public override void FinalizeInit() { base.FinalizeInit(); Instance = this; EnsureSettingsSynced(); StripSpectator(); activeFactionId = -1; SwapToFaction(Faction.OfPlayerSilentFail); }

        public override void ExposeData()
        {
            base.ExposeData();
            Instance = this;
            if (!ResearchPapersCompat.Active) return;

            if (Scribe.mode == LoadSaveMode.Saving)
            {
                FlushActiveFaction();
                StripSpectator();
            }

            Scribe_Values.Look(ref settingsCaptured, "rpSettingsCaptured", false, true);
            Scribe_Values.Look(ref spawnMissingPapers, "rpSpawnMissingPapers", true, true);
            Scribe_Values.Look(ref letterForLostResearch, "rpLetterForLostResearch", true, true);
            Scribe_Values.Look(ref messageForLostResearch, "rpMessageForLostResearch", false, true);
            Scribe_Values.Look(ref minTechLevelForPapers, "rpMinTechLevel", TechLevel.Undefined, true);
            Scribe_Values.Look(ref lostResearchRetainPercent, "rpLostRetainPct", 75, true);
            Scribe_Collections.Look(ref excludedResearches, "rpExcludedResearches", LookMode.Value);
            excludedResearches ??= new List<string>();

            List<int> ids = null;
            List<RpFactionRecord> vals = null;
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                var spec = TribalsEraStore.Spectator();
                ids = new List<int>(records.Count);
                vals = new List<RpFactionRecord>(records.Count);
                foreach (var kv in records)
                {
                    if (TribalsEraStore.IsSpectatorId(kv.Key, spec)) continue;
                    ids.Add(kv.Key);
                    vals.Add(kv.Value);
                }
            }
            Scribe_Collections.Look(ref ids, "rpFactionIds", LookMode.Value);
            Scribe_Collections.Look(ref vals, "rpFactionRecords", LookMode.Deep);

            if (Scribe.mode == LoadSaveMode.LoadingVars || Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (ids != null && vals != null)
                {
                    var spec = TribalsEraStore.Spectator();
                    var rebuilt = new SortedDictionary<int, RpFactionRecord>();
                    int n = Math.Min(ids.Count, vals.Count);
                    for (int i = 0; i < n; i++)
                    {
                        if (vals[i] != null && !TribalsEraStore.IsSpectatorId(ids[i], spec))
                            rebuilt[ids[i]] = vals[i];
                    }
                    records = rebuilt;
                }
                records ??= new SortedDictionary<int, RpFactionRecord>();
            }
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                activeFactionId = -1;
                StripSpectator();
            }
        }
    }
}
