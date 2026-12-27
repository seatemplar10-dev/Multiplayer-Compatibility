using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>RimDark 40k - Framework (Core40k) by Phonicmas</summary>
    /// <remarks>
    /// Determinism only: every site below builds a <c>new System.Random()</c> (time seeded, different on every machine) and
    /// lets it decide simulation state. Written against Core40k.dll from the folder 1.7 falls back to
    /// (<c>S:/Rimworld MP shiz/lab/game/Mods/RimDark 40k - Framework/1.6/Assemblies/Core40k.dll</c>, 253,952 bytes, compiled for
    /// .NET Framework 4.8 (TargetFrameworkAttribute read from the dll bytes) - so no Random.Shared, NextSingle, NextInt64 or NextBytes(Span)
    /// exist for it to call, and Sample() is protected; an IL listing of the whole dll (ilspycmd -il) references only System.Random::.ctor (7),
    /// ::Next (7) and ::NextDouble (2), which is all <see cref="PatchingUtilities.RandRedirector"/> overrides). Sweep evidence (waylith/_lanes/clrsem/sweep_il, TOP.md):
    /// <list type="bullet">
    /// <item>Core40k.DamageWorker_WarpFlame::Apply (0x06000361) - <c>int num = new Random().Next(1, 3);</c> extra hits per damage, then Rand.Chance fire attach.</item>
    /// <item>Core40k.DamageWorker_Holy::Apply (0x06000106) - one Random for hit count and ignite chance (<c>random.Next(0, 100) &lt; modExtension.chanceToIgnite</c>).</item>
    /// <item>Core40k.Gene_AddRandomGeneAndOrTraitByWeight::SelectGeneToGive (0x0600012E) and ::SelectTraitToGive - chance roll
    /// <c>new Random().Next(0, 100) &gt; GeneDefMod.chanceToGrantGene</c> in Gene.PostMake (Chapter / Primarch genes), then a pick from
    /// WeightedSelection&lt;T&gt;, which owns its own <c>new Random()</c> (0x0600035D, see <see cref="RimDark40kRng"/>). The chosen gene/trait is saved in the gene.</item>
    /// <item>Core40k.Gene_ChanceToAddEachGene::SelectGeneToGive (0x06000139) and Core40k.GenderDistributionPatch::Postfix (0x06000351,
    /// Harmony postfix of PawnGenerator.GenerateGenes) - DORMANT in the lab list (no def uses them) but cheap to fix; the gender one would
    /// re-roll the gender of every generated pawn that carries a DefModExtension_GenderDistribution gene.</item>
    /// </list>
    /// Fix: the <c>newobj System.Random::.ctor</c> in each method becomes <see cref="PatchingUtilities.RandRedirector"/>
    /// (<see cref="PatchingUtilities.PatchSystemRand(MethodBase, bool)"/>), so the roll comes from Verse.Rand, which MP seeds per synced
    /// context. The damage workers run in the synced simulation and are patched without push/pop; the gene and pawn-generation sites
    /// can also be reached from UI code (gene previews, pawn generation for dialogs) and are patched WITH Rand.PushState/PopState, so
    /// a draw made on one client only cannot move the shared state. Callers of WeightedSelection also get its <c>rand</c> field redirected.
    /// 16 Oct (r25): the 1.7 Workshop build (Core40k 1.2.112, <c>1.7/Assemblies/Core40k.dll</c> 678,400 bytes, .NET 10) has NO System.Random any more - an IL
    /// listing of the whole dll has 0 <c>System.Random::.ctor</c>/<c>Next</c>/<c>NextDouble</c> (the 1.6 build above: 7/7/2), every site above calls Verse.Rand and
    /// WeightedSelection&lt;T&gt; (now <c>Rand.Range</c> in PickIndex, no <c>rand</c> field) has been rewritten. So <see cref="RimDark40kRng.PatchSite"/> only installs the
    /// System.Random transpiler on methods that still have the constructor and <see cref="RimDark40kRng.PatchWeightedSelectionCaller"/> only when the field exists;
    /// the sites that were patched with push/pop keep that wrapper either way. Both builds work; the module logs how many sites it replaced / found already deterministic.
    /// Status: [unverified] - compiled only, not run in game yet; the transpilers log a warning when a method has nothing to replace.
    /// Everything is MP-agnostic and harmless outside a session (Rand is just the normal game RNG there).
    /// </remarks>
    [MpCompatFor("phonicmas.rimdark.frameworkcore")]
    public class RimDark40kFramework
    {
        private const string LogPrefix = "[MPCompat - RimDark 40k Framework] ";

        private static FieldInfo rankSweepIndexF;
        private static FieldInfo rankSweepPawnsF;
        private static MethodInfo rankCheckPawnM;
        private static PropertyInfo core40kModSettingsP;
        private static FieldInfo notifyOnRankEligibilityF;

        // Wave 3A FC-1: GeneVariantAvailabilityNotifier
        private static FieldInfo geneSweepIndexF;
        private static FieldInfo geneSweepPawnsF;
        private static MethodInfo geneCheckPawnM;
        private static FieldInfo notifyOnGeneVariantF;

        // Wave 3A FC-3: Gizmo_AmmoChanger
        private static Type ammoChangerCompType;
        private static FieldInfo fGizmoMergedComps;
        private static FieldInfo fChangeAmmoJobDef;
        private static PropertyInfo pAmmoCurProj;
        private static PropertyInfo pAmmoPawn;
        private static PropertyInfo pAmmoWeapon;
        private static MethodInfo mAmmoSetNextProj;

        // Wave 3A FC-4: GameComponent_RankInfo.EnsureHeldRankCounts UI dirty-flag restore
        private static FieldInfo fHeldRankCountsDirty;

        private sealed class FactionCountCache
        {
            public int Tick = -1;
            public readonly Dictionary<int, int> ByFaction = new Dictionary<int, int>(4);
        }
        private static readonly ConditionalWeakTable<object, FactionCountCache> colonistCountCaches = new ConditionalWeakTable<object, FactionCountCache>();

        public RimDark40kFramework(ModContentPack mod)
        {
            RimDark40kRng.RunSteps(LogPrefix,
                ("WarpFlame damage", () => PatchSystemRand("Core40k.DamageWorker_WarpFlame", "Apply", false)),
                ("Holy damage", () => PatchSystemRand("Core40k.DamageWorker_Holy", "Apply", false)),
                ("Random gene / trait by weight", PatchRandomGeneAndTrait),
                ("Chance to add each gene (dormant)", () => PatchSystemRand("Core40k.Gene_ChanceToAddEachGene", "SelectGeneToGive", true)),
                ("Gender distribution (dormant)", () => PatchSystemRand("Core40k.GenderDistributionPatch", "Postfix", true)),
                ("RankEligibilityNotifier multifaction & reset", PatchRankEligibilityNotifier),
                ("GameComponent_RankInfo per-faction colonist count cache (J1-05)", PatchRankInfoColonistCache),
                ("Wave3A FC-1 GeneVariantAvailabilityNotifier deterministic slice & reset", PatchGeneVariantNotifier),
                ("Wave3A FC-3 Gizmo_AmmoChanger.OrderAmmoChange sync", PatchAmmoChangerGizmo),
                ("Wave3A FC-4 GameComponent_RankInfo.EnsureHeldRankCounts UI dirty restore", PatchRankInfoUiDirtyGuard));
        }

        private static void PatchRankInfoColonistCache()
        {
            var rankInfoT = AccessTools.TypeByName("Core40k.GameComponent_RankInfo");
            var mGetCount = rankInfoT == null ? null : AccessTools.DeclaredMethod(rankInfoT, "GetColonistForCounting", Type.EmptyTypes);
            var mRecount = rankInfoT == null ? null : AccessTools.DeclaredMethod(rankInfoT, "RecountRankLimits", Type.EmptyTypes);
            if (mGetCount == null) return;

            MpCompat.harmony.Patch(mGetCount, prefix: new HarmonyMethod(typeof(RimDark40kFramework), nameof(PreGetColonistForCounting)) { priority = Priority.First });
            if (mRecount != null)
                MpCompat.harmony.Patch(mRecount, postfix: new HarmonyMethod(typeof(RimDark40kFramework), nameof(PostRecountRankLimits)));
            Log.Message(LogPrefix + "GameComponent_RankInfo.GetColonistForCounting keyed by (TicksGame, faction.loadID) in MP (J1-05).");
        }

        private static void PostRecountRankLimits(object __instance)
        {
            if (__instance != null && colonistCountCaches.TryGetValue(__instance, out var cache))
            {
                cache.Tick = -1;
                cache.ByFaction.Clear();
            }
        }

        private static bool PreGetColonistForCounting(object __instance, ref int __result)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return true;

            TickManager tm = Find.TickManager;
            bool canCache = tm != null && !tm.Paused;
            int ticks = tm?.TicksGame ?? -1;
            int facId = Faction.OfPlayer?.loadID ?? -1;

            var cache = colonistCountCaches.GetOrCreateValue(__instance);
            if (canCache)
            {
                if (cache.Tick != ticks)
                {
                    cache.Tick = ticks;
                    cache.ByFaction.Clear();
                }
                else if (cache.ByFaction.TryGetValue(facId, out int cached))
                {
                    __result = cached;
                    return false;
                }
            }

            int num = 0;
            List<Map> maps = Find.Maps;
            if (maps != null)
            {
                for (int i = 0; i < maps.Count; i++)
                    num += maps[i].mapPawns.ColonistCount;
            }
            List<Caravan> caravans = Find.WorldObjects?.Caravans;
            if (caravans != null)
            {
                for (int j = 0; j < caravans.Count; j++)
                {
                    Caravan caravan = caravans[j];
                    if (caravan == null || !caravan.IsPlayerControlled)
                        continue;
                    List<Pawn> pawns = caravan.PawnsListForReading;
                    for (int k = 0; k < pawns.Count; k++)
                    {
                        Faction faction = pawns[k]?.Faction;
                        if (faction != null && faction.IsPlayer)
                            num++;
                    }
                }
            }

            if (canCache)
                cache.ByFaction[facId] = num;
            __result = num;
            return false;
        }

        private static void PatchRankEligibilityNotifier()
        {
            var notifierT = AccessTools.TypeByName("Core40k.RankEligibilityNotifier");
            if (notifierT == null) return;
            rankCheckPawnM = AccessTools.DeclaredMethod(notifierT, "CheckPawn", new[] { typeof(Pawn), typeof(bool) });
            if (rankCheckPawnM != null)
            {
                MpCompat.harmony.Patch(rankCheckPawnM,
                    prefix: new HarmonyMethod(typeof(RimDark40kFramework), nameof(PreCheckPawn)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(RimDark40kFramework), nameof(FinCheckPawn)));
            }
            rankSweepIndexF = AccessTools.DeclaredField(notifierT, "sweepIndex");
            rankSweepPawnsF = AccessTools.DeclaredField(notifierT, "sweepPawns");

            var utilsT = AccessTools.TypeByName("Core40k.Core40kUtils");
            core40kModSettingsP = utilsT == null ? null : AccessTools.Property(utilsT, "ModSettings");
            notifyOnRankEligibilityF = core40kModSettingsP?.PropertyType == null
                ? null
                : AccessTools.Field(core40kModSettingsP.PropertyType, "notifyOnRankEligibility");

            var tickM = AccessTools.DeclaredMethod(notifierT, "Tick", Type.EmptyTypes);
            var seedM = AccessTools.DeclaredMethod(notifierT, "SeedBaseline", Type.EmptyTypes);
            if (tickM != null && rankCheckPawnM != null && rankSweepIndexF != null && rankSweepPawnsF != null)
            {
                MpCompat.harmony.Patch(tickM, prefix: new HarmonyMethod(typeof(RimDark40kFramework), nameof(PreNotifierTick)) { priority = Priority.First });
            }
            if (seedM != null && rankCheckPawnM != null)
            {
                MpCompat.harmony.Patch(seedM, prefix: new HarmonyMethod(typeof(RimDark40kFramework), nameof(PreNotifierSeedBaseline)) { priority = Priority.First });
            }

            Track2SMF.RegisterReset(() =>
            {
                try
                {
                    rankSweepIndexF?.SetValue(null, 0);
                    (rankSweepPawnsF?.GetValue(null) as IList)?.Clear();
                }
                catch { }
            });
            Log.Message(LogPrefix + "RankEligibilityNotifier: Multifaction Tick/SeedBaseline + CheckPawn faction context + /joinpoint cursor reset active (HIGH-2).");
        }

        private static List<Pawn> CollectAllRealPlayerColonists(bool excludeCryptosleep)
        {
            var result = new List<Pawn>();
            var all = PawnsFinder.AllMapsCaravansAndTravellingTransporters_Alive;
            if (all == null) return result;
            for (int i = 0; i < all.Count; i++)
            {
                Pawn p = all[i];
                if (p == null || p.Dead || p.Destroyed || p.Faction == null || !p.Faction.IsPlayer || FullCust3.IsSpectator(p.Faction))
                    continue;
                // Multifaction-safe IsFreeColonist check (cannot call p.IsFreeColonist under Spectator Faction.OfPlayer!)
                if (p.RaceProps == null || !p.RaceProps.Humanlike || p.HostFaction != null || p.IsSlave || p.IsSubhuman)
                    continue;
                if (excludeCryptosleep && p.InCryptosleep)
                    continue;
                result.Add(p);
            }
            result.Sort((a, b) => a.thingIDNumber.CompareTo(b.thingIDNumber));
            return result;
        }

        private static bool ShouldAnnounceRankEligibility()
        {
            try
            {
                object settings = core40kModSettingsP?.GetValue(null);
                if (settings != null && notifyOnRankEligibilityF != null)
                    return (bool)notifyOnRankEligibilityF.GetValue(settings);
            }
            catch { }
            return true;
        }

        private static bool PreNotifierTick()
        {
            if (!MP.IsInMultiplayer)
                return true;
            if (Find.TickManager == null || Find.TickManager.TicksGame % 50 != 0)
                return false;

            // Deterministic absolute slice (TicksGame / 50) % 25 so mid-session /joinpoint clients stay 100% aligned with Host!
            int slice = (Find.TickManager.TicksGame / 50) % 25;
            var pawns = CollectAllRealPlayerColonists(excludeCryptosleep: true);
            if (pawns.Count == 0)
                return false;

            int perSlice = (pawns.Count + 25 - 1) / 25;
            int start = slice * perSlice;
            if (start >= pawns.Count)
                return false;
            int end = Math.Min(start + perSlice, pawns.Count);

            // Always run CheckPawn deterministically on every peer so announcedEligibleRanks stays identical across PCs;
            // only gate the local toast message on local ModSettings.notifyOnRankEligibility.
            bool announce = ShouldAnnounceRankEligibility();
            for (int i = start; i < end; i++)
            {
                Pawn p = pawns[i];
                if (p != null && !p.Dead && !p.Destroyed)
                    rankCheckPawnM.Invoke(null, new object[] { p, announce });
            }
            return false;
        }

        private static bool PreNotifierSeedBaseline()
        {
            if (!MP.IsInMultiplayer)
                return true;
            var pawns = CollectAllRealPlayerColonists(excludeCryptosleep: false);
            for (int i = 0; i < pawns.Count; i++)
                rankCheckPawnM.Invoke(null, new object[] { pawns[i], false });
            return false;
        }

        private static void PreCheckPawn(Pawn pawn, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || pawn?.Faction == null || !pawn.Faction.IsPlayer)
                return;
            if (FullCust3.IsSpectator(pawn.Faction))
                return;
            FullCust3.Push(null, pawn.Faction);
            __state = true;
        }

        private static void FinCheckPawn(bool __state)
        {
            if (__state)
                FullCust3.Pop(null);
        }

        private static void PatchSystemRand(string typeName, string methodName, bool pushPop)
            => RimDark40kRng.PatchSite(LogPrefix, RimDark40kRng.FindMethod(LogPrefix, typeName, methodName), pushPop);

        private static void PatchRandomGeneAndTrait()
        {
            const string typeName = "Core40k.Gene_AddRandomGeneAndOrTraitByWeight";

            // Both methods build a WeightedSelection<T> locally; in the 1.6 builds each also has `new Random().Next(0, 100)` for the chance roll
            // and WeightedSelection owns a System.Random. Core40k 1.2.112+ (1.7 Workshop build) uses Rand for both, see RimDark40kRng.
            foreach (var name in new[] { "SelectGeneToGive", "SelectTraitToGive" })
            {
                var method = RimDark40kRng.FindMethod(LogPrefix, typeName, name);
                RimDark40kRng.PatchSite(LogPrefix, method, true);
                RimDark40kRng.PatchWeightedSelectionCaller(LogPrefix, method);
            }
        }

        // ---- Wave 3A FC-1: GeneVariantAvailabilityNotifier ----
        private static void PatchGeneVariantNotifier()
        {
            var notifierT = AccessTools.TypeByName("Core40k.GeneVariantAvailabilityNotifier");
            if (notifierT == null) return;
            geneCheckPawnM = AccessTools.DeclaredMethod(notifierT, "CheckPawn", new[] { typeof(Pawn), typeof(bool) });
            if (geneCheckPawnM != null)
            {
                MpCompat.harmony.Patch(geneCheckPawnM,
                    prefix: new HarmonyMethod(typeof(RimDark40kFramework), nameof(PreCheckPawn)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(RimDark40kFramework), nameof(FinCheckPawn)));
            }
            geneSweepIndexF = AccessTools.DeclaredField(notifierT, "sweepIndex");
            geneSweepPawnsF = AccessTools.DeclaredField(notifierT, "sweepPawns");

            if (core40kModSettingsP == null)
            {
                var utilsT = AccessTools.TypeByName("Core40k.Core40kUtils");
                core40kModSettingsP = utilsT == null ? null : AccessTools.Property(utilsT, "ModSettings");
            }
            notifyOnGeneVariantF = core40kModSettingsP?.PropertyType == null
                ? null
                : AccessTools.Field(core40kModSettingsP.PropertyType, "notifyOnGeneVariantAvailability");

            var tickM = AccessTools.DeclaredMethod(notifierT, "Tick", Type.EmptyTypes);
            var seedM = AccessTools.DeclaredMethod(notifierT, "SeedBaseline", Type.EmptyTypes);
            if (tickM != null && geneCheckPawnM != null)
                MpCompat.harmony.Patch(tickM, prefix: new HarmonyMethod(typeof(RimDark40kFramework), nameof(PreGeneNotifierTick)) { priority = Priority.First });
            if (seedM != null && geneCheckPawnM != null)
                MpCompat.harmony.Patch(seedM, prefix: new HarmonyMethod(typeof(RimDark40kFramework), nameof(PreGeneNotifierSeedBaseline)) { priority = Priority.First });

            Track2SMF.RegisterReset(() =>
            {
                try
                {
                    geneSweepIndexF?.SetValue(null, 0);
                    (geneSweepPawnsF?.GetValue(null) as IList)?.Clear();
                }
                catch { }
            });
            Log.Message(LogPrefix + "Wave3A FC-1: GeneVariantAvailabilityNotifier deterministic slice + reset active.");
        }

        private static bool ShouldAnnounceGeneVariant()
        {
            try
            {
                object settings = core40kModSettingsP?.GetValue(null);
                if (settings != null && notifyOnGeneVariantF != null)
                    return (bool)notifyOnGeneVariantF.GetValue(settings);
            }
            catch { }
            return true;
        }

        private static bool PreGeneNotifierTick()
        {
            if (!MP.IsInMultiplayer)
                return true;
            if (!ModsConfig.BiotechActive || Find.TickManager == null || Find.TickManager.TicksGame % 50 != 0)
                return false;

            int slice = (Find.TickManager.TicksGame / 50) % 25;
            var pawns = CollectAllRealPlayerColonists(excludeCryptosleep: true);
            if (pawns.Count == 0)
                return false;

            int perSlice = (pawns.Count + 25 - 1) / 25;
            int start = slice * perSlice;
            if (start >= pawns.Count)
                return false;
            int end = Math.Min(start + perSlice, pawns.Count);

            bool announce = ShouldAnnounceGeneVariant();
            for (int i = start; i < end; i++)
            {
                Pawn p = pawns[i];
                if (p != null && !p.Dead && !p.Destroyed)
                    geneCheckPawnM.Invoke(null, new object[] { p, announce });
            }
            return false;
        }

        private static bool PreGeneNotifierSeedBaseline()
        {
            if (!MP.IsInMultiplayer)
                return true;
            if (!ModsConfig.BiotechActive)
                return false;
            var pawns = CollectAllRealPlayerColonists(excludeCryptosleep: false);
            for (int i = 0; i < pawns.Count; i++)
                geneCheckPawnM.Invoke(null, new object[] { pawns[i], false });
            return false;
        }

        // ---- Wave 3A FC-3: Gizmo_AmmoChanger.OrderAmmoChange ----
        private static void PatchAmmoChangerGizmo()
        {
            var gizmoT = AccessTools.TypeByName("Core40k.Gizmo_AmmoChanger");
            ammoChangerCompType = AccessTools.TypeByName("Core40k.Comp_AmmoChanger");
            var defOfT = AccessTools.TypeByName("Core40k.Core40kDefOf");
            if (gizmoT == null || ammoChangerCompType == null)
                return;

            fGizmoMergedComps = AccessTools.DeclaredField(gizmoT, "mergedComps");
            var mOrder = AccessTools.DeclaredMethod(gizmoT, "OrderAmmoChange", new[] { typeof(ThingDef) });
            fChangeAmmoJobDef = defOfT == null ? null : AccessTools.Field(defOfT, "BEWH_ChangeAmmo");
            pAmmoCurProj = AccessTools.Property(ammoChangerCompType, "CurrentlySelectedProjectile");
            pAmmoPawn = AccessTools.Property(ammoChangerCompType, "pawn");
            pAmmoWeapon = AccessTools.Property(ammoChangerCompType, "Weapon");
            mAmmoSetNextProj = AccessTools.DeclaredMethod(ammoChangerCompType, "SetNextProjectile", new[] { typeof(ThingDef) });

            if (mOrder == null || fGizmoMergedComps == null || pAmmoCurProj == null || pAmmoPawn == null || pAmmoWeapon == null || mAmmoSetNextProj == null)
            {
                Log.Warning(LogPrefix + "Wave3A FC-3: Gizmo_AmmoChanger or Comp_AmmoChanger handles missing.");
                return;
            }

            MP.RegisterSyncMethod(typeof(RimDark40kFramework), nameof(SyncAmmoChange));
            MpCompat.harmony.Patch(mOrder, prefix: new HarmonyMethod(typeof(RimDark40kFramework), nameof(PreOrderAmmoChange)));
            Log.Message(LogPrefix + "Wave3A FC-3: Gizmo_AmmoChanger.OrderAmmoChange synced.");
        }

        private static bool PreOrderAmmoChange(object __instance, ThingDef projectile)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null || projectile == null)
                return true;

            if (fGizmoMergedComps?.GetValue(__instance) is IList merged)
            {
                for (int i = 0; i < merged.Count; i++)
                {
                    if (merged[i] is ThingComp comp && !ReferenceEquals(pAmmoCurProj?.GetValue(comp), projectile))
                    {
                        var weapon = pAmmoWeapon?.GetValue(comp) as ThingWithComps;
                        if (weapon != null && !weapon.Destroyed)
                            SyncAmmoChange(weapon, projectile);
                    }
                }
            }
            return false;
        }

        private static void SyncAmmoChange(ThingWithComps weapon, ThingDef projectile)
        {
            if (weapon == null || weapon.Destroyed || projectile == null || ammoChangerCompType == null)
                return;
            ThingComp comp = null;
            var comps = weapon.AllComps;
            if (comps != null)
            {
                for (int i = 0; i < comps.Count; i++)
                {
                    if (ammoChangerCompType.IsInstanceOfType(comps[i]))
                    {
                        comp = comps[i];
                        break;
                    }
                }
            }
            if (comp == null || ReferenceEquals(pAmmoCurProj?.GetValue(comp), projectile))
                return;

            var pawn = pAmmoPawn?.GetValue(comp) as Pawn;
            var jobDef = (fChangeAmmoJobDef?.GetValue(null) as JobDef) ?? DefDatabase<JobDef>.GetNamedSilentFail("BEWH_ChangeAmmo");
            if (pawn?.jobs != null && jobDef != null && pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(jobDef, weapon), Verse.AI.JobTag.Misc))
                mAmmoSetNextProj?.Invoke(comp, new object[] { projectile });
        }

        // ---- Wave 3A FC-4: GameComponent_RankInfo.EnsureHeldRankCounts UI dirty restore ----
        private static void PatchRankInfoUiDirtyGuard()
        {
            var rankInfoT = AccessTools.TypeByName("Core40k.GameComponent_RankInfo");
            if (rankInfoT == null) return;
            fHeldRankCountsDirty = AccessTools.DeclaredField(rankInfoT, "heldRankCountsDirty");
            var mEnsure = AccessTools.DeclaredMethod(rankInfoT, "EnsureHeldRankCounts", Type.EmptyTypes);
            if (fHeldRankCountsDirty == null || mEnsure == null)
                return;

            MpCompat.harmony.Patch(mEnsure,
                prefix: new HarmonyMethod(typeof(RimDark40kFramework), nameof(PreEnsureHeldRankCounts)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(RimDark40kFramework), nameof(FinEnsureHeldRankCounts)));
            Log.Message(LogPrefix + "Wave3A FC-4: GameComponent_RankInfo.EnsureHeldRankCounts UI dirty-flag restore active.");
        }

        private static void PreEnsureHeldRankCounts(object __instance, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null || fHeldRankCountsDirty == null)
                return;
            __state = (bool)fHeldRankCountsDirty.GetValue(__instance);
        }

        private static void FinEnsureHeldRankCounts(object __instance, bool __state)
        {
            if (__state && __instance != null && fHeldRankCountsDirty != null)
                fHeldRankCountsDirty.SetValue(__instance, true);
        }
    }
}
