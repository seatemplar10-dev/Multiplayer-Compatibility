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
using Verse.Sound;

namespace Multiplayer.Compat
{
    // =========================================================================
    // Field v2 Port of Vlad's Compat_MP17 (26 Dec 2026 — audited by Neon + Claude Opus 5.6 High)
    // Owns all third-party co-op fixes inside MPCompat17 so Compat_MP17 can retire cleanly:
    //   1. World-tick spectator letters (hardened: InInterface guard + plain-only cloning)
    //   2. Cyanobot's Genes (12 auto-psyphon entries + metamorphosis owner context)
    //   3. Worksites Expanded (WorkSiteRevengeTracker owner routing)
    //   4. More Birds - Doves (Pigeons send, owner window finalizer, map-tick answer, return owner)
    //   5. Map Vehicles - Ocean Expansion (Zone_FishingOnVehicle fishing toggle only; book stays in Field1wMapVehiclesOcean)
    //   6. Chimera Creation (CompTransformItem.TransformItem sync)
    //   7. Cryogenic Tank (EnterTank sync + adjacency check + owner window finalizer)
    //   8. Warcasket Rework (11 hangar & gear-drop orders)
    //   9. Titan Vehicles (4 orders: shield, boost, secondary ammo, cargo with VF session guard)
    //  10. RimSiege 2.0 (6 letter orders + world tick per-owner debtor routing)
    // (VFE Classical already covered by Field1xVfeClassicalSenatorGuard.)
    // =========================================================================

    /// <summary>
    /// Persisted co-op state shared across peers & joiners for Pigeons and RimSiege 2.0.
    /// </summary>
    public sealed class FieldV2CoopState : GameComponent
    {
        public List<Pawn> pigeonsWaiting = new List<Pawn>();
        public Dictionary<int, int> siegeComeback = new Dictionary<int, int>();
        public Dictionary<int, int> siegeVengeance = new Dictionary<int, int>();

        public FieldV2CoopState(Game game)
        {
        }

        internal static FieldV2CoopState Of() => Current.Game?.GetComponent<FieldV2CoopState>();

