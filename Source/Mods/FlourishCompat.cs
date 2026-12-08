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
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Full deterministic MP compatibility for Flourish - Combat Animations (astryl.flourish, 3793154978).
    /// Replaces the earlier Track2Flourish PushPopRand wrapper which forced Host and Client to pick
    /// different animations while AnimEventWorkers.DoGore / DoScriptedDamage / DoScriptedKill /
    /// DuelTracker.Hold / Patch_Verb_WarmupComplete still mutated simulation state (Desyncs 355021 &amp; 357121).
    ///
    /// Six pillars (all strict no-ops in SP):
    ///  1. Synced simulation RNG (no PushPopRand on sim paths; keep PushPopRand ONLY on visual SpawnOverlay;
    ///     defensive MP.InInterface guard on AnimSelector.Pick / PickModEvent).
    ///  2. AsyncTime clock isolation: GameComponentUpdate no longer mutates FlourishGame.NowTick from
    ///     per-PC viewed map ticks; FinalizeInit/GameComponentTick pin NowTick to AsyncWorldTimeComp.worldTicks
    ///     and clear DebugHoldT so DevMode on one PC cannot freeze ticks.
    ///  3. Deterministic AnimEventWorkers.DoGore: replaces DrawPos (FPS/camera tweenedPos) and RootMotion
    ///     with integer tile Position.ToVector3Shifted() so blood filth lands on the exact same cell on every PC.
    ///  4. Deterministic FlourishGame.GameComponentTick active-pawn ordering (sorted by thingIDNumber).
    ///  5. Complete static cache clear across load / joinpoint (all 15 static caches across Flourish 1.7).
    ///  6. Session-synced sim-affecting FlourishSettings (21 sim fields synced via GameComponent + SyncMethod;
    ///     21 pure visual/camera/UI fields stay 100% local per player; UI edits isolated on local copy).
    /// </summary>
    [MpCompatFor("astryl.flourish")]
    public class FlourishCompat
    {
        private const string LogPrefix = "[MPCompat - Flourish] ";
        private const int MaxSyncCommandBytes = 60000;

        internal static bool SettingsSyncActive;

        // Core Flourish types & fields
        private static Type modType, settingsType, goreEnumType;
        private static Type gameType, activeAnimType, animEventType, eventWorkersType;
        private static FieldInfo fModSettingsStatic;      // FlourishMod.Settings (public static)
        private static FieldInfo fVerseModSettings;       // Verse.Mod.modSettings (private instance)
        private static MethodInfo mGetSettings;           // Verse.Mod.GetSettings<FlourishSettings>()
        private static MethodInfo mModPropSetter;         // Verse.ModSettings.Mod setter
        private static MethodInfo mImpactSyncClaim;       // ImpactPack.SyncClaim (optional)

        private static FieldInfo fNowTick;                // FlourishGame.NowTick
        private static FieldInfo fDebugHoldT;             // FlourishGame.DebugHoldT
        private static FieldInfo fTickKeys;               // FlourishGame.tickKeys

        private static FieldInfo fAnimPartner;            // ActiveAnim.partner
        private static FieldInfo fAnimRotOwner;           // ActiveAnim.rotOwner
        private static FieldInfo fEventAt;                // AnimEvent.at (Vector2?)
        private static FieldInfo fEventScale;             // AnimEvent.scale (float)

        // Sim-affecting settings FieldInfos (matched by name)
        private static FieldInfo[] simBoolFields;
        private static FieldInfo fGoreLevel, fParryCooldownTicks;
        private static FieldInfo[] simFloatFields;
        private static FieldInfo fDisabledAnims, fAnimWeights;
        private static FieldInfo[] visualFields;

        // Static cache clear handles
        private static FieldInfo fCooldownLastTick;
        private static FieldInfo fNearMiss, fDuelPairs, fDuelCooldown, fAttackerCooldown;
        private static FieldInfo fClashCooldown, fDodgeCooldown, fFitUntil, fWarmupArmed;
        private static FieldInfo fPendingAttacker, fPendingVictim, fPendingVerb, fPendingTicks, fPendingQueuedTick, fScriptedDamageInProgress;
        private static FieldInfo fLastImpactTick, fLastImpactVictimId, fLastImpactInstigatorId;
        private static FieldInfo fAbsorbedTick, fAbsorbedId;
        private static FieldInfo fLastParryTick, fLastParryDefenderId, fLastParryAttackerId;
        private static FieldInfo fLastShooter, fLastErrorDegrees, fLastAccTick, fDestShooter, fDestTick;
        private static FieldInfo fModEventsRegistry, fModEventInfoCooldown;
        private static FieldInfo fAurasStates, fRecoilStates, fTrailRibbons, fProneHeld, fWeaponSamples;

        // Session settings split state (this PC)
        private static Verse.Mod modInstance;
        private static object liveObject, localObject;
        private static bool sessionActive;
        private static FlourishSimValues lastLocalSim;

        public FlourishCompat(ModContentPack mod)
        {
            try
            {
                if (!ResolveCoreReflection())
                {
                    Log.Error(LogPrefix + "core reflection failed; Flourish MP determinism could not activate.");
                    return;
                }

                // Pillar 1: Keep PushPopRand on ALL 10 pure-visual AnimEventWorkers (so per-PC visual toggles
                // like tracersEnabled / combatTextEnabled / muzzleFlashEnabled or DrawPos bounds can never touch
                // synced Verse.Rand), and block UI-context AnimSelector picks.
                foreach (var visualWorker in new[]
                {
                    "SpawnOverlay", "SpawnLine", "DoMote", "DoMuzzle", "DoCasing",
                    "DoDust", "DoSparks", "DoGlint", "DoMagDrop", "DoClang"
                })
                {
                    var wm = AccessTools.DeclaredMethod(eventWorkersType, visualWorker);
                    if (wm != null)
                        Track2SMF.PatchPushPopRandMp(wm, "Flourish AnimEventWorkers:" + visualWorker);
                    else
                        Log.Warning(LogPrefix + "visual worker not found: AnimEventWorkers." + visualWorker);
                }

                var selectorType = AccessTools.TypeByName("Flourish.AnimSelector");
                if (selectorType != null)
                {
                    var pick6 = selectorType.GetMethods(AccessTools.allDeclared)
                        .FirstOrDefault(m => m.Name == "Pick" && m.GetParameters().Length == 6);
                    var pickMod = AccessTools.DeclaredMethod(selectorType, "PickModEvent");
                    Track2SMF.Patch(pick6, typeof(FlourishCompat), prefix: nameof(BlockInInterfacePrefix), label: "Flourish AnimSelector:Pick UI guard");
                    Track2SMF.Patch(pickMod, typeof(FlourishCompat), prefix: nameof(BlockInInterfacePrefix), label: "Flourish AnimSelector:PickModEvent UI guard");
                }

                // Pillar 2 & 4: NowTick isolation + DebugHoldT reset + deterministic tickKeys sort.
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(gameType, "GameComponentUpdate"),
                    typeof(FlourishCompat),
                    prefix: nameof(GameComponentUpdatePrefix),
                    finalizer: nameof(GameComponentUpdateFinalizer),
                    label: "FlourishGame:GameComponentUpdate NowTick guard");

                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(gameType, "FinalizeInit"),
                    typeof(FlourishCompat),
                    postfix: nameof(GameFinalizeInitPostfix),
                    label: "FlourishGame:FinalizeInit NowTick pin");

                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(gameType, "GameComponentTick"),
                    typeof(FlourishCompat),
                    prefix: nameof(GameComponentTickPrefix),
                    transpiler: nameof(GameComponentTickTranspiler),
                    label: "FlourishGame:GameComponentTick determinism");

                // Pillar 3: Deterministic DoGore + real map player faction context for DoGore / ApplyScriptedDamage / ApplyScriptedKill
                // (so WorldTick Spectator context does not spawn forbidden corpses or skip Home-area filth/quest signals).
                Track2SMF.Patch(
                    AccessTools.DeclaredMethod(eventWorkersType, "DoGore"),
                    typeof(FlourishCompat),
                    prefix: nameof(DoGoreDeterministicPrefix),
                    label: "Flourish AnimEventWorkers:DoGore deterministic cell");

                var execType = AccessTools.TypeByName("Flourish.Patch_MeleeExecution");
                if (execType != null)
                {
                    Track2SMF.Patch(
                        AccessTools.DeclaredMethod(execType, "ApplyScriptedDamage"),
                        typeof(FlourishCompat),
                        prefix: nameof(PushExecFactionPrefix),
                        finalizer: nameof(PopExecFactionFinalizer),
                        label: "Flourish Patch_MeleeExecution:ApplyScriptedDamage faction context");
                    Track2SMF.Patch(
                        AccessTools.DeclaredMethod(execType, "ApplyScriptedKill"),
                        typeof(FlourishCompat),
                        prefix: nameof(PushExecFactionPrefix),
                        finalizer: nameof(PopExecFactionFinalizer),
                        label: "Flourish Patch_MeleeExecution:ApplyScriptedKill faction context");
                }

                // Pillar 5: Clear all 15 static caches on load / joinpoint.
                ResolveCacheFields();
                Track2SMF.RegisterReset(ClearAllCaches);

                // Pillar 6: Session-sync all sim-affecting FlourishSettings.
                InitSettingsSync();

                Log.Message(LogPrefix + "deterministic MP active (NowTick pinned to worldTicks, deterministic DoGore, sorted active ticks, 15 static caches reset, settingsSync=" + SettingsSyncActive + ").");
            }
            catch (Exception e)
            {
                Log.Error(LogPrefix + "init failed: " + e);
            }
        }

        #region Reflection Setup

        private static bool ResolveCoreReflection()
        {
            var missing = new List<string>();
            modType = AccessTools.TypeByName("Flourish.FlourishMod");
            settingsType = AccessTools.TypeByName("Flourish.FlourishSettings");
            goreEnumType = AccessTools.TypeByName("Flourish.GoreLevel");
            gameType = AccessTools.TypeByName("Flourish.FlourishGame");
            activeAnimType = AccessTools.TypeByName("Flourish.ActiveAnim");
            animEventType = AccessTools.TypeByName("Flourish.AnimEvent");
            eventWorkersType = AccessTools.TypeByName("Flourish.AnimEventWorkers");

            if (modType == null) missing.Add("Flourish.FlourishMod");
            if (settingsType == null) missing.Add("Flourish.FlourishSettings");
            if (goreEnumType == null) missing.Add("Flourish.GoreLevel");
            if (gameType == null) missing.Add("Flourish.FlourishGame");
            if (activeAnimType == null) missing.Add("Flourish.ActiveAnim");
            if (animEventType == null) missing.Add("Flourish.AnimEvent");
            if (eventWorkersType == null) missing.Add("Flourish.AnimEventWorkers");

            if (missing.Count == 0)
            {
                fModSettingsStatic = AccessTools.Field(modType, "Settings");
                fNowTick = AccessTools.Field(gameType, "NowTick");
                fDebugHoldT = AccessTools.Field(gameType, "DebugHoldT");
                fTickKeys = AccessTools.Field(gameType, "tickKeys");
                fAnimPartner = AccessTools.Field(activeAnimType, "partner");
                fAnimRotOwner = AccessTools.Field(activeAnimType, "rotOwner");
                fEventAt = AccessTools.Field(animEventType, "at");
                fEventScale = AccessTools.Field(animEventType, "scale");
                fGoreLevel = AccessTools.Field(settingsType, "goreLevel");

                if (fModSettingsStatic == null) missing.Add("FlourishMod.Settings");
                if (fNowTick == null) missing.Add("FlourishGame.NowTick");
                if (fDebugHoldT == null) missing.Add("FlourishGame.DebugHoldT");
                if (fTickKeys == null) missing.Add("FlourishGame.tickKeys");
                if (fAnimPartner == null) missing.Add("ActiveAnim.partner");
                if (fAnimRotOwner == null) missing.Add("ActiveAnim.rotOwner");
                if (fEventAt == null) missing.Add("AnimEvent.at");
                if (fEventScale == null) missing.Add("AnimEvent.scale");
                if (fGoreLevel == null) missing.Add("FlourishSettings.goreLevel");
            }

            if (missing.Count > 0)
            {
                Log.Warning(LogPrefix + "missing core members: " + string.Join(", ", missing.ToArray()));
                return false;
            }
            return true;
        }

        private static void ResolveCacheFields()
        {
            var cdType = AccessTools.TypeByName("Flourish.CooldownTracker");
            fCooldownLastTick = cdType == null ? null : AccessTools.Field(cdType, "lastTick");

            fNearMiss = AccessTools.Field("Flourish.Patch_Projectile_Impact:nearMissCooldown");
            fDuelPairs = AccessTools.Field("Flourish.DuelTracker:pairs");
            fDuelCooldown = AccessTools.Field("Flourish.DuelTracker:duelCooldown");
            fAttackerCooldown = AccessTools.Field("Flourish.Patch_MeleeExecution:attackerCooldown");
            fClashCooldown = AccessTools.Field("Flourish.Patch_Verb_TryCastNextBurstShot:clashCooldown");
            fDodgeCooldown = AccessTools.Field("Flourish.Patch_Verb_TryCastNextBurstShot:dodgeCooldown");
            fFitUntil = AccessTools.Field("Flourish.CastFit:fitUntil");
            fWarmupArmed = AccessTools.Field("Flourish.Patch_Verb_WarmupComplete:armed");

            fPendingAttacker = AccessTools.Field("Flourish.Patch_MeleeExecution:pendingAttacker");
            fPendingVictim = AccessTools.Field("Flourish.Patch_MeleeExecution:pendingVictim");
            fPendingVerb = AccessTools.Field("Flourish.Patch_MeleeExecution:pendingVerb");
            fPendingTicks = AccessTools.Field("Flourish.Patch_MeleeExecution:pendingTicks");
            fPendingQueuedTick = AccessTools.Field("Flourish.Patch_MeleeExecution:pendingQueuedTick");
            fScriptedDamageInProgress = AccessTools.Field("Flourish.Patch_MeleeExecution:ScriptedDamageInProgress");

            fLastImpactTick = AccessTools.Field("Flourish.Patch_Thing_TakeDamage:lastImpactTick");
            fLastImpactVictimId = AccessTools.Field("Flourish.Patch_Thing_TakeDamage:lastImpactVictimId");
            fLastImpactInstigatorId = AccessTools.Field("Flourish.Patch_Thing_TakeDamage:lastImpactInstigatorId");

            fAbsorbedTick = AccessTools.Field("Flourish.Patch_Pawn_HealthTracker_PreApplyDamage:absorbedTick");
            fAbsorbedId = AccessTools.Field("Flourish.Patch_Pawn_HealthTracker_PreApplyDamage:absorbedId");

            fLastParryTick = AccessTools.Field("Flourish.Patch_ForeignParry:lastParryTick");
            fLastParryDefenderId = AccessTools.Field("Flourish.Patch_ForeignParry:lastParryDefenderId");
            fLastParryAttackerId = AccessTools.Field("Flourish.Patch_ForeignParry:lastParryAttackerId");

            fLastShooter = AccessTools.Field("Flourish.Patch_Projectile_Launch_Accuracy:lastShooter");
            fLastErrorDegrees = AccessTools.Field("Flourish.Patch_Projectile_Launch_Accuracy:lastErrorDegrees");
            fLastAccTick = AccessTools.Field("Flourish.Patch_Projectile_Launch_Accuracy:lastTick");
            fDestShooter = AccessTools.Field("Flourish.Patch_Projectile_Launch_Accuracy:destShooter");
            fDestTick = AccessTools.Field("Flourish.Patch_Projectile_Launch_Accuracy:destTick");

            fModEventsRegistry = AccessTools.Field("Flourish.ModEvents:registry");
            fModEventInfoCooldown = AccessTools.Field("Flourish.ModEventInfo:cooldown");

            fAurasStates = AccessTools.Field("Flourish.Auras:states");
            fRecoilStates = AccessTools.Field("Flourish.Recoil:states");
            fTrailRibbons = AccessTools.Field("Flourish.TrailManager:ribbons");
            fProneHeld = AccessTools.Field("Flourish.ProneStance:held");
            fWeaponSamples = AccessTools.Field("Flourish.WeaponSamples:samples");
        }

        private static void InitSettingsSync()
        {
            var missing = new List<string>();
            fVerseModSettings = AccessTools.Field(typeof(Verse.Mod), "modSettings");
            mModPropSetter = typeof(ModSettings).GetProperty("Mod", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetSetMethod(true);
            var getSettingsGeneric = typeof(Verse.Mod).GetMethod("GetSettings", BindingFlags.Instance | BindingFlags.Public);
            mGetSettings = getSettingsGeneric == null ? null : getSettingsGeneric.MakeGenericMethod(settingsType);
            mImpactSyncClaim = AccessTools.Method("Flourish.ImpactPack:SyncClaim");

            if (fVerseModSettings == null) missing.Add("Verse.Mod.modSettings");
            if (mModPropSetter == null) missing.Add("Verse.ModSettings.Mod setter");
            if (mGetSettings == null) missing.Add("Verse.Mod.GetSettings<FlourishSettings>");

            simBoolFields = new FieldInfo[FlourishSimValues.BoolNames.Length];
            for (int i = 0; i < FlourishSimValues.BoolNames.Length; i++)
            {
                simBoolFields[i] = AccessTools.Field(settingsType, FlourishSimValues.BoolNames[i]);
                if (simBoolFields[i] == null) missing.Add("FlourishSettings." + FlourishSimValues.BoolNames[i]);
            }

            fParryCooldownTicks = AccessTools.Field(settingsType, "parryCooldownTicks");
            if (fParryCooldownTicks == null) missing.Add("FlourishSettings.parryCooldownTicks");

            simFloatFields = new FieldInfo[FlourishSimValues.FloatNames.Length];
            for (int i = 0; i < FlourishSimValues.FloatNames.Length; i++)
            {
                simFloatFields[i] = AccessTools.Field(settingsType, FlourishSimValues.FloatNames[i]);
                if (simFloatFields[i] == null) missing.Add("FlourishSettings." + FlourishSimValues.FloatNames[i]);
            }

            fDisabledAnims = AccessTools.Field(settingsType, "disabledAnims");
            fAnimWeights = AccessTools.Field(settingsType, "animWeights");
            if (fDisabledAnims == null) missing.Add("FlourishSettings.disabledAnims");
            if (fAnimWeights == null) missing.Add("FlourishSettings.animWeights");

            // Visual fields are best-effort (optional across minor Flourish updates)
            var visList = new List<FieldInfo>();
            for (int i = 0; i < FlourishSimValues.VisualNames.Length; i++)
            {
                var vf = AccessTools.Field(settingsType, FlourishSimValues.VisualNames[i]);
                if (vf != null) visList.Add(vf);
            }
            visualFields = visList.ToArray();

            var doSettings = AccessTools.DeclaredMethod(modType, "DoSettingsWindowContents", new[] { typeof(Rect) });
            var writeSettings = AccessTools.DeclaredMethod(modType, "WriteSettings");
            if (doSettings == null) missing.Add("FlourishMod.DoSettingsWindowContents");
            if (writeSettings == null) missing.Add("FlourishMod.WriteSettings");

            if (missing.Count > 0)
            {
                Log.Warning(LogPrefix + "settings sync skipped (missing: " + string.Join(", ", missing.ToArray()) + ")");
                SettingsSyncActive = false;
                return;
            }

            MP.RegisterSyncMethod(typeof(FlourishCompat), nameof(SyncedSetSettings)).CancelIfAnyArgNull();

            Track2SMF.Patch(doSettings, typeof(FlourishCompat),
                prefix: nameof(DoSettingsPrefix), finalizer: nameof(DoSettingsFinalizer),
                label: "FlourishMod:DoSettingsWindowContents local swap");

            Track2SMF.Patch(writeSettings, typeof(FlourishCompat),
                prefix: nameof(WriteSettingsPrefix), finalizer: nameof(WriteSettingsFinalizer),
                label: "FlourishMod:WriteSettings local save + sync");

            // Also isolate the Gore FloatMenu lambda (FlourishMod+<>c__DisplayClass* with a GoreLevel field)
            // so picking a Gore dropdown option in MP edits localObject, never liveObject directly.
            foreach (var nested in modType.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
            {
                bool hasGoreField = nested.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .Any(f => f.FieldType == goreEnumType);
                if (!hasGoreField) continue;
                foreach (var m in nested.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
                {
                    if (m.ReturnType == typeof(void) && m.GetParameters().Length == 0)
                    {
                        Track2SMF.Patch(m, typeof(FlourishCompat),
                            prefix: nameof(DoSettingsPrefix), finalizer: nameof(DoSettingsFinalizer),
                            label: "FlourishMod Gore dropdown lambda local swap");
                    }
                }
            }

            var stopMp = AccessTools.DeclaredMethod("Multiplayer.Client.Multiplayer:StopMultiplayer");
            if (stopMp != null)
                Track2SMF.Patch(stopMp, typeof(FlourishCompat), finalizer: nameof(StopMultiplayerFinalizer), label: "Flourish StopMultiplayer restore");

            SettingsSyncActive = true;
        }

        #endregion

        #region Pillar 1: UI Guard

        private static bool BlockInInterfacePrefix(ref object __result)
        {
            if (MP.IsInMultiplayer && MP.InInterface)
            {
                __result = null;
                return false;
            }
            return true;
        }

        #endregion

        #region Pillars 2 & 4: NowTick Isolation & Deterministic Tick Ordering

        private static void GameComponentUpdatePrefix(out int __state)
        {
            __state = MP.IsInMultiplayer ? (int)fNowTick.GetValue(null) : 0;
        }

        private static void GameComponentUpdateFinalizer(int __state)
        {
            if (MP.IsInMultiplayer)
                fNowTick.SetValue(null, __state);
        }

        private static void GameFinalizeInitPostfix()
        {
            if (!MP.IsInMultiplayer) return;
            fNowTick.SetValue(null, TribalsEraTick.FireClock());
            fDebugHoldT.SetValue(null, -1f);
        }

        private static void GameComponentTickPrefix()
        {
            if (!MP.IsInMultiplayer) return;
            fDebugHoldT.SetValue(null, -1f);
        }

        private static IEnumerable<CodeInstruction> GameComponentTickTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var list = new List<CodeInstruction>(instructions);
            var addRange = AccessTools.Method(typeof(List<Pawn>), nameof(List<Pawn>.AddRange), new[] { typeof(IEnumerable<Pawn>) });
            var sortMethod = AccessTools.Method(typeof(FlourishCompat), nameof(SortTickKeys));
            if (addRange == null || sortMethod == null || fTickKeys == null)
                return list;

            int hits = 0;
            var result = new List<CodeInstruction>(list.Count + 4);
            for (int i = 0; i < list.Count; i++)
            {
                var ci = list[i];
                result.Add(ci);
                if ((ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call) && Equals(ci.operand, addRange))
                {
                    hits++;
                    result.Add(new CodeInstruction(OpCodes.Ldarg_0));
                    result.Add(new CodeInstruction(OpCodes.Ldfld, fTickKeys));
                    result.Add(new CodeInstruction(OpCodes.Call, sortMethod));
                }
            }

            if (hits != 1)
            {
                Log.Warning(LogPrefix + "GameComponentTickTranspiler expected 1 tickKeys.AddRange call, found " + hits + "; leaving original IL intact.");
                return list;
            }
            return result;
        }

        private static readonly Comparison<Pawn> PawnIdComparison = (a, b) =>
            (a == null ? int.MaxValue : a.thingIDNumber).CompareTo(b == null ? int.MaxValue : b.thingIDNumber);

        public static void SortTickKeys(List<Pawn> keys)
        {
            if (!MP.IsInMultiplayer || keys == null || keys.Count <= 1)
                return;
            keys.Sort(PawnIdComparison);
        }

        #endregion

        #region Pillar 3: Deterministic DoGore

        private static bool DoGoreDeterministicPrefix(Pawn pawn, object a, object ev)
        {
            if (!MP.IsInMultiplayer)
                return true;

            if (pawn == null || pawn.Map == null || a == null || ev == null)
                return false;

            var settings = fModSettingsStatic.GetValue(null);
            if (settings != null && Convert.ToInt32(fGoreLevel.GetValue(settings)) == 0)
                return false;

            var partner = fAnimPartner.GetValue(a) as Pawn;
            Pawn anchor = (partner != null && partner.Spawned && !partner.Destroyed) ? partner : pawn;

            Vector3 pos = anchor.Position.ToVector3Shifted();
            var atObj = fEventAt.GetValue(ev);
            if (atObj is Vector2 at)
            {
                float angle = DeterministicForwardAngle(pawn, (Rot4)fAnimRotOwner.GetValue(a));
                float rad = angle * ((float)Math.PI / 180f);
                pos += new Vector3(Mathf.Sin(rad) * at.x * 0.3f, 0f, Mathf.Cos(rad) * at.x * 0.3f - at.y * 0.3f);
            }

            IntVec3 cell = pos.ToIntVec3();
            if (cell.InBounds(pawn.Map))
            {
                ThingDef bloodDef = (anchor.RaceProps != null && anchor.RaceProps.BloodDef != null)
                    ? anchor.RaceProps.BloodDef
                    : ThingDefOf.Filth_Blood;
                float scale = (float)fEventScale.GetValue(ev);
                int count = Mathf.Clamp(Mathf.RoundToInt(scale * 3f), 1, 6);
                Faction ownerFaction = ResolveMapPlayerFaction(pawn.Map, anchor, pawn);
                if (ownerFaction != null)
                {
                    FullCust3.Push(pawn.Map, ownerFaction);
                    try { FilthMaker.TryMakeFilth(cell, pawn.Map, bloodDef, count, FilthSourceFlags.None, true); }
                    finally { FullCust3.Pop(pawn.Map); }
                }
                else
                {
                    FilthMaker.TryMakeFilth(cell, pawn.Map, bloodDef, count, FilthSourceFlags.None, true);
                }
            }
            return false;
        }

        private static Faction ResolveMapPlayerFaction(Map map, Pawn primary, Pawn secondary)
        {
            if (primary?.Faction != null && primary.Faction.IsPlayer && !FullCust3.IsSpectator(primary.Faction))
                return primary.Faction;
            if (secondary?.Faction != null && secondary.Faction.IsPlayer && !FullCust3.IsSpectator(secondary.Faction))
                return secondary.Faction;
            if (map?.ParentFaction != null && map.ParentFaction.IsPlayer && !FullCust3.IsSpectator(map.ParentFaction))
                return map.ParentFaction;
            if (map?.mapPawns != null)
            {
                Faction lowestColonistFaction = null;
                var spawned = map.mapPawns.AllPawnsSpawned;
                for (int i = 0; i < spawned.Count; i++)
                {
                    Pawn sp = spawned[i];
                    if (sp == null || sp.RaceProps == null || !sp.RaceProps.Humanlike) continue;
                    Faction cf = sp.Faction;
                    if (cf != null && cf.IsPlayer && !FullCust3.IsSpectator(cf) && (lowestColonistFaction == null || cf.loadID < lowestColonistFaction.loadID))
                        lowestColonistFaction = cf;
                }
                if (lowestColonistFaction != null)
                    return lowestColonistFaction;
            }
            return FullCust3.LowestRealPlayer();
        }

        private static void PushExecFactionPrefix(Pawn attacker, Pawn victim, out Map __state)
        {
            __state = null;
            if (!MP.IsInMultiplayer || victim == null) return;
            Map map = victim.Map;
            if (map == null) return;
            Faction ownerFaction = ResolveMapPlayerFaction(map, victim, attacker);
            if (ownerFaction == null) return;
            FullCust3.Push(map, ownerFaction);
            __state = map;
        }

        private static void PopExecFactionFinalizer(Map __state)
        {
            if (__state != null)
                FullCust3.Pop(__state);
        }

        private static float DeterministicForwardAngle(Pawn pawn, Rot4 rotOwner)
        {
            if (pawn.stances != null && pawn.stances.curStance is Stance_Busy busy && !busy.neverAimWeapon && busy.focusTarg.IsValid)
            {
                IntVec3 targetCell = busy.focusTarg.HasThing
                    ? (busy.focusTarg.Thing.Spawned ? busy.focusTarg.Thing.Position : busy.focusTarg.Thing.PositionHeld)
                    : busy.focusTarg.Cell;
                if (targetCell.IsValid)
                {
                    Vector3 delta = targetCell.ToVector3Shifted() - pawn.Position.ToVector3Shifted();
                    if (delta.MagnitudeHorizontalSquared() > 0.001f)
                        return delta.AngleFlat();
                }
            }
            return rotOwner.AsAngle;
        }

        #endregion

        #region Pillar 5: Complete Static Cache Reset

        private static void ClearTracker(FieldInfo trackerField)
        {
            if (trackerField == null || fCooldownLastTick == null) return;
            var tracker = trackerField.GetValue(null);
            if (tracker != null)
                Track2SMF.ClearFieldCollection(fCooldownLastTick, tracker);
        }

        private static void ClearAllCaches()
        {
            ClearTracker(fNearMiss);
            Track2SMF.ClearFieldCollection(fDuelPairs);
            ClearTracker(fDuelCooldown);
            ClearTracker(fAttackerCooldown);
            ClearTracker(fClashCooldown);
            ClearTracker(fDodgeCooldown);
            Track2SMF.ClearFieldCollection(fFitUntil);
            Track2SMF.ClearFieldCollection(fWarmupArmed);

            fPendingAttacker?.SetValue(null, null);
            fPendingVictim?.SetValue(null, null);
            fPendingVerb?.SetValue(null, null);
            fPendingTicks?.SetValue(null, 0);
            fPendingQueuedTick?.SetValue(null, 0);
            fScriptedDamageInProgress?.SetValue(null, false);

            fLastImpactTick?.SetValue(null, -1);
            fLastImpactVictimId?.SetValue(null, -1);
            fLastImpactInstigatorId?.SetValue(null, -1);

            fAbsorbedTick?.SetValue(null, -1);
            fAbsorbedId?.SetValue(null, -1);

            fLastParryTick?.SetValue(null, -1);
            fLastParryDefenderId?.SetValue(null, -1);
            fLastParryAttackerId?.SetValue(null, -1);

            fLastShooter?.SetValue(null, null);
            fLastErrorDegrees?.SetValue(null, 0f);
            fLastAccTick?.SetValue(null, -999);
            fDestShooter?.SetValue(null, null);
            fDestTick?.SetValue(null, -999);

            if (fModEventsRegistry != null && fModEventInfoCooldown != null && fCooldownLastTick != null)
            {
                if (fModEventsRegistry.GetValue(null) is IDictionary reg)
                {
                    foreach (DictionaryEntry de in reg)
                    {
                        if (de.Value == null) continue;
                        var cd = fModEventInfoCooldown.GetValue(de.Value);
                        if (cd != null)
                            Track2SMF.ClearFieldCollection(fCooldownLastTick, cd);
                    }
                }
            }

            Track2SMF.ClearFieldCollection(fAurasStates);
            Track2SMF.ClearFieldCollection(fRecoilStates);
            Track2SMF.ClearFieldCollection(fTrailRibbons);
            Track2SMF.ClearFieldCollection(fProneHeld);
            Track2SMF.ClearFieldCollection(fWeaponSamples);

            FlourishSyncedSettings.Instance = null;
        }

        #endregion

        #region Pillar 6: Session-Synced Sim-Affecting FlourishSettings

        internal static bool EnsureSettingsSplit()
        {
            if (!SettingsSyncActive) return false;

            if (modInstance == null)
                modInstance = LoadedModManager.ModHandles.FirstOrDefault(m => m != null && m.GetType() == modType);
            if (modInstance == null) return false;

            if (liveObject == null)
                liveObject = fModSettingsStatic.GetValue(null) ?? mGetSettings.Invoke(modInstance, null);
            if (liveObject == null) return false;

            if (localObject == null)
            {
                localObject = Activator.CreateInstance(settingsType);
                mModPropSetter.Invoke(localObject, new object[] { modInstance });
                CopyAllFields(liveObject, localObject);
                lastLocalSim = ReadSimValues(localObject);
            }

            sessionActive = true;
            return true;
        }

        internal static void EndSettingsSplit()
        {
            if (!sessionActive) return;
            sessionActive = false;
            if (localObject != null && liveObject != null)
            {
                CopyAllFields(localObject, liveObject);
                fModSettingsStatic.SetValue(null, liveObject);
                if (modInstance != null)
                    fVerseModSettings.SetValue(modInstance, liveObject);
                try { mImpactSyncClaim?.Invoke(null, null); } catch { }
            }
            localObject = null;
            lastLocalSim = null;
        }

        internal static FlourishSimValues ReadLiveSimValues()
        {
            var src = fModSettingsStatic.GetValue(null);
            return src == null ? null : ReadSimValues(src);
        }

        internal static FlourishSimValues ReadSimValues(object settingsObj)
        {
            var v = new FlourishSimValues();
            for (int i = 0; i < simBoolFields.Length; i++)
                v.Bools[i] = (bool)simBoolFields[i].GetValue(settingsObj);
            v.GoreLevel = Convert.ToInt32(fGoreLevel.GetValue(settingsObj));
            v.ParryCooldownTicks = (int)fParryCooldownTicks.GetValue(settingsObj);
            for (int i = 0; i < simFloatFields.Length; i++)
                v.Floats[i] = (float)simFloatFields[i].GetValue(settingsObj);

            v.DisabledAnims.Clear();
            if (fDisabledAnims.GetValue(settingsObj) is HashSet<string> hs)
            {
                var sorted = hs.Where(s => s != null).OrderBy(s => s, StringComparer.Ordinal).ToList();
                v.DisabledAnims.AddRange(sorted);
            }

            v.WeightKeys.Clear();
            v.WeightVals.Clear();
            if (fAnimWeights.GetValue(settingsObj) is Dictionary<string, float> dict)
            {
                foreach (var kv in dict.Where(k => k.Key != null).OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    v.WeightKeys.Add(kv.Key);
                    v.WeightVals.Add(kv.Value);
                }
            }
            return v;
        }

        internal static void ApplySimValuesToLive(FlourishSimValues v)
        {
            if (liveObject == null || v == null) return;
            for (int i = 0; i < simBoolFields.Length; i++)
                simBoolFields[i].SetValue(liveObject, v.Bools[i]);
            fGoreLevel.SetValue(liveObject, Enum.ToObject(goreEnumType, v.GoreLevel));
            fParryCooldownTicks.SetValue(liveObject, v.ParryCooldownTicks);
            for (int i = 0; i < simFloatFields.Length; i++)
                simFloatFields[i].SetValue(liveObject, v.Floats[i]);

            if (fDisabledAnims.GetValue(liveObject) is HashSet<string> hs)
            {
                hs.Clear();
                for (int i = 0; i < v.DisabledAnims.Count; i++)
                    if (v.DisabledAnims[i] != null) hs.Add(v.DisabledAnims[i]);
            }
            else
            {
                fDisabledAnims.SetValue(liveObject, new HashSet<string>(v.DisabledAnims.Where(s => s != null)));
            }

            if (fAnimWeights.GetValue(liveObject) is Dictionary<string, float> dict)
            {
                dict.Clear();
                int n = Math.Min(v.WeightKeys.Count, v.WeightVals.Count);
                for (int i = 0; i < n; i++)
                    if (v.WeightKeys[i] != null) dict[v.WeightKeys[i]] = v.WeightVals[i];
            }
            else
            {
                var d = new Dictionary<string, float>();
                int n = Math.Min(v.WeightKeys.Count, v.WeightVals.Count);
                for (int i = 0; i < n; i++)
                    if (v.WeightKeys[i] != null) d[v.WeightKeys[i]] = v.WeightVals[i];
                fAnimWeights.SetValue(liveObject, d);
            }

            try { mImpactSyncClaim?.Invoke(null, null); } catch { }
        }

        private static void CopyVisualFields(object fromObj, object toObj)
        {
            if (fromObj == null || toObj == null) return;
            for (int i = 0; i < visualFields.Length; i++)
                visualFields[i].SetValue(toObj, visualFields[i].GetValue(fromObj));
        }

        private static void CopyAllFields(object fromObj, object toObj)
        {
            var sim = ReadSimValues(fromObj);
            for (int i = 0; i < simBoolFields.Length; i++)
                simBoolFields[i].SetValue(toObj, sim.Bools[i]);
            fGoreLevel.SetValue(toObj, Enum.ToObject(goreEnumType, sim.GoreLevel));
            fParryCooldownTicks.SetValue(toObj, sim.ParryCooldownTicks);
            for (int i = 0; i < simFloatFields.Length; i++)
                simFloatFields[i].SetValue(toObj, sim.Floats[i]);

            var hs = new HashSet<string>(sim.DisabledAnims);
            fDisabledAnims.SetValue(toObj, hs);
            var d = new Dictionary<string, float>();
            int n = Math.Min(sim.WeightKeys.Count, sim.WeightVals.Count);
            for (int i = 0; i < n; i++) d[sim.WeightKeys[i]] = sim.WeightVals[i];
            fAnimWeights.SetValue(toObj, d);

            CopyVisualFields(fromObj, toObj);
        }

        private static void DoSettingsPrefix(out object __state)
        {
            __state = null;
            if (!sessionActive || localObject == null) return;
            var cur = fModSettingsStatic.GetValue(null);
            if (ReferenceEquals(cur, localObject)) return;
            __state = cur;
            fModSettingsStatic.SetValue(null, localObject);
        }

        private static void DoSettingsFinalizer(object __state)
        {
            if (__state != null)
                fModSettingsStatic.SetValue(null, __state);
        }

        private struct WriteSwapState
        {
            public bool Swapped;
            public object PrevStatic;
            public object PrevModField;
        }

        private static void WriteSettingsPrefix(Verse.Mod __instance, out WriteSwapState __state)
        {
            __state = default;
            if (!sessionActive || localObject == null || __instance == null) return;
            __state.Swapped = true;
            __state.PrevStatic = fModSettingsStatic.GetValue(null);
            __state.PrevModField = fVerseModSettings.GetValue(__instance);
            fModSettingsStatic.SetValue(null, localObject);
            fVerseModSettings.SetValue(__instance, localObject);
        }

        private static void WriteSettingsFinalizer(Verse.Mod __instance, WriteSwapState __state, Exception __exception)
        {
            if (__state.Swapped)
            {
                if (__state.PrevStatic != null) fModSettingsStatic.SetValue(null, __state.PrevStatic);
                if (__instance != null && __state.PrevModField != null) fVerseModSettings.SetValue(__instance, __state.PrevModField);
                // Re-sync ImpactPack against the restored live session settings (WriteSettings called SyncClaim on localObject).
                try { mImpactSyncClaim?.Invoke(null, null); } catch { }
            }

            if (__exception != null || !SettingsSyncActive || Current.Game == null)
                return;

            var comp = FlourishSyncedSettings.Instance;
            if (!MP.IsInMultiplayer)
            {
                EndSettingsSplit();
                comp?.CaptureFromLive();
                return;
            }

            if (!sessionActive || localObject == null || liveObject == null)
                return;

            // Always apply this player's local visual/UI preferences immediately (safe, non-sim).
            CopyVisualFields(localObject, liveObject);

            if (!MP.InInterface || comp == null)
                return;

            var nowLocal = ReadSimValues(localObject);
            bool[] changedMask = nowLocal.ChangedMask(lastLocalSim);
            if (changedMask == null)
                return;

            lastLocalSim = nowLocal.Clone();

            var preview = comp.Values.Clone();
            if (!preview.MergeFrom(nowLocal, changedMask))
                return;

            if (nowLocal.EstimateCommandBytes() > MaxSyncCommandBytes)
            {
                Log.Warning(LogPrefix + "per-animation settings too large to sync; session keeps current values.");
                Messages.Message("[MPCompat] Flourish settings are too large to share; session keeps current settings.",
                    MessageTypeDefOf.RejectInput, false);
                return;
            }

            SyncedSetSettings(
                (bool[])nowLocal.Bools.Clone(),
                new[] { nowLocal.GoreLevel, nowLocal.ParryCooldownTicks },
                (float[])nowLocal.Floats.Clone(),
                nowLocal.DisabledAnims.ToArray(),
                nowLocal.WeightKeys.ToArray(),
                nowLocal.WeightVals.ToArray(),
                changedMask);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SyncedSetSettings(
            bool[] bools,
            int[] ints,
            float[] floats,
            string[] disabledAnims,
            string[] weightKeys,
            float[] weightVals,
            bool[] changedMask)
        {
            var comp = FlourishSyncedSettings.Instance;
            if (!SettingsSyncActive || comp == null)
                return;

            if (bools.Length != FlourishSimValues.BoolNames.Length ||
                ints.Length != 2 ||
                floats.Length != FlourishSimValues.FloatNames.Length ||
                weightKeys.Length != weightVals.Length ||
                changedMask.Length != FlourishSimValues.MaskCount)
            {
                Log.Warning(LogPrefix + "received mismatched Flourish settings payload, ignored.");
                return;
            }

            var incoming = FlourishSimValues.FromArrays(bools, ints, floats, disabledAnims, weightKeys, weightVals);
            bool changed = comp.Values.MergeFrom(incoming, changedMask);
            comp.Captured = true;
            comp.ActivateSession(true);

            if (changed)
                Messages.Message("[MPCompat] Flourish session settings updated: " + comp.Values.ShortSummary(),
                    MessageTypeDefOf.NeutralEvent, false);
        }

        private static void StopMultiplayerFinalizer()
        {
            try
            {
                if (!MP.IsInMultiplayer)
                {
                    FlourishSyncedSettings.Instance = null;
                    EndSettingsSplit();
                }
            }
            catch (Exception e)
            {
                Log.Warning(LogPrefix + "StopMultiplayer restore failed: " + e.Message);
            }
        }

        #endregion
    }

    public sealed class FlourishSyncedSettings : GameComponent
    {
        internal static FlourishSyncedSettings Instance;

        internal bool Captured;
        internal readonly FlourishSimValues Values = FlourishSimValues.PristineDefaults();

        public FlourishSyncedSettings(Game game)
        {
        }

        public override void FinalizeInit()
        {
            base.FinalizeInit();
            if (!FlourishCompat.SettingsSyncActive)
                return;

            Instance = this;

            if (!MP.IsInMultiplayer)
            {
                FlourishCompat.EndSettingsSplit();
                CaptureFromLive();
                return;
            }

            if (!Captured)
            {
                Values.CopyFrom(FlourishSimValues.PristineDefaults());
                Captured = true;
                Log.Message("[MPCompat - Flourish] no saved session settings in this MP save; using Flourish defaults on every PC (Gore=Dismember, Executions=ON, Duels=ON, CastWindup=ON).");
            }

            ActivateSession(true);
        }

        public override void ExposeData()
        {
            base.ExposeData();
            if (!FlourishCompat.SettingsSyncActive && Scribe.mode == LoadSaveMode.Saving)
                return;

            Scribe_Values.Look(ref Captured, "captured", false);
            if (Captured || Scribe.mode == LoadSaveMode.LoadingVars)
                Values.Expose();

            if (Scribe.mode == LoadSaveMode.LoadingVars && Captured && FlourishCompat.SettingsSyncActive && MP.IsInMultiplayer)
            {
                Instance = this;
                ActivateSession(false);
            }
        }

        internal void CaptureFromLive()
        {
            if (!FlourishCompat.SettingsSyncActive) return;
            var live = FlourishCompat.ReadLiveSimValues();
            if (live == null) return;
            Values.CopyFrom(live);
            Captured = true;
        }

        internal void ActivateSession(bool log)
        {
            if (!FlourishCompat.SettingsSyncActive) return;
            if (!FlourishCompat.EnsureSettingsSplit())
            {
                Log.Warning("[MPCompat - Flourish] could not split FlourishMod.Settings; session settings stay local.");
                return;
            }

            FlourishCompat.ApplySimValuesToLive(Values);
            if (log)
                Log.Message("[MPCompat - Flourish] session settings active: " + Values.ShortSummary());
        }
    }

    internal sealed class FlourishSimValues
    {
        internal static readonly string[] BoolNames =
        {
            "animationsEnabled",
            "flinchEnabled",
            "executionsEnabled",
            "duelsEnabled",
            "abilityAnimsEnabled",
            "abilityIntensityScaling",
            "castWindupEnabled",
            "flourishOwnsMelee",
            "impactReactions",
            "proneStance",
        };

        internal static readonly string[] FloatNames =
        {
            "executionChance",
            "duelChance",
            "dismemberChance",
            "playbackSpeed",
            "castWindupFactor",
            "parryChance",
            "nearMissChance",
            "heavyHitThreshold",
        };

        internal static readonly string[] VisualNames =
        {
            "handsEnabled",
            "shakeEnabled",
            "shakeIntensity",
            "impactShakeIntensity",
            "bodyMotionEnabled",
            "groundEffectsEnabled",
            "tracersEnabled",
            "muzzleFlashEnabled",
            "muzzleAnchorEnabled",
            "combatTextEnabled",
            "combatTextWithBubbles",
            "recoilIntensity",
            "rootMotionIntensity",
            "aimDisciplineDegrees",
            "labelsFollowPawn",
            "renderTakeover",
            "aurasEnabled",
            "auraBrightness",
            "auraLingerCooldown",
            "debugLogging",
        };

        // Mask layout: [0..BoolNames.Length-1] bools, [+0] GoreLevel, [+1] ParryCooldownTicks,
        // [next FloatNames.Length] floats, [+0] DisabledAnims, [+1] AnimWeights.
        internal static readonly int MaskCount = BoolNames.Length + 2 + FloatNames.Length + 2;

        internal readonly bool[] Bools = new bool[BoolNames.Length];
        internal int GoreLevel = 2;
        internal int ParryCooldownTicks = 45;
        internal readonly float[] Floats = new float[FloatNames.Length];
        internal List<string> DisabledAnims = new List<string>();
        internal List<string> WeightKeys = new List<string>();
        internal List<float> WeightVals = new List<float>();

        internal static FlourishSimValues PristineDefaults()
        {
            var v = new FlourishSimValues();
            for (int i = 0; i < v.Bools.Length; i++) v.Bools[i] = true;
            v.GoreLevel = 2; // GoreLevel.Dismember
            v.ParryCooldownTicks = 45;
            v.Floats[0] = 0.35f; // executionChance
            v.Floats[1] = 0.5f;  // duelChance
            v.Floats[2] = 0.5f;  // dismemberChance
            v.Floats[3] = 1f;    // playbackSpeed
            v.Floats[4] = 1f;    // castWindupFactor
            v.Floats[5] = 0.85f; // parryChance
            v.Floats[6] = 0.5f;  // nearMissChance
            v.Floats[7] = 18f;   // heavyHitThreshold
            return v;
        }

        internal static FlourishSimValues FromArrays(
            bool[] bools, int[] ints, float[] floats,
            string[] disabledAnims, string[] weightKeys, float[] weightVals)
        {
            var v = new FlourishSimValues();
            Array.Copy(bools, v.Bools, v.Bools.Length);
            v.GoreLevel = ints[0];
            v.ParryCooldownTicks = ints[1];
            Array.Copy(floats, v.Floats, v.Floats.Length);
            v.DisabledAnims = new List<string>(disabledAnims.Where(s => s != null).OrderBy(s => s, StringComparer.Ordinal));
            var pairs = new List<KeyValuePair<string, float>>(weightKeys.Length);
            for (int i = 0; i < weightKeys.Length; i++)
                if (weightKeys[i] != null) pairs.Add(new KeyValuePair<string, float>(weightKeys[i], weightVals[i]));
            pairs.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            v.WeightKeys = new List<string>(pairs.Count);
            v.WeightVals = new List<float>(pairs.Count);
            for (int i = 0; i < pairs.Count; i++)
            {
                v.WeightKeys.Add(pairs[i].Key);
                v.WeightVals.Add(pairs[i].Value);
            }
            return v;
        }

        internal FlourishSimValues Clone()
        {
            var c = new FlourishSimValues();
            c.CopyFrom(this);
            return c;
        }

        internal void CopyFrom(FlourishSimValues src)
        {
            Array.Copy(src.Bools, Bools, Bools.Length);
            GoreLevel = src.GoreLevel;
            ParryCooldownTicks = src.ParryCooldownTicks;
            Array.Copy(src.Floats, Floats, Floats.Length);
            DisabledAnims = new List<string>(src.DisabledAnims);
            WeightKeys = new List<string>(src.WeightKeys);
            WeightVals = new List<float>(src.WeightVals);
        }

        internal bool[] ChangedMask(FlourishSimValues prev)
        {
            var mask = new bool[MaskCount];
            if (prev == null)
            {
                for (int i = 0; i < mask.Length; i++) mask[i] = true;
                return mask;
            }

            bool any = false;
            int idx = 0;
            for (int i = 0; i < Bools.Length; i++, idx++)
            {
                if (Bools[i] != prev.Bools[i]) { mask[idx] = true; any = true; }
            }
            if (GoreLevel != prev.GoreLevel) { mask[idx] = true; any = true; }
            idx++;
            if (ParryCooldownTicks != prev.ParryCooldownTicks) { mask[idx] = true; any = true; }
            idx++;
            for (int i = 0; i < Floats.Length; i++, idx++)
            {
                if (BitConverter.SingleToInt32Bits(Floats[i]) != BitConverter.SingleToInt32Bits(prev.Floats[i]))
                {
                    mask[idx] = true;
                    any = true;
                }
            }
            if (!ListsEqual(DisabledAnims, prev.DisabledAnims)) { mask[idx] = true; any = true; }
            idx++;
            if (!WeightsEqual(WeightKeys, WeightVals, prev.WeightKeys, prev.WeightVals)) { mask[idx] = true; any = true; }
            return any ? mask : null;
        }

        internal bool MergeFrom(FlourishSimValues incoming, bool[] mask)
        {
            if (incoming == null || mask == null || mask.Length != MaskCount) return false;
            bool changed = false;
            int idx = 0;
            for (int i = 0; i < Bools.Length; i++, idx++)
            {
                if (mask[idx] && Bools[i] != incoming.Bools[i]) { Bools[i] = incoming.Bools[i]; changed = true; }
            }
            if (mask[idx] && GoreLevel != incoming.GoreLevel) { GoreLevel = incoming.GoreLevel; changed = true; }
            idx++;
            if (mask[idx] && ParryCooldownTicks != incoming.ParryCooldownTicks) { ParryCooldownTicks = incoming.ParryCooldownTicks; changed = true; }
            idx++;
            for (int i = 0; i < Floats.Length; i++, idx++)
            {
                if (mask[idx] && BitConverter.SingleToInt32Bits(Floats[i]) != BitConverter.SingleToInt32Bits(incoming.Floats[i]))
                {
                    Floats[i] = incoming.Floats[i];
                    changed = true;
                }
            }
            if (mask[idx] && !ListsEqual(DisabledAnims, incoming.DisabledAnims))
            {
                DisabledAnims = new List<string>(incoming.DisabledAnims);
                changed = true;
            }
            idx++;
            if (mask[idx] && !WeightsEqual(WeightKeys, WeightVals, incoming.WeightKeys, incoming.WeightVals))
            {
                WeightKeys = new List<string>(incoming.WeightKeys);
                WeightVals = new List<float>(incoming.WeightVals);
                changed = true;
            }
            return changed;
        }

        private static bool ListsEqual(List<string> a, List<string> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
            return true;
        }

        private static bool WeightsEqual(List<string> ak, List<float> av, List<string> bk, List<float> bv)
        {
            if (ak.Count != bk.Count || av.Count != bv.Count) return false;
            for (int i = 0; i < ak.Count; i++)
            {
                if (!string.Equals(ak[i], bk[i], StringComparison.Ordinal)) return false;
                if (BitConverter.SingleToInt32Bits(av[i]) != BitConverter.SingleToInt32Bits(bv[i])) return false;
            }
            return true;
        }

        internal bool EqualsValues(FlourishSimValues other)
        {
            if (other == null) return false;
            if (GoreLevel != other.GoreLevel || ParryCooldownTicks != other.ParryCooldownTicks) return false;
            for (int i = 0; i < Bools.Length; i++)
                if (Bools[i] != other.Bools[i]) return false;
            for (int i = 0; i < Floats.Length; i++)
                if (BitConverter.SingleToInt32Bits(Floats[i]) != BitConverter.SingleToInt32Bits(other.Floats[i])) return false;
            if (!ListsEqual(DisabledAnims, other.DisabledAnims)) return false;
            if (!WeightsEqual(WeightKeys, WeightVals, other.WeightKeys, other.WeightVals)) return false;
            return true;
        }

        internal void Expose()
        {
            var def = PristineDefaults();
            for (int i = 0; i < BoolNames.Length; i++)
                Scribe_Values.Look(ref Bools[i], "b_" + BoolNames[i], def.Bools[i]);
            Scribe_Values.Look(ref GoreLevel, "i_goreLevel", def.GoreLevel);
            Scribe_Values.Look(ref ParryCooldownTicks, "i_parryCooldownTicks", def.ParryCooldownTicks);
            for (int i = 0; i < FloatNames.Length; i++)
                Scribe_Values.Look(ref Floats[i], "f_" + FloatNames[i], def.Floats[i]);
            Scribe_Collections.Look(ref DisabledAnims, "disabledAnims", LookMode.Value);
            Scribe_Collections.Look(ref WeightKeys, "weightKeys", LookMode.Value);
            Scribe_Collections.Look(ref WeightVals, "weightVals", LookMode.Value);
            if (Scribe.mode == LoadSaveMode.LoadingVars || Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                if (DisabledAnims == null) DisabledAnims = new List<string>();
                if (WeightKeys == null) WeightKeys = new List<string>();
                if (WeightVals == null) WeightVals = new List<float>();
            }
        }

        internal int EstimateCommandBytes()
        {
            int bytes = 128;
            for (int i = 0; i < DisabledAnims.Count; i++)
                bytes += 4 + (DisabledAnims[i]?.Length ?? 0) * 2;
            for (int i = 0; i < WeightKeys.Count; i++)
                bytes += 8 + (WeightKeys[i]?.Length ?? 0) * 2;
            return bytes;
        }

        internal string ShortSummary()
        {
            string gore = GoreLevel == 0 ? "None" : (GoreLevel == 1 ? "Blood" : "Dismember");
            return $"anims={Bools[0]} gore={gore}({Floats[2]:0.00}) exec={Bools[2]}({Floats[0]:0.00}) duels={Bools[3]}({Floats[1]:0.00}) windup={Bools[6]}({Floats[4]:0.00}) speed={Floats[3]:0.00} disabled={DisabledAnims.Count} weights={WeightKeys.Count}";
        }
    }
}
