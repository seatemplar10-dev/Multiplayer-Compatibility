using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    internal enum LifecyclePriority
    {
        Early = 0,
        Normal = 1,
        Late = 2
    }

    /// <summary>
    /// Centralized reflection bridge to Multiplayer.Client.MpLifecycleEvents (Multiplayer.dll).
    /// Resolves the type and attaches one delegate per event once at startup, dispatching to MPCompat
    /// subscribers in explicit priority order (Early -> Normal -> Late) with zero per-call reflection.
    /// Falls back cleanly to centralized Harmony patches if MpLifecycleEvents is unavailable.
    /// </summary>
    internal static class MpLifecycleBridge
    {
        private const string LogPrefix = "[MPCompat - MpLifecycleBridge] ";
        private const string EventsTypeName = "Multiplayer.Client.MpLifecycleEvents";

        private static readonly List<Action<Faction>> factionEarly = new List<Action<Faction>>();
        private static readonly List<Action<Faction>> factionNormal = new List<Action<Faction>>();
        private static readonly List<Action<Faction>> factionLate = new List<Action<Faction>>();

        private static readonly List<Action> beforeClearEarly = new List<Action>();
        private static readonly List<Action> beforeClearNormal = new List<Action>();
        private static readonly List<Action> beforeClearLate = new List<Action>();

        private static readonly List<Action> afterClearEarly = new List<Action>();
        private static readonly List<Action> afterClearNormal = new List<Action>();
        private static readonly List<Action> afterClearLate = new List<Action>();

        private static readonly List<Action> stoppedEarly = new List<Action>();
        private static readonly List<Action> stoppedNormal = new List<Action>();
        private static readonly List<Action> stoppedLate = new List<Action>();

        private static bool initAttempted;
        private static bool factionBound;
        private static bool beforeClearBound;
        private static bool afterClearBound;
        private static bool stoppedBound;
        private static bool fallbackWarned;

        private static void EnsureBound(Harmony fallbackHarmony)
        {
            if (initAttempted) return;
            initAttempted = true;

            var eventsType = AccessTools.TypeByName(EventsTypeName);
            if (eventsType != null)
            {
                factionBound = TryAttachEvent<Action<Faction>>(eventsType, "OnFactionContextChanged", DispatchFactionContextChanged);
                beforeClearBound = TryAttachEvent<Action>(eventsType, "OnBeforeClearAllMapsAndWorld", DispatchBeforeClearAll);
                afterClearBound = TryAttachEvent<Action>(eventsType, "OnAfterClearAllMapsAndWorld", DispatchAfterClearAll);
                stoppedBound = TryAttachEvent<Action>(eventsType, "OnMultiplayerStopped", DispatchMultiplayerStopped);

                if (factionBound)
                {
                    Log.Message(LogPrefix + "Bound to Multiplayer.Client.MpLifecycleEvents.");
                    return;
                }
            }

            // Graceful fallback when running against an older Multiplayer.dll without MpLifecycleEvents.
            if (!fallbackWarned)
            {
                fallbackWarned = true;
                Log.Warning(LogPrefix + "Multiplayer.Client.MpLifecycleEvents.OnFactionContextChanged not found; falling back to centralized FactionContext/ChangeRealPlayerFaction Harmony patches.");
            }

            var h = fallbackHarmony ?? MpCompat.harmony;
            var push = AccessTools.DeclaredMethod("Multiplayer.Client.FactionContext:Push");
            var pop = AccessTools.DeclaredMethod("Multiplayer.Client.FactionContext:Pop");
            var change = AccessTools.DeclaredMethod("Multiplayer.Client.MultiplayerGame:ChangeRealPlayerFaction", new[] { typeof(Faction), typeof(bool) });
            if (push != null && pop != null && change != null)
            {
                h.Patch(push, postfix: new HarmonyMethod(typeof(MpLifecycleBridge), nameof(FallbackPushPostfix)));
                h.Patch(pop, postfix: new HarmonyMethod(typeof(MpLifecycleBridge), nameof(FallbackPopPostfix)));
                h.Patch(change, postfix: new HarmonyMethod(typeof(MpLifecycleBridge), nameof(FallbackChangePostfix)));
                factionBound = true;
            }
            else
            {
                Log.Error(LogPrefix + "Neither MpLifecycleEvents nor FactionContext.Push/Pop/ChangeRealPlayerFaction could be bound.");
            }
        }

        private static bool TryAttachEvent<TDelegate>(Type eventsType, string eventName, TDelegate handler) where TDelegate : Delegate
        {
            try
            {
                var ev = eventsType.GetEvent(eventName, BindingFlags.Public | BindingFlags.Static);
                if (ev == null)
                {
                    Log.Warning(LogPrefix + "Event " + EventsTypeName + "." + eventName + " not found.");
                    return false;
                }
                ev.AddEventHandler(null, handler);
                return true;
            }
            catch (Exception e)
            {
                Log.Error(LogPrefix + "Failed to subscribe to " + EventsTypeName + "." + eventName + ": " + e);
                return false;
            }
        }

        public static bool SubscribeFactionContextChanged(
            Action<Faction> handler,
            LifecyclePriority priority = LifecyclePriority.Normal,
            Harmony fallbackHarmony = null)
        {
            if (handler == null) return false;
            EnsureBound(fallbackHarmony);
            if (!factionBound) return false;

            var list = GetBucket(priority, factionEarly, factionNormal, factionLate);
            if (!list.Contains(handler))
                list.Add(handler);
            return true;
        }

        public static bool SubscribeBeforeClearAll(Action handler, LifecyclePriority priority = LifecyclePriority.Normal)
        {
            if (handler == null) return false;
            EnsureBound(null);
            if (!beforeClearBound) return false;

            var list = GetBucket(priority, beforeClearEarly, beforeClearNormal, beforeClearLate);
            if (!list.Contains(handler))
                list.Add(handler);
            return true;
        }

        public static bool SubscribeAfterClearAll(Action handler, LifecyclePriority priority = LifecyclePriority.Normal)
        {
            if (handler == null) return false;
            EnsureBound(null);
            if (!afterClearBound) return false;

            var list = GetBucket(priority, afterClearEarly, afterClearNormal, afterClearLate);
            if (!list.Contains(handler))
                list.Add(handler);
            return true;
        }

        public static bool SubscribeMultiplayerStopped(Action handler, LifecyclePriority priority = LifecyclePriority.Normal)
        {
            if (handler == null) return false;
            EnsureBound(null);
            if (!stoppedBound) return false;

            var list = GetBucket(priority, stoppedEarly, stoppedNormal, stoppedLate);
            if (!list.Contains(handler))
                list.Add(handler);
            return true;
        }

        private static List<T> GetBucket<T>(LifecyclePriority priority, List<T> early, List<T> normal, List<T> late)
        {
            switch (priority)
            {
                case LifecyclePriority.Early: return early;
                case LifecyclePriority.Late: return late;
                default: return normal;
            }
        }

        private static void DispatchFactionContextChanged(Faction faction)
        {
            InvokeList(factionEarly, faction, "OnFactionContextChanged(Early)");
            InvokeList(factionNormal, faction, "OnFactionContextChanged(Normal)");
            InvokeList(factionLate, faction, "OnFactionContextChanged(Late)");
        }

        private static void DispatchBeforeClearAll()
        {
            InvokeList(beforeClearEarly, "OnBeforeClearAllMapsAndWorld(Early)");
            InvokeList(beforeClearNormal, "OnBeforeClearAllMapsAndWorld(Normal)");
            InvokeList(beforeClearLate, "OnBeforeClearAllMapsAndWorld(Late)");
        }

        private static void DispatchAfterClearAll()
        {
            InvokeList(afterClearEarly, "OnAfterClearAllMapsAndWorld(Early)");
            InvokeList(afterClearNormal, "OnAfterClearAllMapsAndWorld(Normal)");
            InvokeList(afterClearLate, "OnAfterClearAllMapsAndWorld(Late)");
        }

        private static void DispatchMultiplayerStopped()
        {
            InvokeList(stoppedEarly, "OnMultiplayerStopped(Early)");
            InvokeList(stoppedNormal, "OnMultiplayerStopped(Normal)");
            InvokeList(stoppedLate, "OnMultiplayerStopped(Late)");
        }

        private static void InvokeList(List<Action<Faction>> list, Faction arg, string label)
        {
            for (int i = 0; i < list.Count; i++)
            {
                try { list[i](arg); }
                catch (Exception e) { Log.Error(LogPrefix + label + " subscriber error: " + e); }
            }
        }

        private static void InvokeList(List<Action> list, string label)
        {
            for (int i = 0; i < list.Count; i++)
            {
                try { list[i](); }
                catch (Exception e) { Log.Error(LogPrefix + label + " subscriber error: " + e); }
            }
        }

        // Fallback Harmony postfixes (only attached if MpLifecycleEvents is absent).
        private static void FallbackPushPostfix(Faction __result)
        {
            if (__result != null)
                DispatchFactionContextChanged(Faction.OfPlayerSilentFail);
        }

        private static void FallbackPopPostfix(Faction __result)
        {
            if (__result != null)
                DispatchFactionContextChanged(Faction.OfPlayerSilentFail);
        }

        private static void FallbackChangePostfix()
        {
            DispatchFactionContextChanged(Faction.OfPlayerSilentFail);
        }
    }
}
