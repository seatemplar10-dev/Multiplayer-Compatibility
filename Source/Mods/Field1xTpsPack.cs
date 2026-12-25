using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace Multiplayer.Compat
{
    // =========================================================================
    // FIELD1x Wave 2 — Council-Signed Safe TPS Pack (25 Dec 2026)
    // Covers:
    //   1. ModularWeapons2 scoped StatDef.IsImmutable / cacheable + GearHasCompsThatAffectStat '!' bug fix
    //   2. MP17 RoomStatsCacheOnlyFromSimulation UI dirty-room copy TTL (0.25s -> 2.0s)
    //   3. Vanilla Audio quick wins: SampleSustainer duplicate Play() removal + SampleOneShotManager zero-LINQ
    //   4. ColoredText.StripTags ordinal IndexOf("(*", StringComparison.Ordinal)
    //   5. FreezeManager.DoIceMelting GetRoom hoist after temperature/Rand check (bit-for-bit identical Rand)
    //   6. UsefulMarks PawnLabelCustomColors_WorldComponent frame stagger by pawn.thingIDNumber
    //   (Alert throttle pause-only fix lives directly in Field1wNonTickPerfCore.cs.)
    //   (AsAboveSoBelow2Dormancy.cs is intentionally HELD per Council 2-1 verdict.)
    // =========================================================================

    internal static class Field1xTpsPack
    {
        internal const string Tag = "[MPCompat - FIELD1x TPS] ";

        internal static void Install(Harmony harmony)
        {
            TryInstall("RoomCopyTtl", () => Field1xRoomCopyTtl.Install(harmony));
            TryInstall("AudioQuickWins", () => Field1xAudioQuickWins.Install(harmony));
            TryInstall("StripTagsOrdinal", () => Field1xStripTagsOrdinal.Install(harmony));
            TryInstall("IceMeltingRoomHoist", () => Field1xIceMeltingRoomHoist.Install(harmony));
        }

        private static void TryInstall(string name, Action install)
        {
            try
            {
                install();
            }
            catch (Exception ex)
            {
                Log.Warning($"{Tag}{name} failed to install: {ex}");
            }
        }
    }

    // -------------------------------------------------------------------------
    // 1. ModularWeapons2 Scoped Stat-Cache Fix (kaitorisenkou.modularweapons2)
    //    Runs in MpCompat ctor BEFORE ModularWeapons2's [StaticConstructorOnStartup]
    //    static constructor calls StatDef.SetImmutability()!
    //    - Intercepts ModularWeapons2.Postfix_IsImmutable so ONLY stats actually
    //      modified by MW2 (StatFactors + StatOffsets + EquippedStatOffsets +
    //      MW2Mod.statDefsForceNonImmutable + RangedWeapon_Cooldown) are forced
    //      non-immutable / non-cacheable. Restores temporaryStatCache on all 16
    //      Core/DLC <cacheable>true</cacheable> stats (guarded for MP lockstep by
    //      Multiplayer17 StatWorkerGetValuePatch) and immutableStatCache on
    //      unrelated immutable stats!
    //    - Fixes inverted-boolean bug in Postfix_GearHasCompsThatAffectStat
    //      (ModularWeapons2.cs:289 missed '!' before Mathf.Approximately(..., 0f)).
    // -------------------------------------------------------------------------
    [MpCompatFor("kaitorisenkou.modularweapons2")]
    public class Field1xModularWeapons2StatCache
    {
        private const string Tag = "[MPCompat - FIELD1x MW2 StatCache] ";

        private static Type partsDefType;
        private static FieldInfo fPartsEffects;
        private static PropertyInfo pStatFactors;
        private static PropertyInfo pStatOffsets;
        private static PropertyInfo pEquippedStatOffsets;
        private static FieldInfo fForceNonImmutable;
        private static FieldInfo fStatDefMutableStats;

        private static Type compModularWeaponType;
        private static MethodInfo mGetEquippedOffset;

        private static HashSet<StatDef> mw2Stats;
        private static int builtAtDefCount = -1;
        private static int builtAtForcedCount = -1;

        public Field1xModularWeapons2StatCache(ModContentPack mod)
        {
            try
            {
                Type mw2Type = AccessTools.TypeByName("ModularWeapons2.ModularWeapons2");
                Type mw2ModType = AccessTools.TypeByName("ModularWeapons2.MW2Mod");
                partsDefType = AccessTools.TypeByName("ModularWeapons2.ModularPartsDef");
                compModularWeaponType = AccessTools.TypeByName("ModularWeapons2.CompModularWeapon");
                if (mw2Type == null || partsDefType == null) return;

                fPartsEffects = AccessTools.Field(partsDefType, "effects");
                pStatFactors = AccessTools.Property(partsDefType, "StatFactors");
                pStatOffsets = AccessTools.Property(partsDefType, "StatOffsets");
                pEquippedStatOffsets = AccessTools.Property(partsDefType, "EquippedStatOffsets");
                fForceNonImmutable = mw2ModType == null ? null : AccessTools.Field(mw2ModType, "statDefsForceNonImmutable");
                fStatDefMutableStats = AccessTools.DeclaredField(typeof(StatDef), "mutableStats");

                int patched = 0;

                // 1A. Replace blanket Postfix_IsImmutable with scoped MW2-only check
                MethodInfo mPostIsImmutable = AccessTools.DeclaredMethod(mw2Type, "Postfix_IsImmutable", new[] { typeof(bool).MakeByRefType(), typeof(StatDef) });
                if (mPostIsImmutable != null)
                {
                    MpCompat.harmony.Patch(mPostIsImmutable, prefix: new HarmonyMethod(typeof(Field1xModularWeapons2StatCache), nameof(PrePostfixIsImmutable)) { priority = Priority.First });
                    patched++;
                }

                // 1B. Extend Postfix_PopulateMutableStats so EquippedStatOffsets + RangedWeapon_Cooldown
                //     are also registered in RimWorld's StatDef.mutableStats
                MethodInfo mPostPopulate = AccessTools.DeclaredMethod(mw2Type, "Postfix_PopulateMutableStats");
                if (mPostPopulate != null)
                {
                    MpCompat.harmony.Patch(mPostPopulate, postfix: new HarmonyMethod(typeof(Field1xModularWeapons2StatCache), nameof(PostPopulateMutableStats)));
                    patched++;
                }

                // 1C. Fix inverted boolean in Postfix_GearHasCompsThatAffectStat (ModularWeapons2.cs:289)
                MethodInfo mPostGearHasComps = AccessTools.DeclaredMethod(mw2Type, "Postfix_GearHasCompsThatAffectStat", new[] { typeof(bool).MakeByRefType(), typeof(Thing), typeof(StatDef) });
                mGetEquippedOffset = compModularWeaponType == null ? null : AccessTools.Method(compModularWeaponType, "GetEquippedOffset", new[] { typeof(StatDef) });
                if (mPostGearHasComps != null && mGetEquippedOffset != null)
                {
                    MpCompat.harmony.Patch(mPostGearHasComps, prefix: new HarmonyMethod(typeof(Field1xModularWeapons2StatCache), nameof(PreGearHasCompsThatAffectStat)) { priority = Priority.First });
                    patched++;
                }

                // 1D. Post-StaticConstructorOnStartupUtility.CallAll postfix: runs strictly AFTER all [StaticConstructorOnStartup]
                //     ctors finish (including late add-ons like MW2_CE at ModsConfig line 1410 that append CE_StatDefOf.MagazineCapacity,
                //     ReloadTime, ReloadSpeed to MW2Mod.statDefsForceNonImmutable AFTER ModularWeapons2.cctor runs StatDef.SetImmutability).
                //     Note: LongEventHandler.ExecuteWhenFinished from Mod ctor runs BEFORE CallAll() in PlayDataLoader.cs:94 vs :355!
                MethodInfo mCallAll = AccessTools.DeclaredMethod(typeof(StaticConstructorOnStartupUtility), nameof(StaticConstructorOnStartupUtility.CallAll), Type.EmptyTypes);
                if (mCallAll != null)
                {
                    MpCompat.harmony.Patch(mCallAll, postfix: new HarmonyMethod(typeof(Field1xModularWeapons2StatCache), nameof(EnforceLateForcedNonImmutable)) { priority = Priority.Last });
                    patched++;
                }

                Log.Message($"{Tag}installed {patched}/4 patches (scoped IsImmutable/cacheable + EquippedStatOffsets + GearHasCompsThatAffectStat fix + post-CallAll CE stat pass).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void EnforceLateForcedNonImmutable()
        {
            try
            {
                if (fForceNonImmutable?.GetValue(null) is not IEnumerable<StatDef> forced)
                    return;

                var mutableSet = fStatDefMutableStats?.GetValue(null) as HashSet<StatDef>;
                int cleared = 0;
                foreach (StatDef s in forced)
                {
                    if (s == null) continue;
                    bool hadCache = s.immutable || s.cacheable;
                    s.immutable = false;
                    s.cacheable = false;
                    s.Worker?.DeleteStatCache();
                    mutableSet?.Add(s);
                    if (hadCache) cleared++;
                }
                // Force GetMw2MutableStats() cache refresh on next lookup
                builtAtForcedCount = -1;
                if (cleared > 0)
                    Log.Message($"{Tag}EnforceLateForcedNonImmutable cleared cacheability on {cleared} late-registered MW2/addon stats (e.g. CE MagazineCapacity).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "EnforceLateForcedNonImmutable failed: " + ex);
            }
        }

        private static HashSet<StatDef> GetMw2MutableStats()
        {
            // DefDatabase<ModularPartsDef> is accessed non-generically via GenDefDatabase.GetAllDefsInDatabaseForDef
            // so we avoid closed-generic Harmony pitfalls.
            int statCount = DefDatabase<StatDef>.DefCount;
            var forcedList = fForceNonImmutable?.GetValue(null) as ICollection<StatDef>;
            int forcedCount = forcedList?.Count ?? 0;
            if (mw2Stats != null && builtAtDefCount == statCount && builtAtForcedCount == forcedCount && mw2Stats.Count > 0)
                return mw2Stats;

            var set = new HashSet<StatDef>();
            if (StatDefOf.RangedWeapon_Cooldown != null)
                set.Add(StatDefOf.RangedWeapon_Cooldown);

            if (fForceNonImmutable?.GetValue(null) is IEnumerable<StatDef> forced)
            {
                foreach (StatDef s in forced)
                    if (s != null) set.Add(s);
            }

            foreach (Def def in GenDefDatabase.GetAllDefsInDatabaseForDef(partsDefType))
            {
                if (def == null) continue;
                // ModularPartsDef.StatFactors/StatOffsets/EquippedStatOffsets dereference 'effects' without a null check
                if (fPartsEffects != null && fPartsEffects.GetValue(def) == null)
                    continue;
                CollectStatModifiers(pStatFactors?.GetValue(def) as List<StatModifier>, set);
                CollectStatModifiers(pStatOffsets?.GetValue(def) as List<StatModifier>, set);
                CollectStatModifiers(pEquippedStatOffsets?.GetValue(def) as List<StatModifier>, set);
            }

            mw2Stats = set;
            builtAtDefCount = statCount;
            builtAtForcedCount = forcedCount;
            return set;
        }

        private static void CollectStatModifiers(List<StatModifier> mods, HashSet<StatDef> target)
        {
            if (mods == null) return;
            for (int i = 0; i < mods.Count; i++)
            {
                StatDef s = mods[i]?.stat;
                if (s != null) target.Add(s);
            }
        }

        // Note: Target methods are static void Harmony postfixes on ModularWeapons2.ModularWeapons2,
        // so we MUST bind their parameters positionally (__0, __1) — NOT __result / __instance / ___mutableStats!
        private static bool PrePostfixIsImmutable(ref bool __0, StatDef __1)
        {
            if (__1 == null)
                return false;

            HashSet<StatDef> set = GetMw2MutableStats();
            if (set.Contains(__1))
            {
                __0 = false;
                __1.cacheable = false;
            }
            return false; // never run MW2's blanket nuke
        }

        private static void PostPopulateMutableStats(ref HashSet<StatDef> __0)
        {
            if (__0 == null) return;
            HashSet<StatDef> set = GetMw2MutableStats();
            foreach (StatDef s in set)
                __0.Add(s);
        }

        private static bool PreGearHasCompsThatAffectStat(ref bool __0, Thing gear, StatDef stat)
        {
            if (!__0 && gear is ThingWithComps twc && stat != null)
            {
                List<ThingComp> comps = twc.AllComps;
                if (comps != null)
                {
                    for (int i = 0; i < comps.Count; i++)
                    {
                        ThingComp c = comps[i];
                        if (c != null && compModularWeaponType.IsInstanceOfType(c))
                        {
                            float off = (float)mGetEquippedOffset.Invoke(c, new object[] { stat });
                            if (!Mathf.Approximately(off, 0f))
                                __0 = true;
                            break;
                        }
                    }
                }
            }
            return false;
        }
    }

    // -------------------------------------------------------------------------
    // 2. MP17 RoomStatsCacheOnlyFromSimulation UI Dirty-Room Copy TTL (0.25s -> 2.0s)
    // -------------------------------------------------------------------------
    internal static class Field1xRoomCopyTtl
    {
        private static int matchCount;

        internal static void Install(Harmony harmony)
        {
            Type patchType = AccessTools.TypeByName("Multiplayer.Client.Patches.RoomStatsCacheOnlyFromSimulation");
            if (patchType == null) return;
            MethodInfo mPrefix = AccessTools.DeclaredMethod(patchType, "Prefix");
            if (mPrefix == null) return;

            matchCount = 0;
            harmony.Patch(mPrefix, transpiler: new HarmonyMethod(typeof(Field1xRoomCopyTtl), nameof(Transpile)));
            Log.Message($"{Field1xTpsPack.Tag}RoomStatsCacheOnlyFromSimulation UI copy TTL raised 0.25s -> 2.0s (matches={matchCount}).");
        }

        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            int hits = 0;
            int hitIdx = -1;
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Ldc_R4 && codes[i].operand is float f && Math.Abs(f - 0.25f) < 0.0001f)
                {
                    hits++;
                    hitIdx = i;
                }
            }
            matchCount = hits;
            if (hits != 1)
            {
                Log.Warning($"{Field1xTpsPack.Tag}RoomStatsCacheOnlyFromSimulation expected 1 literal 0.25f, found {hits}; leaving untouched.");
                return codes;
            }
            codes[hitIdx].operand = 2.0f;
            return codes;
        }
    }

    // -------------------------------------------------------------------------
    // 3. Vanilla Audio Quick Wins
    //    - SampleSustainer.TryMakeAndPlay: remove duplicate second source.Play()
    //    - SampleOneShotManager.CanAddPlayingOneShot & TryAddPlayingOneShot: zero-LINQ
    // -------------------------------------------------------------------------
    internal static class Field1xAudioQuickWins
    {
        private static readonly AccessTools.FieldRef<SampleOneShotManager, List<SampleOneShot>> SamplesRef =
            AccessTools.FieldRefAccess<SampleOneShotManager, List<SampleOneShot>>("samples");

        private static Func<SampleOneShotManager, SubSoundDef, SampleOneShot> leastImportantSubFn;
        private static MethodInfo mAudioPlay;
        private static bool removedDuplicatePlay;

        internal static void Install(Harmony harmony)
        {
            int active = 0;

            // 3A. SampleSustainer duplicate Play()
            MethodInfo mTryMake = AccessTools.DeclaredMethod(typeof(SampleSustainer), nameof(SampleSustainer.TryMakeAndPlay));
            mAudioPlay = AccessTools.Method(typeof(AudioSource), nameof(AudioSource.Play), Type.EmptyTypes);
            if (mTryMake != null && mAudioPlay != null)
            {
                removedDuplicatePlay = false;
                harmony.Patch(mTryMake, transpiler: new HarmonyMethod(typeof(Field1xAudioQuickWins), nameof(TranspileRemoveDuplicatePlay)));
                if (removedDuplicatePlay) active++;
            }

            // 3B. SampleOneShotManager zero-LINQ prefixes
            MethodInfo mCanAdd = AccessTools.DeclaredMethod(typeof(SampleOneShotManager), nameof(SampleOneShotManager.CanAddPlayingOneShot), new[] { typeof(SoundDef), typeof(SoundInfo) });
            MethodInfo mTryAdd = AccessTools.DeclaredMethod(typeof(SampleOneShotManager), nameof(SampleOneShotManager.TryAddPlayingOneShot), new[] { typeof(SampleOneShot) });
            MethodInfo mLeastSub = AccessTools.DeclaredMethod(typeof(SampleOneShotManager), "LeastImportantOf", new[] { typeof(SubSoundDef) });
            if (mCanAdd != null && mTryAdd != null && mLeastSub != null)
            {
                leastImportantSubFn = AccessTools.MethodDelegate<Func<SampleOneShotManager, SubSoundDef, SampleOneShot>>(mLeastSub);
                harmony.Patch(mCanAdd, prefix: new HarmonyMethod(typeof(Field1xAudioQuickWins), nameof(PreCanAddPlayingOneShot)) { priority = Priority.First });
                // Priority.Last lets LocalImperialKnights.Patch_FadeCulledKnightSound.Prefix fade culled LIK_Snd_* audio first
                harmony.Patch(mTryAdd, prefix: new HarmonyMethod(typeof(Field1xAudioQuickWins), nameof(PreTryAddPlayingOneShot)) { priority = Priority.Last });
                active++;
            }

            Log.Message($"{Field1xTpsPack.Tag}Audio quick wins active ({active}/2: SampleSustainer dedupPlay={removedDuplicatePlay}, SampleOneShotManager zero-LINQ).");
        }

        private static IEnumerable<CodeInstruction> TranspileRemoveDuplicatePlay(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            // Match exact pattern at SampleSustainer.cs:98-99:
            //   ldloc (sampleSustainer); ldfld source; callvirt AudioSource.Play()
            //   ldloc (sampleSustainer); ldfld source; callvirt AudioSource.Play()
            var playIndices = new List<int>();
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].Calls(mAudioPlay))
                    playIndices.Add(i);
            }

            if (playIndices.Count != 2)
            {
                Log.Warning($"{Field1xTpsPack.Tag}SampleSustainer.TryMakeAndPlay expected 2 AudioSource.Play calls, found {playIndices.Count}; leaving untouched.");
                return codes;
            }

            int secondPlay = playIndices[1];
            int firstPlay = playIndices[0];
            if (secondPlay - firstPlay == 3
                && codes[secondPlay - 2].opcode == codes[firstPlay - 2].opcode
                && Equals(codes[secondPlay - 2].operand, codes[firstPlay - 2].operand)
                && codes[secondPlay - 1].opcode == OpCodes.Ldfld
                && Equals(codes[secondPlay - 1].operand, codes[firstPlay - 1].operand))
            {
                // Replace second [ldloc, ldfld, callvirt Play] with NOPs (preserves all branch labels safely)
                codes[secondPlay - 2].opcode = OpCodes.Nop; codes[secondPlay - 2].operand = null;
                codes[secondPlay - 1].opcode = OpCodes.Nop; codes[secondPlay - 1].operand = null;
                codes[secondPlay].opcode = OpCodes.Nop; codes[secondPlay].operand = null;
                removedDuplicatePlay = true;
            }
            else
            {
                Log.Warning($"{Field1xTpsPack.Tag}SampleSustainer.TryMakeAndPlay Play calls not adjacent 3-op duplicates (gap={secondPlay - firstPlay}); leaving untouched.");
            }
            return codes;
        }

        private static bool PreCanAddPlayingOneShot(SampleOneShotManager __instance, SoundDef def, SoundInfo info, ref bool __result)
        {
            if (!SoundDefHelper.CorrectContextNow(def, info.Maker.Map))
            {
                __result = false;
                return false;
            }
            List<SampleOneShot> list = SamplesRef(__instance);
            int max = def.MaxSimultaneousSamples;
            if (max <= 0)
            {
                __result = false;
                return false;
            }
            int frame = Time.frameCount;
            int count = 0;
            for (int i = 0; i < list.Count; i++)
            {
                SampleOneShot s = list[i];
                if (s.subDef.parentDef == def && (s.AgeRealTime < 0.05f || s.startFrame == frame))
                {
                    count++;
                    if (count >= max)
                    {
                        __result = false;
                        return false;
                    }
                }
            }
            __result = true;
            return false;
        }

        private static bool PreTryAddPlayingOneShot(SampleOneShotManager __instance, SampleOneShot newSample)
        {
            List<SampleOneShot> list = SamplesRef(__instance);
            SubSoundDef newSub = newSample.subDef;
            int maxVoices = newSub.parentDef.maxVoices;
            int count = 0;
            bool exceeded = false;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].subDef.IsSameOrHasSameTag(newSub))
                {
                    count++;
                    if (count >= maxVoices)
                    {
                        exceeded = true;
                        break;
                    }
                }
            }
            if (exceeded)
            {
                SampleOneShot least = leastImportantSubFn(__instance, newSub);
                if (least != null)
                {
                    least.source.Stop();
                    list.Remove(least);
                }
            }
            list.Add(newSample);
            return false;
        }
    }

    // -------------------------------------------------------------------------
    // 4. ColoredText.StripTags Ordinal IndexOf("(*", StringComparison.Ordinal)
    // -------------------------------------------------------------------------
    internal static class Field1xStripTagsOrdinal
    {
        private static MethodInfo mIndexOfStr;
        private static MethodInfo mIndexOfStrOrd;
        private static int matchCount;

        internal static void Install(Harmony harmony)
        {
            MethodInfo target = AccessTools.DeclaredMethod(typeof(ColoredText), nameof(ColoredText.StripTags), new[] { typeof(string) });
            mIndexOfStr = AccessTools.Method(typeof(string), nameof(string.IndexOf), new[] { typeof(string) });
            mIndexOfStrOrd = AccessTools.Method(typeof(string), nameof(string.IndexOf), new[] { typeof(string), typeof(StringComparison) });
            if (target == null || mIndexOfStr == null || mIndexOfStrOrd == null) return;

            matchCount = 0;
            harmony.Patch(target, transpiler: new HarmonyMethod(typeof(Field1xStripTagsOrdinal), nameof(Transpile)));
            Log.Message($"{Field1xTpsPack.Tag}ColoredText.StripTags ordinal IndexOf active (matches={matchCount}).");
        }

        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            int hits = 0;
            int hitIdx = -1;
            for (int i = 1; i < codes.Count; i++)
            {
                if (codes[i].Calls(mIndexOfStr) && codes[i - 1].opcode == OpCodes.Ldstr && Equals(codes[i - 1].operand, "(*"))
                {
                    hits++;
                    hitIdx = i;
                }
            }
            matchCount = hits;
            if (hits != 1)
            {
                Log.Warning($"{Field1xTpsPack.Tag}ColoredText.StripTags expected 1 IndexOf(\"(*\") call, found {hits}; leaving untouched.");
                return codes;
            }
            // Insert StringComparison.Ordinal (4) before Callvirt string.IndexOf(string, StringComparison)
            codes.Insert(hitIdx, new CodeInstruction(OpCodes.Ldc_I4, (int)StringComparison.Ordinal));
            codes[hitIdx + 1].opcode = OpCodes.Callvirt;
            codes[hitIdx + 1].operand = mIndexOfStrOrd;
            return codes;
        }
    }

    // -------------------------------------------------------------------------
    // 5. FreezeManager.DoIceMelting GetRoom Hoist (Bit-for-bit identical Rand!)
    //    Vanilla FreezeManager.cs:53-58 calls c.GetRoom(map) BEFORE checking
    //    temperature < 2f || !Rand.Chance(...), wasting ~99.9% of GetRoom lookups.
    // -------------------------------------------------------------------------
    internal static class Field1xIceMeltingRoomHoist
    {
        private static readonly AccessTools.FieldRef<FreezeManager, Map> FreezeMapRef =
            AccessTools.FieldRefAccess<FreezeManager, Map>("map");
        private static readonly AccessTools.FieldRef<FreezeManager, List<IntVec3>> TmpCellsRef =
            AccessTools.FieldRefAccess<FreezeManager, List<IntVec3>>("tmpCellsToAffect");

        private static Func<FreezeManager, IntVec3, bool> canEverMeltFn;
        private static Func<FreezeManager, IntVec3, bool> canMeltFn;

        internal static void Install(Harmony harmony)
        {
            MethodInfo mMelt = AccessTools.DeclaredMethod(typeof(FreezeManager), "DoIceMelting", new[] { typeof(IntVec3) });
            MethodInfo mCanEver = AccessTools.DeclaredMethod(typeof(FreezeManager), "CanEverMelt", new[] { typeof(IntVec3) });
            MethodInfo mCanMelt = AccessTools.DeclaredMethod(typeof(FreezeManager), "CanMelt", new[] { typeof(IntVec3) });
            if (mMelt == null || mCanEver == null || mCanMelt == null) return;

            canEverMeltFn = AccessTools.MethodDelegate<Func<FreezeManager, IntVec3, bool>>(mCanEver);
            canMeltFn = AccessTools.MethodDelegate<Func<FreezeManager, IntVec3, bool>>(mCanMelt);
            harmony.Patch(mMelt, prefix: new HarmonyMethod(typeof(Field1xIceMeltingRoomHoist), nameof(Prefix)) { priority = Priority.First });
            Log.Message($"{Field1xTpsPack.Tag}FreezeManager.DoIceMelting GetRoom hoist active (bit-for-bit Rand identical).");
        }

        private static bool Prefix(FreezeManager __instance, IntVec3 c)
        {
            Map map = FreezeMapRef(__instance);
            float temperature = c.GetTemperature(map);
            if (temperature < 2f || !Rand.Chance(0.001f * ((temperature + 5f) / 5f)))
                return false;

            Room room = c.GetRoom(map);
            List<IntVec3> tmp = TmpCellsRef(__instance);
            tmp.Clear();
            foreach (IntVec3 item in GenRadial.RadialCellsAround(c, 2.9f, useCenter: true))
            {
                if (item.InBounds(map) && item.GetRoom(map) == room && canEverMeltFn(__instance, item) && canMeltFn(__instance, item))
                    tmp.Add(item);
            }
            for (int i = 0; i < tmp.Count; i++)
                map.terrainGrid.RemoveTempTerrain(tmp[i]);
            return false;
        }
    }

    // -------------------------------------------------------------------------
    // 6. UsefulMarks Frame Stagger (Andromeda.UsefulMarks)
    //    Spreads cache rebuild spikes across frames by adding pawn.thingIDNumber.
    // -------------------------------------------------------------------------
    [MpCompatFor("Andromeda.UsefulMarks")]
    public class Field1xUsefulMarksStagger
    {
        private const string Tag = "[MPCompat - FIELD1x UsefulMarks] ";
        private static MethodInfo mGetFrameCount;
        private static int matchCount;

        public Field1xUsefulMarksStagger(ModContentPack mod)
        {
            try
            {
                Type wcType = AccessTools.TypeByName("UsefulMarks.PawnLabelCustomColors_WorldComponent");
                if (wcType == null) return;
                MethodInfo mShouldDraw = AccessTools.DeclaredMethod(wcType, "ShouldDrawWithCache");
                mGetFrameCount = AccessTools.PropertyGetter(typeof(Time), nameof(Time.frameCount));
                if (mShouldDraw == null || mGetFrameCount == null) return;

                ParameterInfo[] ps = mShouldDraw.GetParameters();
                if (ps.Length < 2 || ps[1].ParameterType != typeof(Pawn))
                    return;

                matchCount = 0;
                MpCompat.harmony.Patch(mShouldDraw, transpiler: new HarmonyMethod(typeof(Field1xUsefulMarksStagger), nameof(Transpile)));
                Log.Message($"{Tag}ShouldDrawWithCache frame stagger active (matches={matchCount}).");
            }
            catch (Exception ex)
            {
                Log.Warning(Tag + "init failed: " + ex.Message);
            }
        }

        private static int StaggeredFrame(Pawn pawn)
        {
            return (int)((uint)unchecked(Time.frameCount + (pawn != null ? pawn.thingIDNumber : 0)) & 0x7FFFFFFFu);
        }

        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            MethodInfo helper = AccessTools.Method(typeof(Field1xUsefulMarksStagger), nameof(StaggeredFrame), new[] { typeof(Pawn) });
            int hits = 0;
            int hitIdx = -1;
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].Calls(mGetFrameCount))
                {
                    hits++;
                    hitIdx = i;
                }
            }
            matchCount = hits;
            if (hits != 1)
            {
                Log.Warning($"{Tag}ShouldDrawWithCache expected 1 Time.frameCount call, found {hits}; leaving untouched.");
                return codes;
            }
            // Instance method: arg 0 = this, arg 1 = marker, arg 2 = Pawn pawn
            codes.Insert(hitIdx, new CodeInstruction(OpCodes.Ldarg_2));
            codes[hitIdx + 1].opcode = OpCodes.Call;
            codes[hitIdx + 1].operand = helper;
            return codes;
        }
    }
}