        public override void ExposeData()
        {
            Scribe_Collections.Look(ref pigeonsWaiting, "pigeonsWaiting", LookMode.Reference);
            Scribe_Collections.Look(ref siegeComeback, "siegeComeback", LookMode.Value, LookMode.Value);
            Scribe_Collections.Look(ref siegeVengeance, "siegeVengeance", LookMode.Value, LookMode.Value);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                pigeonsWaiting ??= new List<Pawn>();
                pigeonsWaiting.RemoveAll(p => p == null);
                siegeComeback ??= new Dictionary<int, int>();
                siegeVengeance ??= new Dictionary<int, int>();
            }
        }
    }

    internal static class FieldV2CoopHelpers
    {
        private static MethodInfo pushFaction;
        private static MethodInfo popFaction;
        private static bool factionMethodsLooked;
        private static bool compatMp17Checked;
        private static bool compatMp17Present;
        private static bool sessionWarned;

        internal static bool IsCompatMp17Loaded()
        {
            if (!compatMp17Checked)
            {
                compatMp17Checked = true;
                compatMp17Present = AccessTools.TypeByName("AresMP17.Startup") != null;
                if (compatMp17Present)
                    Log.Warning("[MPCompat - FieldV2] Legacy Compat_MP17 (AresMP17) is still active; skipping FieldV2 ports to avoid double-patching.");
            }
            return compatMp17Present;
        }

        internal static bool Clicked => MP.IsInMultiplayer && MP.InInterface;

        internal static bool IsRealPlayer(Faction faction)
            => faction != null && faction.def.isPlayer && !FullCust3.IsSpectator(faction);

        internal static List<Faction> RealPlayers()
        {
            List<Faction> players = Find.FactionManager.AllFactionsListForReading.FindAll(IsRealPlayer);
            players.Sort((a, b) => a.loadID.CompareTo(b.loadID));
            return players;
        }

        internal static bool Owns(Thing thing)
            => thing != null && !thing.Destroyed && thing.Faction == Faction.OfPlayer;

        internal static Map Home(Faction faction)
            => Find.Maps.Find(m => m.ParentFaction == faction && m.Parent is Settlement)
               ?? Find.Maps.Find(m => m.ParentFaction == faction);

        private static void EnsureFactionMethods()
        {
            if (factionMethodsLooked) return;
            factionMethodsLooked = true;
            Type factionsType = AccessTools.TypeByName("Multiplayer.Client.Factions.FactionExtensions");
            if (factionsType != null)
            {
                pushFaction = AccessTools.Method(factionsType, "PushFaction", new[] { typeof(Map), typeof(Faction), typeof(bool) });
                popFaction = AccessTools.Method(factionsType, "PopFaction", new[] { typeof(Map) });
            }
        }

        internal static Scope Enter(Map map, Faction faction)
        {
            if (!MP.IsInMultiplayer || !IsRealPlayer(faction))
                return null;
            EnsureFactionMethods();
            if (pushFaction == null || popFaction == null)
                return null;
            if (map != null && !Find.Maps.Contains(map))
                map = null;
            pushFaction.Invoke(null, new object[] { map, faction, false });
            return new Scope(map);
        }

        internal sealed class Scope
        {
            private readonly Map map;
            internal Scope(Map map) => this.map = map;
            internal void Leave() => popFaction?.Invoke(null, new object[] { map });
        }

        internal static void RegisterSynced(Type owner, string name)
        {
            MethodInfo method = AccessTools.DeclaredMethod(owner, name)
                ?? throw new MissingMethodException(owner.Name, name);
            MP.RegisterSyncMethod(method).CancelIfAnyArgNull();
        }

        internal static MethodInfo FindSingleCompiled(Type type, string words, Type returns, params Type[] parameters)
        {
            List<MethodInfo> found = AccessTools.GetDeclaredMethods(type).FindAll(m =>
                m.Name.Contains(words)
                && m.ReturnType == returns
                && Array.ConvertAll(m.GetParameters(), p => p.ParameterType).AsSpan().SequenceEqual(parameters));
            return found.Count == 1
                ? found[0]
                : throw new MissingMethodException(type.Name, $"{words} ({found.Count} found)");
        }

        internal static bool HasOpenVehicleCargoSession(Map map)
        {
            if (!MP.IsInMultiplayer || map == null)
                return false;
            try
            {
                ISessionManager manager = MP.GetLocalSessionManager(map);
                IReadOnlyList<Session> sessions = manager?.AllSessions;
                if (sessions == null)
                    return false;
                for (int i = 0; i < sessions.Count; i++)
                {
                    if (sessions[i] != null && sessions[i].GetType().Name == "LoadVehicleCargoSession")
                        return true;
                }
            }
            catch (Exception ex)
            {
                if (!sessionWarned)
                {
                    sessionWarned = true;
                    Log.Warning("[MPCompat - TitanVehicles] Failed to inspect local SessionManager for LoadVehicleCargoSession: " + ex.Message);
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Ensures a window opened during a tick stays only on its owner's screen.
    /// Uses a Finalizer (not Postfix) so an exception never leaves a foreign window open.
    /// </summary>
    internal static class FieldV2OwnersWindow
    {
        internal static void Before(out List<Window> __state)
        {
            __state = MP.IsInMultiplayer && Find.WindowStack != null
                ? new List<Window>(Find.WindowStack.Windows)
                : null;
        }

        internal static Exception AfterAbilityFinalizer(AbilityComp __instance, List<Window> __state, Exception __exception)
        {
            Keep(__instance?.parent?.pawn?.Faction, __state);
            return __exception;
        }

        internal static void Keep(Faction owner, List<Window> before)
        {
            if (before == null || Find.WindowStack == null || MP.RealPlayerFaction == owner)
                return;
            foreach (Window opened in new List<Window>(Find.WindowStack.Windows))
            {
                if (!before.Contains(opened))
                    Find.WindowStack.TryRemove(opened, false);
            }
        }
    }

    // =========================================================================
    // 1. World-tick spectator letters (hardened per Claude Opus 5.6 High audit)
    // =========================================================================
    internal static class FieldV2WorldTickLetters
    {
        private const string Tag = "[MPCompat - WorldTickLetters] ";
        private static readonly MethodInfo memberwiseClone = AccessTools.Method(typeof(object), "MemberwiseClone");
        private static bool installed;

        internal static void Install(Harmony harmony)
        {
            if (installed || harmony == null || FieldV2CoopHelpers.IsCompatMp17Loaded()) return;
            installed = true;
            try
            {
                MethodInfo receive = AccessTools.DeclaredMethod(
                    typeof(LetterStack),
                    nameof(LetterStack.ReceiveLetter),
                    new[] { typeof(Letter), typeof(string), typeof(int), typeof(bool) });
                if (receive == null || memberwiseClone == null)
                {
                    Log.Warning(Tag + "LetterStack.ReceiveLetter or MemberwiseClone not found; skipped.");
                    return;
                }
                harmony.Patch(receive, postfix: new HarmonyMethod(typeof(FieldV2WorldTickLetters), nameof(Route))
                {
                    priority = Priority.Last,
                    after = new[] { "multiplayer" }
                });
                Log.Message(Tag + "Installed spectator world-tick letter router.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void Route(LetterStack __instance, Letter let, bool playSound)
        {
            // Never run from interface code (prevents spectator client UI consuming GetNextLetterID locally).
            if (!MP.IsInMultiplayer || MP.InInterface || let == null || !FullCust3.IsSpectator(Faction.OfPlayer))
                return;

            Archive nobodys = Find.Archive;
            if (nobodys == null || !nobodys.Contains(let))
                return;

            List<Faction> recipients = Recipients(let);
            if (recipients.Count == 0)
                return;

            // Only plain letters (StandardLetter, DeathLetter, NewQuestLetter) may be cloned to multiple players.
            // Any choice/custom letter with multiple candidate recipients goes to one deterministic player (lowest loadID)
            // so the same choice can never execute twice across two cloned copies.
            if (recipients.Count > 1 && !LetterArchiveDeterminism.IsPlainLetter(let))
                recipients = new List<Faction> { recipients[0] };

            nobodys.Remove(let);
            __instance.letters.Remove(let);

            for (int i = 0; i < recipients.Count; i++)
            {
                Letter own = let;
                if (i > 0)
                {
                    own = (Letter)memberwiseClone.Invoke(let, null);
                    own.ID = Find.UniqueIDsManager.GetNextLetterID();
                    own.lookTargets = let.lookTargets == null
                        ? null
                        : new LookTargets(new List<GlobalTargetInfo>(let.lookTargets.targets));
                }

                FieldV2CoopHelpers.Scope scope = FieldV2CoopHelpers.Enter(null, recipients[i]);
                try
                {
                    Find.Archive.Add(own);
                }
                finally
                {
                    scope?.Leave();
                }

                if (MP.RealPlayerFaction == recipients[i])
                {
                    __instance.letters.Add(own);
                    if (playSound)
                        own.def.arriveSound.PlayOneShotOnCamera();
                }
            }
        }

        private static List<Faction> Recipients(Letter let)
        {
            List<Faction> about = new List<Faction>();
            if (let.lookTargets != null)
            {
                foreach (GlobalTargetInfo target in let.lookTargets.targets)
                {
                    Faction owner = Owner(target);
                    if (owner != null && !about.Contains(owner))
                        about.Add(owner);
                }
            }
            about.Sort((a, b) => a.loadID.CompareTo(b.loadID));
            return about.Count > 0 ? about : FieldV2CoopHelpers.RealPlayers();
        }

        private static Faction Owner(GlobalTargetInfo target)
        {
            Faction[] claims =
            {
                target.Thing?.Faction,
                target.WorldObject?.Faction,
                (target.Thing?.MapHeld ?? target.Map)?.ParentFaction
            };
            return Array.Find(claims, FieldV2CoopHelpers.IsRealPlayer);
        }
    }

    // =========================================================================
    // 2. Cyanobot's Genes (cyanobot.cyanobotsgenes)
    // =========================================================================
    [MpCompatFor("cyanobot.cyanobotsgenes")]
    public class FieldV2CyanobotsGenes
    {
        private const string Tag = "[MPCompat - CyanobotsGenes] ";
        private const int ExpectedEntries = 12;

        private static MethodInfo[] choices;
        private static ConstructorInfo gizmoCtor;
        private static FieldInfo pawnField;
        private static MethodInfo getPsyphonGene;

        public FieldV2CyanobotsGenes(ModContentPack mod)
        {
            if (FieldV2CoopHelpers.IsCompatMp17Loaded()) return;
            try
            {
                Type gizmoType = AccessTools.TypeByName("CyanobotsGenes.Gizmo_AutoPsyphon");
                Type utilType = AccessTools.TypeByName("CyanobotsGenes.PsyphonUtility");
                Type metaType = AccessTools.TypeByName("CyanobotsGenes.Gene_Metamorphosis");
                if (gizmoType == null || utilType == null || metaType == null)
                {
                    Log.Warning(Tag + "Expected types not found; skipped.");
                    return;
                }

                const string prefix = "<ProcessInput>b__";
                List<MethodInfo> found = AccessTools.GetDeclaredMethods(gizmoType)
                    .FindAll(m => m.Name.StartsWith(prefix, StringComparison.Ordinal)
                                  && m.ReturnType == typeof(void)
                                  && m.GetParameters().Length == 0);
                if (found.Count != ExpectedEntries)
                {
                    Log.Warning($"{Tag}Expected {ExpectedEntries} auto-psyphon entries, found {found.Count}; skipped.");
                    return;
                }
                found.Sort((a, b) => ParseTrailingNumber(a.Name).CompareTo(ParseTrailingNumber(b.Name)));
                choices = found.ToArray();
                gizmoCtor = AccessTools.DeclaredConstructor(gizmoType, new[] { typeof(Pawn) });
                pawnField = AccessTools.Field(gizmoType, "pawn");
                getPsyphonGene = AccessTools.DeclaredMethod(utilType, "GetPsyphonGene", new[] { typeof(Pawn) });
                MethodInfo metamorphose = AccessTools.DeclaredMethod(metaType, "Metamorphose", Type.EmptyTypes);
                if (gizmoCtor == null || pawnField == null || getPsyphonGene == null || metamorphose == null)
                {
                    Log.Warning(Tag + "Expected members not found; skipped.");
                    return;
                }

                FieldV2CoopHelpers.RegisterSynced(typeof(FieldV2CyanobotsGenes), nameof(SetAutoPsyphon));
                var preChoose = new HarmonyMethod(typeof(FieldV2CyanobotsGenes), nameof(PreChoose));
                foreach (MethodInfo choice in choices)
                    MpCompat.harmony.Patch(choice, prefix: preChoose);

                MpCompat.harmony.Patch(
                    metamorphose,
                    prefix: new HarmonyMethod(typeof(FieldV2CyanobotsGenes), nameof(PreAsOwner)),
                    finalizer: new HarmonyMethod(typeof(FieldV2CyanobotsGenes), nameof(FinLeaveOwner)));

                Log.Message(Tag + "Installed AutoPsyphon sync (12 entries) and Metamorphosis owner routing.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static int ParseTrailingNumber(string name)
            => int.Parse(name.Substring(name.LastIndexOf('_') + 1));

        private static bool PreChoose(object __instance, MethodBase __originalMethod)
        {
            if (!FieldV2CoopHelpers.Clicked)
                return true;
            SetAutoPsyphon((Pawn)pawnField.GetValue(__instance), Array.FindIndex(choices, c => c.Name == __originalMethod.Name));
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SetAutoPsyphon(Pawn pawn, int choice)
        {
            if (FieldV2CoopHelpers.Owns(pawn) && choice >= 0 && choice < choices.Length
                && getPsyphonGene.Invoke(null, new object[] { pawn }) != null)
            {
                choices[choice].Invoke(gizmoCtor.Invoke(new object[] { pawn }), null);
            }
        }

        private static void PreAsOwner(Gene __instance, out FieldV2CoopHelpers.Scope __state)
        {
            __state = FieldV2CoopHelpers.Enter(__instance?.pawn?.MapHeld, __instance?.pawn?.Faction);
        }

        private static Exception FinLeaveOwner(FieldV2CoopHelpers.Scope __state, Exception __exception)
        {
            __state?.Leave();
            return __exception;
        }
    }

    // =========================================================================
    // 3. Worksites Expanded — WorkSiteRevengeTracker (godsfathermixtape.worksitesexpanded)
    // =========================================================================
    [MpCompatFor("godsfathermixtape.worksitesexpanded")]
    public class FieldV2WorksitesRevenge
    {
        private const string Tag = "[MPCompat - WorksitesRevenge] ";
        private static FieldInfo seqField;
        private static FieldInfo worldTileField;

        public FieldV2WorksitesRevenge(ModContentPack mod)
        {
            if (FieldV2CoopHelpers.IsCompatMp17Loaded()) return;
            try
            {
                Type tracker = AccessTools.TypeByName("MiningOutpost.WorkSiteRevengeTracker");
                Type record = AccessTools.TypeByName("MiningOutpost.RevengeSequence");
                if (tracker == null || record == null)
                {
                    Log.Warning(Tag + "WorkSiteRevengeTracker/RevengeSequence not found; skipped.");
                    return;
                }

                worldTileField = AccessTools.Field(record, "worldTile");
                MethodInfo ownsLambda = null;
                foreach (Type nested in tracker.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
                {
                    FieldInfo captured = AccessTools.DeclaredField(nested, "seq");
                    MethodInfo asks = captured == null
                        ? null
                        : AccessTools.GetDeclaredMethods(nested).Find(m =>
                            m.Name.StartsWith("<GameComponentTick>", StringComparison.Ordinal)
                            && m.ReturnType == typeof(bool)
                            && m.GetParameters().Length == 1
                            && m.GetParameters()[0].ParameterType == typeof(Settlement));
                    if (asks != null)
                    {
                        seqField = captured;
                        ownsLambda = asks;
                        break;
                    }
                }

                MethodInfo raid = AccessTools.DeclaredMethod(tracker, "FireRevengeRaid", new[] { record, typeof(int) });
                MethodInfo warn = AccessTools.DeclaredMethod(tracker, "SendWarningLetter", new[] { record });
                MethodInfo end = AccessTools.DeclaredMethod(tracker, "CompleteRevenge", new[] { record });
                if (worldTileField == null || ownsLambda == null || raid == null || warn == null || end == null)
                {
                    Log.Warning(Tag + "Expected revenge tracker members not found; skipped.");
                    return;
                }

                MpCompat.harmony.Patch(ownsLambda, postfix: new HarmonyMethod(typeof(FieldV2WorksitesRevenge), nameof(PostAnyRealPlayers)));
                var pre = new HarmonyMethod(typeof(FieldV2WorksitesRevenge), nameof(PreAsOwner));
                var fin = new HarmonyMethod(typeof(FieldV2WorksitesRevenge), nameof(FinLeaveOwner));
                foreach (MethodInfo step in new[] { raid, warn, end })
                    MpCompat.harmony.Patch(step, prefix: pre, finalizer: fin);

                Log.Message(Tag + "Installed WorkSiteRevengeTracker owner routing.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static void PostAnyRealPlayers(object __instance, Settlement __0, ref bool __result)
        {
            if (MP.IsInMultiplayer)
                __result = Claims(__0, seqField.GetValue(__instance));
        }

        private static bool Claims(Settlement settlement, object revenge)
            => settlement != null
               && revenge != null
               && settlement.Tile == (int)worldTileField.GetValue(revenge)
               && FieldV2CoopHelpers.IsRealPlayer(settlement.Faction);

        private static void PreAsOwner(object __0, out FieldV2CoopHelpers.Scope __state)
        {
            Settlement claimed = MP.IsInMultiplayer
                ? Find.WorldObjects.Settlements.Find(s => Claims(s, __0))
                : null;
            __state = claimed == null ? null : FieldV2CoopHelpers.Enter(claimed.Map, claimed.Faction);
        }

        private static Exception FinLeaveOwner(FieldV2CoopHelpers.Scope __state, Exception __exception)
        {
            __state?.Leave();
            return __exception;
        }
    }

    // =========================================================================
    // 4. More Birds - Doves (11bullets.dovesandpigeons)
    // =========================================================================
    [MpCompatFor("11bullets.dovesandpigeons")]
    public class FieldV2DovesAndPigeons
    {
        private const string Tag = "[MPCompat - DovesAndPigeons] ";
        private static Type commsType;
        private static Type recordsType;
        private static MethodInfo sendMethod;
        private static MethodInfo openMethod;
        private static FieldInfo queueField;
        private static FieldInfo pigeonField;
        private static FieldInfo senderField;
        private static bool openingWaiting;

        public FieldV2DovesAndPigeons(ModContentPack mod)
        {
            if (FieldV2CoopHelpers.IsCompatMp17Loaded()) return;
            try
            {
                commsType = AccessTools.TypeByName("PidgeonFlying.CompAbilityEffect_PigeonComms");
                recordsType = AccessTools.TypeByName("PidgeonFlying.WorldComponent_PigeonComms");
                Type messageType = AccessTools.TypeByName("PidgeonFlying.PigeonMessageDelayedAction");
                if (commsType == null || recordsType == null || messageType == null)
                {
                    Log.Warning(Tag + "Expected pigeon types not found; skipped.");
                    return;
                }

                sendMethod = AccessTools.DeclaredMethod(commsType, "SendPigeonMessage", new[] { typeof(Faction), typeof(Pawn), typeof(Pawn) });
                openMethod = AccessTools.DeclaredMethod(recordsType, "OpenCommDialog", new[] { messageType });
                queueField = AccessTools.Field(recordsType, "delayedMessages");
                pigeonField = AccessTools.Field(messageType, "pigeonPawn");
                senderField = AccessTools.Field(messageType, "senderColonist");
                MethodInfo cast = AccessTools.DeclaredMethod(commsType, "Apply", new[] { typeof(LocalTargetInfo), typeof(LocalTargetInfo) });
                MethodInfo comeBack = AccessTools.DeclaredMethod(recordsType, "MakePigeonReturn", new[] { messageType });
                MethodInfo mapTick = AccessTools.DeclaredMethod(typeof(MapComponentUtility), nameof(MapComponentUtility.MapComponentTick), new[] { typeof(Map) });

                if (sendMethod == null || openMethod == null || queueField == null || pigeonField == null
                    || senderField == null || cast == null || comeBack == null || mapTick == null)
                {
                    Log.Warning(Tag + "Expected pigeon members not found; skipped.");
                    return;
                }

                FieldV2CoopHelpers.RegisterSynced(typeof(FieldV2DovesAndPigeons), nameof(SendMessage));
                MpCompat.harmony.Patch(sendMethod, prefix: new HarmonyMethod(typeof(FieldV2DovesAndPigeons), nameof(PreSend)));
                MpCompat.harmony.Patch(
                    cast,
                    prefix: new HarmonyMethod(typeof(FieldV2OwnersWindow), nameof(FieldV2OwnersWindow.Before)),
                    finalizer: new HarmonyMethod(typeof(FieldV2OwnersWindow), nameof(FieldV2OwnersWindow.AfterAbilityFinalizer)));
                MpCompat.harmony.Patch(openMethod, prefix: new HarmonyMethod(typeof(FieldV2DovesAndPigeons), nameof(PreOpenOnMap)));
                MpCompat.harmony.Patch(mapTick, postfix: new HarmonyMethod(typeof(FieldV2DovesAndPigeons), nameof(PostOpenWaiting)));
                MpCompat.harmony.Patch(
                    comeBack,
                    prefix: new HarmonyMethod(typeof(FieldV2DovesAndPigeons), nameof(PreAsSender)),
                    finalizer: new HarmonyMethod(typeof(FieldV2DovesAndPigeons), nameof(FinLeaveSender)));

                Log.Message(Tag + "Installed pigeon message sync, owner window filter, and map-tick dialog routing.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreSend(Faction __0, Pawn __1, Pawn __2)
        {
            if (!FieldV2CoopHelpers.Clicked)
                return true;
            SendMessage(__2, __1?.thingIDNumber ?? -1, __0);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SendMessage(Pawn pigeon, int writerId, Faction faction)
        {
            Pawn sender = Find.Maps.SelectMany(m => m.mapPawns.AllPawns).FirstOrDefault(p => p.thingIDNumber == writerId);
            if (!FieldV2CoopHelpers.Owns(pigeon) || !pigeon.Spawned || !FieldV2CoopHelpers.Owns(sender) || sender.Dead || FindMessage(pigeon) != null)
                return;

            List<Ability> abilities = pigeon.abilities?.AllAbilitiesForReading;
            if (abilities == null) return;
            for (int i = 0; i < abilities.Count; i++)
            {
                AbilityComp comp = abilities[i].comps?.Find(c => commsType.IsInstanceOfType(c));
                if (comp != null && !comp.GizmoDisabled(out _))
                {
                    sendMethod.Invoke(comp, new object[] { faction, sender, pigeon });
                    return;
                }
            }
        }

        private static object FindMessage(Pawn pigeon)
        {
            WorldComponent comp = GetRecords();
            IList messages = comp == null ? null : queueField.GetValue(comp) as IList;
            if (messages == null) return null;
            for (int i = 0; i < messages.Count; i++)
            {
                if (ReferenceEquals(pigeonField.GetValue(messages[i]), pigeon))
                    return messages[i];
            }
            return null;
        }

        private static WorldComponent GetRecords()
            => Find.World?.components?.Find(c => recordsType.IsInstanceOfType(c));

        private static bool PreOpenOnMap(object __0)
        {
            if (!MP.IsInMultiplayer || openingWaiting)
                return true;
            if (AnswerMap(__0) != null && pigeonField.GetValue(__0) is Pawn pigeon)
                FieldV2CoopState.Of()?.pigeonsWaiting.Add(pigeon);
            return false;
        }

        private static void PostOpenWaiting(Map map)
        {
            List<Pawn> waiting = MP.IsInMultiplayer ? FieldV2CoopState.Of()?.pigeonsWaiting : null;
            if (waiting == null || waiting.Count == 0)
                return;

            for (int i = 0; i < waiting.Count; i++)
            {
                object message = waiting[i] == null ? null : FindMessage(waiting[i]);
                Map answers = message == null ? null : AnswerMap(message);
                if (answers == null)
                {
                    waiting.RemoveAt(i--);
                }
                else if (answers == map)
                {
                    waiting.RemoveAt(i--);
                    FieldV2CoopHelpers.Scope scope = FieldV2CoopHelpers.Enter(map, (senderField.GetValue(message) as Pawn)?.Faction);
                    openingWaiting = true;
                    try
                    {
                        openMethod.Invoke(GetRecords(), new[] { message });
                    }
                    catch (Exception e)
                    {
                        Log.Error(Tag + "Failed to open pigeon answer: " + (e.InnerException ?? e));
                    }
                    finally
                    {
                        openingWaiting = false;
                        scope?.Leave();
                    }
                }
            }
        }

        private static Map AnswerMap(object message)
        {
            Pawn sender = senderField.GetValue(message) as Pawn;
            return sender == null || sender.Destroyed ? null : sender.MapHeld ?? FieldV2CoopHelpers.Home(sender.Faction);
        }

        private static void PreAsSender(object __0, out FieldV2CoopHelpers.Scope __state)
        {
            Pawn sender = MP.IsInMultiplayer ? senderField.GetValue(__0) as Pawn : null;
            __state = sender == null ? null : FieldV2CoopHelpers.Enter(sender.MapHeld, sender.Faction);
        }

        private static Exception FinLeaveSender(FieldV2CoopHelpers.Scope __state, Exception __exception)
        {
            __state?.Leave();
            return __exception;
        }
    }

    // =========================================================================
    // 5. Map Vehicles - Ocean Expansion (fishing toggle only; book stays in Field1wMapVehiclesOcean)
    // =========================================================================
    [MpCompatFor("oels.mapvehicles.oceanexpansion")]
    public class FieldV2OceanFishingToggle
    {
        private const string Tag = "[MPCompat - OceanFishing] ";
        private static FieldInfo allowedField;

        public FieldV2OceanFishingToggle(ModContentPack mod)
        {
            if (FieldV2CoopHelpers.IsCompatMp17Loaded()) return;
            try
            {
                Type zoneType = AccessTools.TypeByName("MapVehiclesOcean.Zone_FishingOnVehicle");
                if (zoneType == null)
                {
                    Log.Warning(Tag + "MapVehiclesOcean.Zone_FishingOnVehicle not found; skipped.");
                    return;
                }

                MethodInfo toggleFishing = FieldV2CoopHelpers.FindSingleCompiled(zoneType, "<GetGizmos>b__", typeof(void));
                allowedField = AccessTools.Field(typeof(Zone_Fishing), "allowed");
                if (allowedField == null)
                {
                    Log.Warning(Tag + "Zone_Fishing.allowed field not found; skipped.");
                    return;
                }

                FieldV2CoopHelpers.RegisterSynced(typeof(FieldV2OceanFishingToggle), nameof(AllowFishing));
                MpCompat.harmony.Patch(toggleFishing, prefix: new HarmonyMethod(typeof(FieldV2OceanFishingToggle), nameof(PreToggle)));
                Log.Message(Tag + "Installed Zone_FishingOnVehicle allow-fishing toggle sync.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreToggle(Zone_Fishing __instance)
        {
            if (!FieldV2CoopHelpers.Clicked)
                return true;
            AllowFishing(__instance, !__instance.Allowed);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AllowFishing(Zone zone, bool allow)
        {
            if (zone?.Map?.zoneManager?.AllZones.Contains(zone) == true)
                allowedField.SetValue(zone, allow);
        }
    }

    // =========================================================================
    // 6. Chimera Creation (zal.chimeracreation)
    // =========================================================================
    [MpCompatFor("zal.chimeracreation")]
    public class FieldV2ChimeraCreation
    {
        private const string Tag = "[MPCompat - ChimeraCreation] ";
        private static Type compType;
        private static MethodInfo transformMethod;

        public FieldV2ChimeraCreation(ModContentPack mod)
        {
            if (FieldV2CoopHelpers.IsCompatMp17Loaded()) return;
            try
            {
                compType = AccessTools.TypeByName("AnomalyAllies.Comps.CompTransformItem");
                transformMethod = compType == null ? null : AccessTools.DeclaredMethod(compType, "TransformItem", Type.EmptyTypes);
                if (compType == null || transformMethod == null)
                {
                    Log.Warning(Tag + "CompTransformItem.TransformItem not found; skipped.");
                    return;
                }

                FieldV2CoopHelpers.RegisterSynced(typeof(FieldV2ChimeraCreation), nameof(TransformItem));
                MpCompat.harmony.Patch(transformMethod, prefix: new HarmonyMethod(typeof(FieldV2ChimeraCreation), nameof(PreClick)));
                Log.Message(Tag + "Installed CompTransformItem.TransformItem sync.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreClick(ThingComp __instance)
        {
            if (!FieldV2CoopHelpers.Clicked)
                return true;
            TransformItem(__instance);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TransformItem(ThingComp heart)
        {
            if (heart != null && compType.IsInstanceOfType(heart) && heart.parent != null && !heart.parent.Destroyed)
            {
                // Guard map ownership when the heart lies on a player's map.
                Map map = heart.parent.MapHeld;
                if (map?.ParentFaction != null && FieldV2CoopHelpers.IsRealPlayer(map.ParentFaction) && map.ParentFaction != Faction.OfPlayer)
                    return;
                transformMethod.Invoke(heart, null);
            }
        }
    }

    // =========================================================================
    // 7. Cryogenic Tank (sbz.cryogenictank) — hardened with adjacency check + Finalizer
    // =========================================================================
    [MpCompatFor("sbz.cryogenictank")]
    public class FieldV2CryogenicTank
    {
        private const string Tag = "[MPCompat - CryogenicTank] ";
        private static Type acceptClosureType;
        private static MethodInfo enterMethod;
        private static FieldInfo actorField;
        private static FieldInfo tankField;
        private static FieldInfo toilField;
        private static FieldInfo toilActorField;
        private static MethodInfo acceptsMethod;

        public FieldV2CryogenicTank(ModContentPack mod)
        {
            if (FieldV2CoopHelpers.IsCompatMp17Loaded()) return;
            try
            {
                Type driver = AccessTools.TypeByName("sbz.Display.JobDriver_EnterCryogenicTank");
                Type building = AccessTools.TypeByName("sbz.Display.Building_CryogenicTank");
                if (driver == null || building == null)
                {
                    Log.Warning(Tag + "Expected CryogenicTank types not found; skipped.");
                    return;
                }

                MethodInfo arrive = null;
                foreach (Type nested in driver.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
                {
                    if (AccessTools.DeclaredField(nested, "tank") != null && AccessTools.DeclaredField(nested, "actor") != null)
                    {
                        acceptClosureType = nested;
                    }
                    else if (AccessTools.DeclaredField(nested, "enter") != null)
                    {
                        arrive = FieldV2CoopHelpers.FindSingleCompiled(nested, "<MakeNewToils>b__", typeof(void));
                        toilField = AccessTools.Field(nested, "enter");
                    }
                }
                if (acceptClosureType == null || arrive == null || toilField == null)
                {
                    Log.Warning(Tag + "CryogenicTank warning closures not found; skipped.");
                    return;
                }

                enterMethod = FieldV2CoopHelpers.FindSingleCompiled(acceptClosureType, "<MakeNewToils>b__", typeof(void));
                actorField = AccessTools.Field(acceptClosureType, "actor");
                tankField = AccessTools.Field(acceptClosureType, "tank");
                toilActorField = AccessTools.Field(toilField.FieldType, "actor");
                acceptsMethod = AccessTools.DeclaredMethod(building, "Accepts", new[] { typeof(Thing) });
                if (actorField == null || tankField == null || toilActorField == null || acceptsMethod == null)
                {
                    Log.Warning(Tag + "Expected CryogenicTank fields not found; skipped.");
                    return;
                }

                FieldV2CoopHelpers.RegisterSynced(typeof(FieldV2CryogenicTank), nameof(EnterTank));
                MpCompat.harmony.Patch(enterMethod, prefix: new HarmonyMethod(typeof(FieldV2CryogenicTank), nameof(PreAccept)));
                MpCompat.harmony.Patch(
                    arrive,
                    prefix: new HarmonyMethod(typeof(FieldV2CryogenicTank), nameof(PreArrive)),
                    finalizer: new HarmonyMethod(typeof(FieldV2CryogenicTank), nameof(FinArrive)));

                Log.Message(Tag + "Installed CryogenicTank EnterTank sync + owner warning filter.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool PreAccept(object __instance)
        {
            if (!FieldV2CoopHelpers.Clicked)
                return true;
            EnterTank((Pawn)actorField.GetValue(__instance), (Thing)tankField.GetValue(__instance));
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void EnterTank(Pawn pawn, Thing into)
        {
            if (!FieldV2CoopHelpers.Owns(pawn) || !pawn.Spawned || !into.Spawned || into.Map != pawn.Map
                || !tankField.FieldType.IsInstanceOfType(into)
                || !(bool)acceptsMethod.Invoke(into, new object[] { pawn }))
            {
                return;
            }
            if (!into.OccupiedRect().ExpandedBy(1).Contains(pawn.Position))
            {
                if (MP.IsExecutingSyncCommandIssuedBySelf)
                    Messages.Message($"{pawn.LabelShortCap} moved away from {into.LabelShort}; re-order entry to enter the cryogenic tank.", pawn, MessageTypeDefOf.RejectInput, historical: false);
                return;
            }
            object closure = Activator.CreateInstance(acceptClosureType, true);
            actorField.SetValue(closure, pawn);
            tankField.SetValue(closure, into);
            enterMethod.Invoke(closure, null);
        }

        private static void PreArrive(object __instance, out (Pawn pawn, List<Window> windows) __state)
        {
            FieldV2OwnersWindow.Before(out List<Window> windows);
            __state = (windows == null ? null : toilActorField.GetValue(toilField.GetValue(__instance)) as Pawn, windows);
        }

        private static Exception FinArrive((Pawn pawn, List<Window> windows) __state, Exception __exception)
        {
            if (__state.pawn != null)
                FieldV2OwnersWindow.Keep(__state.pawn.Faction, __state.windows);
            return __exception;
        }
    }

    // =========================================================================
    // 8. Warcasket Rework (kim.warcasketrework) — 11 hangar & gear-drop orders
    // =========================================================================
    [MpCompatFor("kim.warcasketrework")]
    public class FieldV2WarcasketRework
    {
        private const string Tag = "[MPCompat - WarcasketRework] ";

        private static Type compType;
        private static Type projectType;
        private static FieldInfo[] projectFields;
        private static PropertyInfo stateProp;
        private static PropertyInfo hasSuitProp;
        private static PropertyInfo storedWeaponProp;
        private static PropertyInfo gearProp;
        private static PropertyInfo selectedProp;
        private static FieldInfo assignedField;
        private static FieldInfo pendingField;
        private static FieldInfo currentField;
        private static FieldInfo spawnedHangarsField;
        private static FieldInfo haulCachedTickField, haulCachedPawnField, haulCachedHangarField, haulCachedIngredientField;
        private static MethodInfo startM, boardM, unboardM, unassignM, ejectM, cancelWeaponM, cancelProjectM, cancelBoardingM, cancelUnboardingM, storeWeaponM;

        public FieldV2WarcasketRework(ModContentPack mod)
        {
            if (FieldV2CoopHelpers.IsCompatMp17Loaded()) return;
            try
            {
                compType = AccessTools.TypeByName("WarcasketHangar.CompWarcasketHangar");
                projectType = AccessTools.TypeByName("WarcasketHangar.HangarProject");
                Type tabType = AccessTools.TypeByName("WarcasketHangar.ITab_HangarContents");
                if (compType == null || projectType == null || tabType == null)
                {
                    Log.Warning(Tag + "Expected WarcasketHangar types not found; skipped.");
                    return;
                }

                projectFields = projectType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
                FieldInfo unknown = Array.Find(projectFields, f => !IsKnownFieldType(f.FieldType));
                if (projectFields.Length == 0 || unknown != null)
                {
                    Log.Warning($"{Tag}Unsupported HangarProject field '{unknown?.Name ?? "none"}'; skipped.");
                    return;
                }

                stateProp = AccessTools.Property(compType, "State");
                hasSuitProp = AccessTools.Property(compType, "HasStoredWarcasket");
                storedWeaponProp = AccessTools.Property(compType, "StoredWeapon");
                gearProp = AccessTools.Property(compType, "GearStorage");
                selectedProp = AccessTools.Property(typeof(ITab), "SelThing");
                assignedField = AccessTools.Field(compType, "assignedPawn");
                pendingField = AccessTools.Field(compType, "pendingWeaponToStore");
                currentField = AccessTools.Field(compType, "curProject");
                startM = AccessTools.DeclaredMethod(compType, "StartProject", new[] { projectType });
                boardM = AccessTools.DeclaredMethod(compType, "StartBoardingReservation", new[] { typeof(Pawn) });
                unboardM = AccessTools.DeclaredMethod(compType, "StartUnboardingReservation", new[] { typeof(Pawn) });
                unassignM = AccessTools.DeclaredMethod(compType, "UnassignPawn", Type.EmptyTypes);
                ejectM = AccessTools.DeclaredMethod(compType, "EjectStoredWeapon", Type.EmptyTypes);
                cancelWeaponM = AccessTools.DeclaredMethod(compType, "CancelPendingWeaponStorage", Type.EmptyTypes);
                cancelProjectM = AccessTools.DeclaredMethod(compType, "CancelCurrentProject", Type.EmptyTypes);
                cancelBoardingM = AccessTools.DeclaredMethod(compType, "CancelBoarding", new[] { typeof(bool) });
                cancelUnboardingM = AccessTools.DeclaredMethod(compType, "CancelUnboarding", new[] { typeof(bool) });
                storeWeaponM = AccessTools.GetDeclaredMethods(compType).Find(m =>
                    m.Name.StartsWith("<BeginWeaponTargeting>b__", StringComparison.Ordinal)
                    && m.Name.EndsWith("_0", StringComparison.Ordinal)
                    && m.GetParameters().Length == 1
                    && m.GetParameters()[0].ParameterType == typeof(LocalTargetInfo));
                MethodInfo dropM = AccessTools.DeclaredMethod(tabType, "OnDropThing", new[] { typeof(Thing), typeof(int) });

                if (stateProp == null || hasSuitProp == null || storedWeaponProp == null || gearProp == null || selectedProp == null
                    || assignedField == null || pendingField == null || currentField == null
                    || startM == null || boardM == null || unboardM == null || unassignM == null || ejectM == null
                    || cancelWeaponM == null || cancelProjectM == null || cancelBoardingM == null || cancelUnboardingM == null
                    || storeWeaponM == null || dropM == null)
                {
                    Log.Warning(Tag + "Expected WarcasketHangar members missing; skipped.");
                    return;
                }

                foreach (string order in new[]
                {
                    nameof(StartProject), nameof(Board), nameof(Unboard), nameof(Unassign), nameof(EjectWeapon),
                    nameof(CancelWeapon), nameof(CancelProject), nameof(CancelBoarding), nameof(CancelUnboarding),
                    nameof(StoreWeapon), nameof(DropGear)
                })
                {
                    FieldV2CoopHelpers.RegisterSynced(typeof(FieldV2WarcasketRework), order);
                }

                MpCompat.harmony.Patch(startM, prefix: new HarmonyMethod(typeof(FieldV2WarcasketRework), nameof(ClickStart)));
                MpCompat.harmony.Patch(boardM, prefix: new HarmonyMethod(typeof(FieldV2WarcasketRework), nameof(ClickBoard)));
                MpCompat.harmony.Patch(unboardM, prefix: new HarmonyMethod(typeof(FieldV2WarcasketRework), nameof(ClickUnboard)));
                MpCompat.harmony.Patch(unassignM, prefix: new HarmonyMethod(typeof(FieldV2WarcasketRework), nameof(ClickUnassign)));
                MpCompat.harmony.Patch(ejectM, prefix: new HarmonyMethod(typeof(FieldV2WarcasketRework), nameof(ClickEject)));
                MpCompat.harmony.Patch(cancelWeaponM, prefix: new HarmonyMethod(typeof(FieldV2WarcasketRework), nameof(ClickCancelWeapon)));
                MpCompat.harmony.Patch(cancelProjectM, prefix: new HarmonyMethod(typeof(FieldV2WarcasketRework), nameof(ClickCancelProject)));
                MpCompat.harmony.Patch(cancelBoardingM, prefix: new HarmonyMethod(typeof(FieldV2WarcasketRework), nameof(ClickCancelBoarding)));
                MpCompat.harmony.Patch(cancelUnboardingM, prefix: new HarmonyMethod(typeof(FieldV2WarcasketRework), nameof(ClickCancelUnboarding)));
                MpCompat.harmony.Patch(storeWeaponM, prefix: new HarmonyMethod(typeof(FieldV2WarcasketRework), nameof(ClickStoreWeapon)));
                MpCompat.harmony.Patch(dropM, prefix: new HarmonyMethod(typeof(FieldV2WarcasketRework), nameof(ClickDrop)));

                spawnedHangarsField = AccessTools.Field(compType, "SpawnedHangarsByMapId");
                Type haulType = AccessTools.TypeByName("WarcasketHangar.WorkGiver_HaulToHangar");
                if (haulType != null)
                {
                    haulCachedTickField = AccessTools.Field(haulType, "cachedTick");
                    haulCachedPawnField = AccessTools.Field(haulType, "cachedPawn");
                    haulCachedHangarField = AccessTools.Field(haulType, "cachedHangar");
                    haulCachedIngredientField = AccessTools.Field(haulType, "cachedIngredient");
                }
                if (spawnedHangarsField != null || haulType != null)
                {
                    Track2SMF.RegisterReset(() =>
                    {
                        Track2SMF.ClearFieldCollection(spawnedHangarsField);
                        try { haulCachedTickField?.SetValue(null, -1); } catch { }
                        try { haulCachedPawnField?.SetValue(null, null); } catch { }
                        try { haulCachedHangarField?.SetValue(null, null); } catch { }
                        try { haulCachedIngredientField?.SetValue(null, null); } catch { }
                    });
                }

                Log.Message(Tag + $"Installed 11 WarcasketHangar synced orders (SpawnedHangarsByMapId reset={spawnedHangarsField != null}, haulCache reset={haulType != null}).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool ClickStart(ThingComp __instance, object __0) => Unsent(() => StartProject(__instance, __0 == null ? null : Pack(__0)));
        private static bool ClickBoard(ThingComp __instance, Pawn __0) => Unsent(() => Board(__instance, __0));
        private static bool ClickUnboard(ThingComp __instance, Pawn __0) => Unsent(() => Unboard(__instance, __0));
        private static bool ClickUnassign(ThingComp __instance) => Unsent(() => Unassign(__instance));
        private static bool ClickEject(ThingComp __instance) => Unsent(() => EjectWeapon(__instance));
        private static bool ClickCancelWeapon(ThingComp __instance) => Unsent(() => CancelWeapon(__instance));
        private static bool ClickCancelProject(ThingComp __instance) => Unsent(() => CancelProject(__instance));
        private static bool ClickCancelBoarding(ThingComp __instance) => Unsent(() => CancelBoarding(__instance));
        private static bool ClickCancelUnboarding(ThingComp __instance) => Unsent(() => CancelUnboarding(__instance));
        private static bool ClickStoreWeapon(ThingComp __instance, LocalTargetInfo __0) => Unsent(() => StoreWeapon(__instance, __0.Thing));
        private static bool ClickDrop(ITab __instance, Thing __0, int __1)
        {
            return Unsent(() =>
            {
                if (__0 == null)
                    return;
                ThingComp hangar = (selectedProp.GetValue(__instance) as ThingWithComps)?.AllComps?.Find(c => compType.IsInstanceOfType(c));
                if (hangar != null)
                    DropGear(hangar, __0.thingIDNumber, __1);
            });
        }

        private static bool Unsent(Action send)
        {
            if (!FieldV2CoopHelpers.Clicked)
                return true;
            send();
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void StartProject(ThingComp hangar, List<string> project)
        {
            if (Mine(hangar) && IsState(hangar, "Idle") && assignedField.GetValue(hangar) == null
                && project != null && project.Count == projectFields.Length)
            {
                startM.Invoke(hangar, new[] { Unpack(project) });
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Board(ThingComp hangar, Pawn pawn)
        {
            if (Mine(hangar) && FieldV2CoopHelpers.Owns(pawn))
                boardM.Invoke(hangar, new object[] { pawn });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Unboard(ThingComp hangar, Pawn pawn)
        {
            if (Mine(hangar) && FieldV2CoopHelpers.Owns(pawn))
                unboardM.Invoke(hangar, new object[] { pawn });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Unassign(ThingComp hangar)
        {
            if (Mine(hangar) && IsState(hangar, "Idle") && assignedField.GetValue(hangar) != null)
                unassignM.Invoke(hangar, null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void EjectWeapon(ThingComp hangar)
        {
            if (Mine(hangar) && FreeSuit(hangar) && storedWeaponProp.GetValue(hangar) != null)
                ejectM.Invoke(hangar, null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CancelWeapon(ThingComp hangar)
        {
            if (Mine(hangar) && FreeSuit(hangar) && storedWeaponProp.GetValue(hangar) == null && pendingField.GetValue(hangar) != null)
                cancelWeaponM.Invoke(hangar, null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CancelProject(ThingComp hangar)
        {
            if (Mine(hangar) && currentField.GetValue(hangar) != null
                && (IsState(hangar, "HaulingIngredients") || IsState(hangar, "ReadyToWeld") || IsState(hangar, "Welding")))
            {
                cancelProjectM.Invoke(hangar, null);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CancelBoarding(ThingComp hangar)
        {
            if (Mine(hangar) && IsState(hangar, "BoardingPending"))
                cancelBoardingM.Invoke(hangar, new object[] { false });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CancelUnboarding(ThingComp hangar)
        {
            if (Mine(hangar) && IsState(hangar, "UnboardingPending"))
                cancelUnboardingM.Invoke(hangar, new object[] { false });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void StoreWeapon(ThingComp hangar, Thing weapon)
        {
            if (Mine(hangar) && FreeSuit(hangar) && storedWeaponProp.GetValue(hangar) == null
                && weapon != null && weapon.Spawned && weapon.Map == hangar.parent.Map)
            {
                storeWeaponM.Invoke(hangar, new object[] { new LocalTargetInfo(weapon) });
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void DropGear(ThingComp hangar, int pieceId, int count)
        {
            ThingOwner held = Mine(hangar) && hangar.parent.Spawned ? gearProp.GetValue(hangar) as ThingOwner : null;
            Thing thing = held?.FirstOrDefault(t => t.thingIDNumber == pieceId);
            if (thing != null && count > 0)
                held.TryDrop(thing, hangar.parent.Position, hangar.parent.Map, ThingPlaceMode.Near, Math.Min(count, thing.stackCount), out Thing _);
        }

        private static bool Mine(ThingComp hangar)
            => hangar != null && compType.IsInstanceOfType(hangar) && FieldV2CoopHelpers.Owns(hangar.parent);

        private static bool IsState(ThingComp hangar, string name)
            => stateProp.GetValue(hangar)?.ToString() == name;

        private static bool FreeSuit(ThingComp hangar)
            => IsState(hangar, "Idle") && (bool)hasSuitProp.GetValue(hangar) && assignedField.GetValue(hangar) == null;

        private static bool IsKnownFieldType(Type type)
            => typeof(Def).IsAssignableFrom(type) || type == typeof(string) || type == typeof(bool)
               || type == typeof(float) || type == typeof(Color) || type == typeof(List<ThingDefCountClass>);

        private static List<string> Pack(object project)
            => projectFields.Select(f => WriteField(f.GetValue(project))).ToList();

        private static object Unpack(List<string> lines)
        {
            object project = Activator.CreateInstance(projectType);
            for (int i = 0; i < projectFields.Length; i++)
                projectFields[i].SetValue(project, ReadField(projectFields[i].FieldType, lines[i]));
            return project;
        }

        private static string WriteField(object value)
        {
            switch (value)
            {
                case null: return "";
                case Def def: return "=" + def.defName;
                case string text: return "=" + text;
                case bool yes: return yes ? "=1" : "=0";
                case float number: return "=" + BitConverter.SingleToInt32Bits(number);
                case Color c: return "=" + string.Join(",", new[] { c.r, c.g, c.b, c.a }.Select(BitConverter.SingleToInt32Bits));
                default: return "=" + string.Join(",", ((List<ThingDefCountClass>)value).Select(n => n.thingDef.defName + "*" + n.count));
            }
        }

        private static object ReadField(Type type, string line)
        {
            if (string.IsNullOrEmpty(line)) return null;
            line = line.Substring(1);
            if (type == typeof(string)) return line;
            if (type == typeof(bool)) return line == "1";
            if (type == typeof(float)) return BitConverter.Int32BitsToSingle(int.Parse(line));
            if (type == typeof(Color))
            {
                float[] parts = line.Split(',').Select(p => BitConverter.Int32BitsToSingle(int.Parse(p))).ToArray();
                return new Color(parts[0], parts[1], parts[2], parts[3]);
            }
            if (typeof(Def).IsAssignableFrom(type))
                return GenDefDatabase.GetDef(type, line);
            return line.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(n => n.Split('*'))
                .Select(n => new ThingDefCountClass(DefDatabase<ThingDef>.GetNamed(n[0]), int.Parse(n[1])))
                .ToList();
        }
    }

    // =========================================================================
    // 9. Titan Vehicles (Continued) (zal.spacervehicleshal) — 4 orders + VF session guard
    // =========================================================================
    [MpCompatFor("zal.spacervehicleshal")]
    public class FieldV2TitanVehicles
    {
        private const string Tag = "[MPCompat - TitanVehicles] ";

        private static Type warchiefType;
        private static Type conquistadorType;
        private static Type superchiefType;
        private static MethodInfo shieldM;
        private static MethodInfo boostM;
        private static MethodInfo swapM;
        private static FieldInfo secondaryField;
        private static FieldInfo loadingField;
        private static FieldInfo offeredField;
        private static Type vehiclePawnType;
        private static FieldInfo cargoField;
        private static Type reservationsType;
        private static MethodInfo registerListerM;

        public FieldV2TitanVehicles(ModContentPack mod)
        {
            if (FieldV2CoopHelpers.IsCompatMp17Loaded()) return;
            try
            {
                warchiefType = AccessTools.TypeByName("JAHV.Warchief");
                conquistadorType = AccessTools.TypeByName("JAHV.Conquistador");
                superchiefType = AccessTools.TypeByName("JAHV.Superchief");
                Type windowType = AccessTools.TypeByName("JAHV.Dialog_LoadVehicle");
                vehiclePawnType = AccessTools.TypeByName("Vehicles.VehiclePawn");
                reservationsType = AccessTools.TypeByName("Vehicles.VehicleReservationManager");
                if (warchiefType == null || conquistadorType == null || superchiefType == null
                    || windowType == null || vehiclePawnType == null || reservationsType == null)
                {
                    Log.Warning(Tag + "Expected Titan Vehicles / VF types not found; skipped.");
                    return;
                }

                shieldM = FindFirstGizmoButton(warchiefType);
                boostM = FindFirstGizmoButton(conquistadorType);
                swapM = FindFirstGizmoButton(superchiefType);
                secondaryField = AccessTools.Field(superchiefType, "GunSetToSecondaryAmmo");
                loadingField = AccessTools.Field(windowType, "vehicle");
                offeredField = AccessTools.Field(windowType, "transferables");
                cargoField = AccessTools.Field(vehiclePawnType, "cargoToLoad");
                registerListerM = AccessTools.DeclaredMethod(reservationsType, "RegisterLister", new[] { vehiclePawnType, typeof(string) });
                MethodInfo validateM = AccessTools.DeclaredMethod(windowType, "ValidateCargo", Type.EmptyTypes);

                if (shieldM == null || boostM == null || swapM == null || secondaryField == null
                    || loadingField == null || offeredField == null || cargoField == null
                    || registerListerM == null || validateM == null)
                {
                    Log.Warning(Tag + "Expected Titan Vehicles members missing; skipped.");
                    return;
                }

                FieldV2CoopHelpers.RegisterSynced(typeof(FieldV2TitanVehicles), nameof(RaiseShield));
                FieldV2CoopHelpers.RegisterSynced(typeof(FieldV2TitanVehicles), nameof(Boost));
                FieldV2CoopHelpers.RegisterSynced(typeof(FieldV2TitanVehicles), nameof(UseSecondary));
                FieldV2CoopHelpers.RegisterSynced(typeof(FieldV2TitanVehicles), nameof(LoadCargo));

                MpCompat.harmony.Patch(shieldM, prefix: new HarmonyMethod(typeof(FieldV2TitanVehicles), nameof(ClickShield)));
                MpCompat.harmony.Patch(boostM, prefix: new HarmonyMethod(typeof(FieldV2TitanVehicles), nameof(ClickBoost)));
                MpCompat.harmony.Patch(swapM, prefix: new HarmonyMethod(typeof(FieldV2TitanVehicles), nameof(ClickSwap)));
                MpCompat.harmony.Patch(validateM, postfix: new HarmonyMethod(typeof(FieldV2TitanVehicles), nameof(PostClickAccept)));

                Log.Message(Tag + "Installed 4 Titan Vehicles synced orders.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static MethodInfo FindFirstGizmoButton(Type vehicle)
            => AccessTools.GetDeclaredMethods(vehicle).Find(m =>
                m.Name.StartsWith("<GetGizmos>b__", StringComparison.Ordinal)
                && m.Name.EndsWith("_0", StringComparison.Ordinal)
                && m.ReturnType == typeof(void)
                && m.GetParameters().Length == 0);

        private static bool ClickShield(Pawn __instance)
        {
            if (!FieldV2CoopHelpers.Clicked) return true;
            RaiseShield(__instance);
            return false;
        }

        private static bool ClickBoost(Pawn __instance)
        {
            if (!FieldV2CoopHelpers.Clicked) return true;
            Boost(__instance);
            return false;
        }

        private static bool ClickSwap(Pawn __instance)
        {
            if (!FieldV2CoopHelpers.Clicked) return true;
            UseSecondary(__instance, !(bool)secondaryField.GetValue(__instance));
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RaiseShield(Pawn vehicle)
        {
            if (FieldV2CoopHelpers.Owns(vehicle) && warchiefType.IsInstanceOfType(vehicle))
                shieldM.Invoke(vehicle, null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Boost(Pawn vehicle)
        {
            if (FieldV2CoopHelpers.Owns(vehicle) && conquistadorType.IsInstanceOfType(vehicle))
                boostM.Invoke(vehicle, null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void UseSecondary(Pawn vehicle, bool on)
        {
            if (FieldV2CoopHelpers.Owns(vehicle) && superchiefType.IsInstanceOfType(vehicle) && (bool)secondaryField.GetValue(vehicle) != on)
                swapM.Invoke(vehicle, null);
        }

        private static void PostClickAccept(Window __instance, ref bool __result)
        {
            if (!__result || !FieldV2CoopHelpers.Clicked)
                return;

            List<Thing> things = new List<Thing>();
            List<int> groups = new List<int>();
            List<int> counts = new List<int>();
            foreach (TransferableOneWay row in (List<TransferableOneWay>)offeredField.GetValue(__instance))
            {
                if (row.CountToTransfer > 0)
                {
                    things.AddRange(row.things);
                    groups.AddRange(row.things.Select(_ => counts.Count));
                    counts.Add(row.CountToTransfer);
                }
            }
            LoadCargo((Pawn)loadingField.GetValue(__instance), things, groups, counts);
            __instance.Close();
            __result = false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void LoadCargo(Pawn vehicle, List<Thing> things, List<int> groups, List<int> counts)
        {
            if (!FieldV2CoopHelpers.Owns(vehicle) || !vehicle.Spawned || !vehiclePawnType.IsInstanceOfType(vehicle))
                return;
            // Refuse overwriting cargoToLoad while a Vehicle Framework LoadVehicleCargoSession is active on this map.
            if (FieldV2CoopHelpers.HasOpenVehicleCargoSession(vehicle.Map))
            {
                if (MP.IsExecutingSyncCommandIssuedBySelf)
                    Messages.Message("Cannot load cargo while another cargo session is open.", vehicle, MessageTypeDefOf.RejectInput, historical: false);
                return;
            }

            MapComponent manager = vehicle.Map.components.Find(c => reservationsType.IsInstanceOfType(c));
            if (manager == null)
                return;

            List<TransferableOneWay> rows = new List<TransferableOneWay>();
            for (int row = 0; row < counts.Count; row++)
            {
                TransferableOneWay wanted = new TransferableOneWay();
                for (int i = 0; i < things.Count; i++)
                {
                    if (groups[i] == row && things[i] != null && !things[i].Destroyed)
                        wanted.things.Add(things[i]);
                }
                if (wanted.things.Count > 0)
                {
                    wanted.ForceTo(Math.Min(counts[row], wanted.MaxCount));
                    rows.Add(wanted);
                }
            }
            cargoField.SetValue(vehicle, rows);
            registerListerM.Invoke(manager, new object[] { vehicle, "LoadVehicle" });
        }
    }

    // =========================================================================
    // 10. RimSiege 2.0 (forti.rimsiege) — 6 letter orders + per-owner world tick
    // =========================================================================
    [MpCompatFor("forti.rimsiege")]
    public class FieldV2RimSiege
    {
        private const string Tag = "[MPCompat - RimSiege] ";
        private const int PostponeTicks = 250;

        private static MethodInfo getM, getDemandM, getCaseM, memoryForM, payM, defyM, acceptM, refuseM, executeM, startM, candidatesM;
        private static FieldInfo memoriesF, demandMapF, demandFactionF, caseMapF, caseStateF, caseCaptainF, caseFactionF, comebackTickF, vengeTickF, memoryFactionF;
        private static int offerUpValue;

        public FieldV2RimSiege(ModContentPack mod)
        {
            if (FieldV2CoopHelpers.IsCompatMp17Loaded()) return;
            try
            {
                Type comp = AccessTools.TypeByName("RimSiege.GameComponent_SiegeDemands");
                Type demand = AccessTools.TypeByName("RimSiege.SiegeDemand");
                Type captive = AccessTools.TypeByName("RimSiege.CaptainCase");
                Type memory = AccessTools.TypeByName("RimSiege.FactionSiegeMemory");
                if (comp == null || demand == null || captive == null || memory == null)
                {
                    Log.Warning(Tag + "Expected RimSiege types not found; skipped.");
                    return;
                }

                getM = AccessTools.DeclaredMethod(comp, "Get", Type.EmptyTypes);
                getDemandM = AccessTools.DeclaredMethod(comp, "GetDemand", new[] { typeof(int) });
                getCaseM = AccessTools.DeclaredMethod(comp, "GetCase", new[] { typeof(int) });
                memoryForM = AccessTools.DeclaredMethod(comp, "MemoryFor", new[] { typeof(Faction), typeof(bool) });
                payM = AccessTools.DeclaredMethod(comp, "Pay", new[] { typeof(int) });
                defyM = AccessTools.DeclaredMethod(comp, "Defy", new[] { typeof(int) });
                acceptM = AccessTools.DeclaredMethod(comp, "AcceptRansom", new[] { typeof(int) });
                refuseM = AccessTools.DeclaredMethod(comp, "RefuseRansom", new[] { typeof(int) });
                executeM = AccessTools.DeclaredMethod(comp, "ExecuteCaptain", new[] { typeof(int) });
                startM = AccessTools.DeclaredMethod(comp, "StartExecution", new[] { typeof(int), typeof(Pawn), typeof(bool) });
                candidatesM = AccessTools.DeclaredMethod(comp, "ExecutionerCandidates", new[] { typeof(Pawn) });
                memoriesF = AccessTools.Field(comp, "memories");
                demandMapF = AccessTools.Field(demand, "map");
                demandFactionF = AccessTools.Field(demand, "faction");
                caseMapF = AccessTools.Field(captive, "map");
                caseStateF = AccessTools.Field(captive, "state");
                caseCaptainF = AccessTools.Field(captive, "captain");
                caseFactionF = AccessTools.Field(captive, "faction");
                comebackTickF = AccessTools.Field(memory, "comebackTick");
                vengeTickF = AccessTools.Field(memory, "vengeTick");
                memoryFactionF = AccessTools.Field(memory, "faction");
                FieldInfo offerUpField = AccessTools.Field(captive, "OfferUp");
                MethodInfo launchM = AccessTools.DeclaredMethod(comp, "Launch", new[] { demand });
                MethodInfo tickCaseM = AccessTools.DeclaredMethod(comp, "TickCase", new[] { captive, typeof(int) });
                MethodInfo swearM = AccessTools.DeclaredMethod(comp, "SwearVendetta", new[] { captive });
                MethodInfo tickM = AccessTools.DeclaredMethod(comp, "GameComponentTick", Type.EmptyTypes);

                if (getM == null || getDemandM == null || getCaseM == null || memoryForM == null
                    || payM == null || defyM == null || acceptM == null || refuseM == null
                    || executeM == null || startM == null || candidatesM == null || memoriesF == null
                    || demandMapF == null || demandFactionF == null || caseMapF == null || caseStateF == null
                    || caseCaptainF == null || caseFactionF == null || comebackTickF == null || vengeTickF == null
                    || memoryFactionF == null || offerUpField == null || launchM == null || tickCaseM == null
                    || swearM == null || tickM == null)
                {
                    Log.Warning(Tag + "Expected RimSiege members missing; skipped.");
                    return;
                }

                offerUpValue = (int)offerUpField.GetRawConstantValue();

                foreach (string order in new[]
                {
                    nameof(PayTribute), nameof(DefyDemand), nameof(TakeRansom),
                    nameof(TurnDownRansom), nameof(Execute), nameof(ExecuteAlone)
                })
                {
                    FieldV2CoopHelpers.RegisterSynced(typeof(FieldV2RimSiege), order);
                }

                MpCompat.harmony.Patch(payM, prefix: new HarmonyMethod(typeof(FieldV2RimSiege), nameof(ClickPay)));
                MpCompat.harmony.Patch(defyM, prefix: new HarmonyMethod(typeof(FieldV2RimSiege), nameof(ClickDefy)));
                MpCompat.harmony.Patch(acceptM, prefix: new HarmonyMethod(typeof(FieldV2RimSiege), nameof(ClickAccept)));
                MpCompat.harmony.Patch(refuseM, prefix: new HarmonyMethod(typeof(FieldV2RimSiege), nameof(ClickRefuse)));
                MpCompat.harmony.Patch(executeM, prefix: new HarmonyMethod(typeof(FieldV2RimSiege), nameof(ClickExecute)));
                MpCompat.harmony.Patch(startM, prefix: new HarmonyMethod(typeof(FieldV2RimSiege), nameof(ClickExecutioner)));

                var finDone = new HarmonyMethod(typeof(FieldV2RimSiege), nameof(FinLeave));
                MpCompat.harmony.Patch(launchM, prefix: new HarmonyMethod(typeof(FieldV2RimSiege), nameof(PreAsBesieged)), finalizer: finDone);
                MpCompat.harmony.Patch(tickCaseM, prefix: new HarmonyMethod(typeof(FieldV2RimSiege), nameof(PreAsCaptor)), finalizer: finDone);
                MpCompat.harmony.Patch(swearM, postfix: new HarmonyMethod(typeof(FieldV2RimSiege), nameof(PostRememberVengeance)));
                MpCompat.harmony.Patch(tickM, prefix: new HarmonyMethod(typeof(FieldV2RimSiege), nameof(PreAsDebtor)), finalizer: finDone);

                Log.Message(Tag + "Installed 6 RimSiege synced orders and owner world-tick routing.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "init failed: " + ex);
            }
        }

        private static bool ClickPay(int __0) => Unsent(DemandMap(__0), map => PayTribute(map, __0));
        private static bool ClickDefy(int __0) => Unsent(DemandMap(__0), map => DefyDemand(map, __0));
        private static bool ClickAccept(int __0) => Unsent(CaseMap(__0), map => TakeRansom(map, __0));
        private static bool ClickRefuse(int __0) => Unsent(CaseMap(__0), map => TurnDownRansom(map, __0));

        private static bool ClickExecute(int __0)
        {
            Map map = CaseMap(__0);
            if (!FieldV2CoopHelpers.Clicked)
                return true;
            if (map == null || map.ParentFaction != MP.RealPlayerFaction)
                return false;
            Pawn captain = caseCaptainF.GetValue(GetCase(__0)) as Pawn;
            if (captain != null && !captain.Dead && captain.IsPrisonerOfColony
                && ((IList)candidatesM.Invoke(null, new object[] { captain })).Count > 0)
            {
                return true;
            }
            ExecuteAlone(map, __0);
            return false;
        }

        private static bool ClickExecutioner(int __0, Pawn __1, bool __2)
        {
            return Unsent(CaseMap(__0), map =>
            {
                if (__1 == null)
                    ExecuteAlone(map, __0);
                else
                    Execute(map, __0, __1, __2);
            });
        }

        private static bool Unsent(Map map, Action<Map> send)
        {
            if (!FieldV2CoopHelpers.Clicked)
                return true;
            if (map != null)
                send(map);
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void PayTribute(Map map, int id)
        {
            if (!MineIs(map, DemandMap(id)))
                return;
            Faction attacker = demandFactionF.GetValue(GetDemand(id)) as Faction;
            int before = ComebackTick(attacker);
            payM.Invoke(GetComponent(), new object[] { id });
            if (attacker != null && ComebackTick(attacker) != before && FieldV2CoopState.Of() != null)
                FieldV2CoopState.Of().siegeComeback[attacker.loadID] = Faction.OfPlayer.loadID;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void DefyDemand(Map map, int id)
        {
            if (MineIs(map, DemandMap(id)))
                defyM.Invoke(GetComponent(), new object[] { id });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TakeRansom(Map map, int id)
        {
            if (Offered(map, id))
                acceptM.Invoke(GetComponent(), new object[] { id });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TurnDownRansom(Map map, int id)
        {
            if (Offered(map, id))
                refuseM.Invoke(GetComponent(), new object[] { id });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Execute(Map map, int id, Pawn executioner, bool fling)
        {
            if (Offered(map, id) && FieldV2CoopHelpers.Owns(executioner))
                startM.Invoke(GetComponent(), new object[] { id, executioner, fling });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ExecuteAlone(Map map, int id)
        {
            if (Offered(map, id))
                startM.Invoke(GetComponent(), new object[] { id, null, false });
        }

        private static bool MineIs(Map named, Map now)
            => named != null && named == now && Find.Maps.Contains(named) && named.ParentFaction == Faction.OfPlayer;

        private static bool Offered(Map map, int id)
            => MineIs(map, CaseMap(id)) && (int)caseStateF.GetValue(GetCase(id)) == offerUpValue;

        private static object GetComponent() => getM.Invoke(null, null);

        private static object GetDemand(int id)
        {
            object comp = GetComponent();
            return comp == null ? null : getDemandM.Invoke(comp, new object[] { id });
        }

        private static object GetCase(int id)
        {
            object comp = GetComponent();
            return comp == null ? null : getCaseM.Invoke(comp, new object[] { id });
        }

        private static Map DemandMap(int id)
        {
            object demand = GetDemand(id);
            return demand == null ? null : demandMapF.GetValue(demand) as Map;
        }

        private static Map CaseMap(int id)
        {
            object captive = GetCase(id);
            return captive == null ? null : caseMapF.GetValue(captive) as Map;
        }

        private static int ComebackTick(Faction attacker)
        {
            object memory = attacker == null ? null : memoryForM.Invoke(GetComponent(), new object[] { attacker, false });
            return memory == null ? -1 : (int)comebackTickF.GetValue(memory);
        }

        private static void PreAsBesieged(object __0, out FieldV2CoopHelpers.Scope __state)
            => __state = EnterOwner(demandMapF.GetValue(__0) as Map);

        private static void PreAsCaptor(object __0, out FieldV2CoopHelpers.Scope __state)
            => __state = EnterOwner(caseMapF.GetValue(__0) as Map);

        private static FieldV2CoopHelpers.Scope EnterOwner(Map map)
            => MP.IsInMultiplayer && map != null && Find.Maps.Contains(map)
                ? FieldV2CoopHelpers.Enter(map, map.ParentFaction)
                : null;

        private static void PostRememberVengeance(object __0)
        {
            FieldV2CoopState state = MP.IsInMultiplayer ? FieldV2CoopState.Of() : null;
            Faction attacker = caseFactionF.GetValue(__0) as Faction;
            if (state == null || attacker == null)
                return;
            Map map = caseMapF.GetValue(__0) as Map;
            Faction[] captors =
            {
                (caseCaptainF.GetValue(__0) as Pawn)?.guest?.HostFaction,
                map != null && Find.Maps.Contains(map) ? map.ParentFaction : null
            };
            Faction captor = Array.Find(captors, FieldV2CoopHelpers.IsRealPlayer);
            if (captor != null)
                state.siegeVengeance[attacker.loadID] = captor.loadID;
        }

        private static void PreAsDebtor(object __instance, out FieldV2CoopHelpers.Scope __state)
        {
            __state = null;
            FieldV2CoopState state = MP.IsInMultiplayer ? FieldV2CoopState.Of() : null;
            if (state == null || memoriesF.GetValue(__instance) is not IList records)
                return;

            Faction first = null;
            int now = Find.TickManager.TicksGame;
            foreach ((FieldInfo due, Dictionary<int, int> debts) in new[] { (vengeTickF, state.siegeVengeance), (comebackTickF, state.siegeComeback) })
            {
                foreach (object memory in records)
                {
                    int tick = (int)due.GetValue(memory);
                    Faction debtor = tick > 0 && tick <= now ? ResolveDebtor(memoryFactionF.GetValue(memory) as Faction, debts) : null;
                    if (debtor == null)
                        continue;
                    first ??= debtor;
                    if (debtor != first)
                        due.SetValue(memory, now + PostponeTicks);
                }
            }
            if (first != null)
                __state = FieldV2CoopHelpers.Enter(FieldV2CoopHelpers.Home(first), first);
        }

        private static Faction ResolveDebtor(Faction attacker, Dictionary<int, int> debts)
        {
            List<Faction> players = FieldV2CoopHelpers.RealPlayers();
            Faction recorded = attacker != null && debts.TryGetValue(attacker.loadID, out int id)
                ? players.Find(p => p.loadID == id)
                : null;
            return recorded ?? players.Find(p => FieldV2CoopHelpers.Home(p) != null);
        }

        private static Exception FinLeave(FieldV2CoopHelpers.Scope __state, Exception __exception)
        {
            __state?.Leave();
            return __exception;
        }
    }
}
