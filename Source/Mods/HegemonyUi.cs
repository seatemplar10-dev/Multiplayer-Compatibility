using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Hegemony - Faction Territories and Vassalage 2 by Jaeger972: player UI off in multiplayer</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3825320105"/>
    [MpCompatFor("jaeger972.factionterritories2")]
    public class HegemonyUi
    {
        // Stage 1 "AI world" (heg_stage1_targets.md Part 2). No Hegemony player action is synced, so in multiplayer every
        // player-facing provider is skipped and the AI simulation keeps running. Single player is unchanged (OWNER-29-4):
        // every hook checks MP.IsInMultiplayer first, nothing is unpatched and no def is changed.
        // Hegemony patches in its Mod constructor and the module order against it is not fixed, so patch after loading.
        // Gap: other Hegemony windows (DiplomacyLedgerWindow, LogisticsHub, ...) opened from elsewhere are not guarded.
        // Stage 2: with the private co-op fork (FactionTerritories2.RealmSync, slice S1a) the synced screens and gizmos stay on.
        // Letters are on when the fork has slice S1b (RealmSync.LettersActive).

        private const string Ns = "FactionTerritories2.";
        private const string HegemonyHarmonyId = "jaeger972.factionterritories2";
        private const string VassalageButton = "FT2_Vassalage";

        private static Assembly hegemonyAssembly;
        private static Assembly frameworkAssembly;
        private static int rebuiltMethods;

        public HegemonyUi(ModContentPack mod)
        {
            // In game this only queues LatePatch. The catch is for runs outside the game (no Prefs), where it throws.
            try
            {
                LongEventHandler.ExecuteWhenFinished(LatePatch);
            }
            catch (Exception e)
            {
                Log.Error($"[MP Compat] Hegemony UI: could not queue the late patch, Hegemony UI stays on in multiplayer. {e}");
            }
        }

        private static void LatePatch()
        {
            hegemonyAssembly = AccessTools.TypeByName(Ns + "ModEntry")?.Assembly;
            frameworkAssembly = AccessTools.TypeByName("JaegerUtilityFramework.WorkQueue")?.Assembly;
            BindCoreUi();
            PatchOutpostChoice(); // FIXES row 479

            // G5, F1: Hegemony void postfixes. Skipped, they leave the vanilla __result and ref args as they are.
            // F1 stays skipped with the fork: MP syncs every WorldObject.GetFloatMenuOptions(caravan) click (SyncActions.cs:31,
            // SyncAction.cs:47), so its option would open the incite confirm on every PC, and its two options share one lambda
            // (SyncAction.cs:102, first match). The G1 gizmo offers the same order.
            Prefix(nameof(SkipInMultiplayer),
                "EnvoyOfferCommands:Postfix",        // G5 Pawn.GetGizmos
                "CaravanIncitementOptions:Postfix",  // F1 Settlement.GetFloatMenuOptions
                "PopulationContributionMenus:Postfix"); // Settlement.GetFloatMenuOptions shared-lambda collision
            // Stage 2 (co-op fork S7): G1, G2 add only synced items. F4's pods launch through MP's synced
            // CompLaunchable.TryLaunch with the arrival action exposed (SyncMethods.cs:182); ArrivalAtSupplyPods saves its
            // settlement and realm.
            Prefix(nameof(SkipUnlessCoreUi),
                "CaravanIncitementCommands:Postfix", // G1 Settlement.GetCaravanGizmos
                "InvasionJoinCommand:Postfix",       // G2 Settlement.GetCaravanGizmos
                "SupplyPodOptions:Postfix");         // F4 Settlement.GetTransportersFloatMenuOptions

            // G6, G7, G11: passthrough iterator postfixes (rule B). A plain skip would return null and drop the vanilla
            // gizmos, so the prefix returns the incoming enumerable unchanged.
            // Stage 2 (co-op fork S1a, review fix): these are synced. Shown when RealmSync.CoreUiActive, else hidden as in
            // Stage 1. G11's tax gizmo reads the account without creating it in MP and its toggle is DiplomacyFullActions.TaxRefusal.
            Prefix(nameof(PassThroughUnlessCoreUi),
                "FealtyMapCommands:Postfix",     // G6 Pawn.GetGizmos
                "FealtyColonyCommands:Postfix",  // G7 WorldObject.GetGizmos
                "TerritorialTaxGizmo:Postfix");  // G11 Settlement.GetGizmos
            // G4 adds Found town (synced) and the other founding gizmos. It runs, and a last postfix on Caravan.GetGizmos keeps
            // only the marked S1a items of it. Without the fork the old skip stays.
            Prefix(nameof(SkipUnlessCoreUi), "PlayerFoundingGizmo:Postfix"); // G4 Caravan.GetGizmos
            // Stage 2 (co-op fork S3): both add only synced items (outpost site building, site feature upgrade).
            Prefix(nameof(SkipUnlessCoreUi),
                "OutpostFacilityGizmos:Postfix",      // G8 WorldObject.GetGizmos
                "OrbitalSiteFeatureCommand:Postfix"); // G10 MapParent.GetGizmos
            // Stage 2 (co-op fork S8): the tile preview gizmo is a synced item, and the inspect button opens the read-only
            // preview whose Send settlers button is synced (the fork hides its landmark editor in MP).
            Prefix(nameof(SkipUnlessCoreUi),
                "CaravanTilePreview:Postfix",        // G3 Caravan.GetGizmos
                "TilePreviewInspectButton:Postfix"); // U2 WorldInspectPane.DoInspectPaneButtons
            // Stage 2 (co-op fork S5): F2 offers the supply caravan option only for the player's own vassal. G9 adds the
            // synced WD2 trade gizmos next to unsynced ones (endpoint selection, supporting settlement, WD2 upgrade funding),
            // so a last postfix on WorldObject.GetGizmos keeps only the marked items, as on Caravan.GetGizmos for G4.
            Prefix(nameof(SkipUnlessCoreUi),
                "SupplyCaravanOptions:Postfix",      // F2 Settlement.GetFloatMenuOptions
                "OutpostLinkGizmos:Postfix");        // G9 WorldObject.GetGizmos
            Patch(AccessTools.DeclaredMethod(typeof(Caravan), nameof(Caravan.GetGizmos)), "Caravan.GetGizmos", postfix: nameof(FilterToCoreUi), lastPostfix: true);
            Patch(AccessTools.DeclaredMethod(typeof(WorldObject), nameof(WorldObject.GetGizmos)), "WorldObject.GetGizmos", postfix: nameof(FilterToCoreUi), lastPostfix: true);

            // F3, U1, T7: Hegemony bool prefixes (rule C). Skipped with __result = true, so vanilla runs as without Hegemony.
            // T7 opens a confirm dialog from the synced caravan arrival; its button would attack on one PC only.
            Prefix(nameof(LetVanillaRun),
                "VassalTravelOptions:Prefix",      // F3 Settlement.GetFloatMenuOptions
                "DiplomaticAttackWarning:Prefix"); // T7 SettlementUtility.Attack
            // Stage 2 (co-op fork S6): the field army right-click menu sends only synced orders, and only for own armies.
            Prefix(nameof(LetVanillaRunUnlessCoreUi),
                "FieldArmyWorldRightClick:Prefix"); // U1 WorldSelector.HandleWorldClicks

            // C1, W1-W4: Hegemony's own overrides. Keep the vanilla base gizmos and options (dev, reform caravan, abandon,
            // map gizmos), remove only the items Hegemony or its framework made.
            Postfix(nameof(FilterGizmosKeepCoreUi),
                "SettlementComp:GetGizmos",      // C1 (Stage 2: keeps buy vassal, rename and the Vassalage button of S1a)
                "HegemonyOutpost:GetGizmos",     // W3 (Stage 2: keeps the S3 outpost site building gizmo)
                "LandmarkHolding:GetGizmos",     // W4 (Stage 2: keeps the S3 site feature upgrade gizmo)
                "ArmyMarker:GetGizmos",          // W1 (Stage 2: keeps the S6 field army gizmos)
                "SkirmishSite:GetGizmos",        // W2 (Stage 2: keeps the S6 Watch battle gizmo)
                "ArmyMarker:GetCaravanGizmos",   // W1 (Stage 2: keeps the S7 follow army gizmo)
                "SkirmishSite:GetCaravanGizmos"); // W2 (Stage 2: keeps the S7 join skirmish gizmo)
            Postfix(nameof(FilterFloatMenuOptionsKeepCoreUi),
                "ArmyMarker:GetFloatMenuOptions",    // W1
                "SkirmishSite:GetFloatMenuOptions"); // W2

            // T1, T2 (Factions tab buttons) and the other entry points to these two windows: close them in MP.
            // The row patches T1-T5 stay, so the Factions tab layout does not change.
            // Stage 2: the fork draws only its synced S1a parts of both windows in MP, so they stay open when CoreUiActive.
            Prefix(nameof(CloseWindowUnlessCoreUi),
                "StrategicDiplomacyWindow:DoWindowContents", // T2 "Manage agreements"
                "VassalageTab:DoWindowContents");            // T1 "Vassalage", M1

            // Letters (2e, 9k): one choke point for all 8 ChoiceLetter classes and every Hegemony message.
            Patch(AccessTools.DeclaredPropertyGetter(Ns + "HegemonyNotifications:Enabled"), "HegemonyNotifications.Enabled",
                prefix: nameof(NoNotifications));

            // M1: main button FT2_Vassalage. MainButtonsRoot draws a button only if Worker.Visible. The def uses the default
            // MainButtonWorker_ToggleTab, which keeps the base getter, so a postfix there hides it in MP only.
            Patch(AccessTools.DeclaredPropertyGetter(typeof(MainButtonWorker), nameof(MainButtonWorker.Visible)), "MainButtonWorker.Visible",
                postfix: nameof(HideVassalageButton));

            // Wave 3A: guard LandmarkHolding.get_Aspects in UI so inspecting a holding never mutates saved migration fields.
            InstallLandmarkAspectsUiGuard();

            // Rebuild: Hegemony's replacements of vanilla methods were JIT-compiled when Hegemony patched, and the JIT may
            // have inlined its small patch methods (and what they call) into them. A prefix on such a method is then
            // bypassed. Harmony marks a patched method no-inline, so one empty postfix on every method Hegemony patches
            // makes Harmony rebuild that replacement, which then calls through the detours of this module and of
            // Hegemony.cs (LatePatch runs after every mod constructor).
            foreach (var original in Harmony.GetAllPatchedMethods().ToList())
            {
                if (Harmony.GetPatchInfo(original)?.Owners.Contains(HegemonyHarmonyId) != true)
                    continue;

                try
                {
                    MpCompat.harmony.Patch(original, postfix: new HarmonyMethod(typeof(HegemonyUi), nameof(NoOpRebuild)));
                    rebuiltMethods++;
                }
                catch (Exception e)
                {
                    Log.Error($"[MP Compat] Hegemony UI: rebuilding {original.FullDescription()} failed. {e}");
                }
            }

            Log.Message($"[MP Compat] Hegemony UI: rebuilt {rebuiltMethods} methods patched by Hegemony.");
        }

        private static void Prefix(string patch, params string[] targets)
        {
            foreach (var target in targets)
                Patch(AccessTools.DeclaredMethod(Ns + target), target, prefix: patch);
        }

        private static void Postfix(string patch, params string[] targets)
        {
            foreach (var target in targets)
                Patch(AccessTools.DeclaredMethod(Ns + target), target, postfix: patch);
        }

        private static void Patch(MethodBase method, string target, string prefix = null, string postfix = null, bool lastPostfix = false)
        {
            if (method == null)
            {
                Log.Error($"[MP Compat] Hegemony UI: {target} not found, its UI stays on in multiplayer.");
                return;
            }

            try
            {
                var postfixMethod = postfix == null ? null : new HarmonyMethod(typeof(HegemonyUi), postfix);
                if (postfixMethod != null && lastPostfix)
                    postfixMethod.priority = Priority.Last;
                MpCompat.harmony.Patch(method,
                    prefix: prefix == null ? null : new HarmonyMethod(typeof(HegemonyUi), prefix),
                    postfix: postfixMethod);
            }
            catch (Exception e)
            {
                Log.Error($"[MP Compat] Hegemony UI: patching {target} failed, its UI stays on in multiplayer. {e}");
            }
        }

        private static void NoOpRebuild()
        {
        }

        private static bool SkipInMultiplayer() => !MP.IsInMultiplayer;

        // Stage 2: the co-op fork's FactionTerritories2.RealmSync (S1a). Absent in the Workshop DLL: then CoreUi is false.
        private static Func<bool> coreUiActive;
        private static Func<object, bool> isCoreUi;
        private static Func<bool> lettersActive;

        private static void BindCoreUi()
        {
            var realmSync = AccessTools.TypeByName(Ns + "RealmSync");
            if (realmSync == null)
                return;

            var active = AccessTools.PropertyGetter(realmSync, "CoreUiActive");
            var marked = AccessTools.DeclaredMethod(realmSync, "IsCoreUi", [typeof(object)]);
            if (active == null || marked == null)
            {
                Log.Error("[MP Compat] Hegemony UI: RealmSync has no CoreUiActive/IsCoreUi, the co-op fork UI stays hidden in multiplayer.");
                return;
            }

            coreUiActive = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), active);
            isCoreUi = (Func<object, bool>)Delegate.CreateDelegate(typeof(Func<object, bool>), marked);

            // Slice S1b: the fork routes each letter to its realm and makes unsynced letter choices info-only in MP.
            var letters = AccessTools.PropertyGetter(realmSync, "LettersActive");
            if (letters != null)
                lettersActive = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), letters);
            Log.Message("[MP Compat] Hegemony UI: co-op fork found, its synced S1a screens and gizmos stay on in multiplayer.");
        }

        // Review M3: also needs the realm hooks live. Without them (binding failed, no Spectator, not multifaction) the
        // fork's owner guards fall back to Faction.OfPlayer for both players, so the lifts stay off (Stage 1).
        private static bool CoreUi => coreUiActive != null && coreUiActive() && HegemonyRealms.RealmsActive;

        private static bool IsCoreUi(object item) => isCoreUi != null && isCoreUi(item);

        private static bool SkipUnlessCoreUi() => !MP.IsInMultiplayer || CoreUi;

        private static bool PassThroughUnlessCoreUi(object[] __args, ref IEnumerable<Gizmo> __result)
            => CoreUi || PassThroughGizmos(__args, ref __result);

        private static bool CloseWindowUnlessCoreUi(object __instance) => CoreUi || CloseWindow(__instance);

        // Lazy filters: the fork marks an item while its iterator yields it, so the mark is set before the check.
        private static void FilterGizmosKeepCoreUi(ref IEnumerable<Gizmo> __result)
        {
            if (MP.IsInMultiplayer && __result != null)
            {
                var keepCore = CoreUi;
                __result = __result.Where(gizmo => !FromHegemony(gizmo) || (keepCore && IsCoreUi(gizmo)));
            }
        }

        private static void FilterToCoreUi(ref IEnumerable<Gizmo> __result)
        {
            if (CoreUi && __result != null)
                __result = __result.Where(gizmo => !FromHegemony(gizmo) || IsCoreUi(gizmo));
        }

        // Hegemony: IEnumerable<Gizmo> Postfix(IEnumerable<Gizmo> __result, X __instance). __args[0] is the vanilla result.
        private static bool PassThroughGizmos(object[] __args, ref IEnumerable<Gizmo> __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            __result = (IEnumerable<Gizmo>)__args[0];
            return false;
        }

        private static bool LetVanillaRunUnlessCoreUi(ref bool __result) => CoreUi || LetVanillaRun(ref __result);

        private static bool LetVanillaRun(ref bool __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            __result = true;
            return false;
        }

        private static void FilterFloatMenuOptionsKeepCoreUi(ref IEnumerable<FloatMenuOption> __result)
        {
            if (MP.IsInMultiplayer && __result != null)
            {
                var keepCore = CoreUi;
                __result = __result.Where(option => !FromHegemony(option) || (keepCore && IsCoreUi(option)));
            }
        }

        // Made by Hegemony or its framework: the type, or the click delegate (lambdas live in compiler-generated nested types).
        private static bool FromHegemony(object item) => item switch
        {
            null => false,
            _ when FromHegemony(item.GetType()) => true,
            Command_Action action => FromHegemony(action.action),
            Command_Toggle toggle => FromHegemony(toggle.toggleAction) || FromHegemony(toggle.isActive),
            FloatMenuOption option => FromHegemony(option.action),
            _ => false,
        };

        private static bool FromHegemony(Delegate del) => del != null && FromHegemony(del.Method.DeclaringType);

        private static bool FromHegemony(Type type)
        {
            var assembly = type?.Assembly;
            return assembly != null && (assembly == hegemonyAssembly || assembly == frameworkAssembly);
        }

        private static bool CloseWindow(object __instance)
        {
            if (!MP.IsInMultiplayer)
                return true;

            ((Window)__instance).Close(false);
            return false;
        }

        private static bool NoNotifications(ref bool __result)
        {
            if (!MP.IsInMultiplayer || (lettersActive != null && lettersActive()))
                return true;

            __result = false;
            return false;
        }

        private static void HideVassalageButton(MainButtonWorker __instance, ref bool __result)
        {
            if (__result && MP.IsInMultiplayer && !CoreUi && __instance.def?.defName == VassalageButton)
                __result = false;
        }

        // FIXES row 479. WD2 settlement purchase in the co-op fork (WorldDominationConversion). After a load the world tick
        // (Wd2ConversionPopulation.WorldComponentTick) calls WorldDominationConversion.Reopen, which adds
        // TSA_WorldDomination.Dialog_OutpostSelection on every PC (the WD2 purchase arrival opens the same dialog). Its click runs
        // FinalizeOutpost, whose fork prefix ConvertOutpost makes and adds the outpost WorldObject and marks the record chosen on
        // the clicking PC only. In MP a click on such a purchase dialog (context fromSettlementBuy and a committed record on its
        // tile, the same test as ConvertOutpost) sends one SyncedChooseOutpost(tile, def) and does nothing here. The command runs
        // FinalizeOutpost on every PC, on this PC's open dialog for the tile or else on a new one built as Reopen builds it, and
        // closes the dialogs for that tile. The record is found by its saved tile, so every PC finds the same one. First command
        // wins: a later command or click for a chosen record does nothing. Other dialogs (no purchase context) are unchanged.
        private static ConstructorInfo outpostDialogCtor;
        private static FieldInfo outpostDialogTile, outpostDialogContext, outpostContextFromBuy, outpostTierField;
        private static MethodInfo outpostFinalize, outpostPopulationCurrent, outpostRecordAt;
        private static FieldInfo recordChosen, recordName, recordTier, recordPeople;
        private static Type outpostContextType;

        internal static void PatchOutpostChoice()
        {
            if (LabOff.Row(479))
            {
                Log.Message("[MP Compat] Hegemony UI: row 479 switched off by the lab, WD2 purchased outpost choice not synced");
                return;
            }

            var conversion = AccessTools.TypeByName(Ns + "WorldDominationConversion");
            var population = AccessTools.TypeByName(Ns + "Wd2ConversionPopulation");
            var record = AccessTools.TypeByName(Ns + "Wd2ConvertedPopulation");
            if (conversion == null || population == null || record == null)
            {
                Log.Error("[MP Compat] Hegemony UI: row 479: WorldDominationConversion/Wd2ConversionPopulation not found, the WD2 purchased outpost choice can desync");
                return;
            }

            var available = AccessTools.PropertyGetter(conversion, "Available");
            if (available == null || !(bool)available.Invoke(null, null))
            {
                Log.Message("[MP Compat] Hegemony UI: row 479: WD2 settlement purchase conversion not active, nothing to sync");
                return;
            }

            outpostDialogCtor = AccessTools.Field(conversion, "selection")?.GetValue(null) as ConstructorInfo;
            outpostDialogTile = AccessTools.Field(conversion, "selectionTile")?.GetValue(null) as FieldInfo;
            outpostDialogContext = AccessTools.Field(conversion, "context")?.GetValue(null) as FieldInfo;
            outpostContextFromBuy = AccessTools.Field(conversion, "fromBuy")?.GetValue(null) as FieldInfo;
            outpostTierField = AccessTools.Field(conversion, "tier")?.GetValue(null) as FieldInfo;
            outpostContextType = outpostDialogContext?.FieldType;
            outpostFinalize = outpostDialogCtor == null ? null
                : AccessTools.DeclaredMethod(outpostDialogCtor.DeclaringType, "FinalizeOutpost", [typeof(WorldObjectDef)]);
            outpostPopulationCurrent = AccessTools.PropertyGetter(population, "Current");
            outpostRecordAt = AccessTools.DeclaredMethod(population, "At", [typeof(int)]);
            recordChosen = AccessTools.DeclaredField(record, "chosen");
            recordName = AccessTools.DeclaredField(record, "name");
            recordTier = AccessTools.DeclaredField(record, "tier");
            recordPeople = AccessTools.DeclaredField(record, "people");
            if (outpostDialogCtor == null || outpostDialogTile == null || outpostDialogContext == null || outpostContextFromBuy == null
                || outpostTierField == null || outpostFinalize == null || outpostPopulationCurrent == null || outpostRecordAt == null
                || recordChosen == null || recordName == null || recordTier == null || recordPeople == null)
            {
                Log.Error("[MP Compat] Hegemony UI: row 479: Dialog_OutpostSelection.FinalizeOutpost or a WD2 purchase member not found, the WD2 purchased outpost choice can desync");
                return;
            }

            try
            {
                MP.RegisterSyncMethod(typeof(HegemonyUi), nameof(SyncedChooseOutpost));
                MpCompat.harmony.Patch(outpostFinalize,
                    prefix: new HarmonyMethod(typeof(HegemonyUi), nameof(PreFinalizeOutpost)) { priority = Priority.First });
            }
            catch (Exception e)
            {
                Log.Error($"[MP Compat] Hegemony UI: row 479: patching FinalizeOutpost failed, the WD2 purchased outpost choice can desync. {e}");
                return;
            }

            Log.Message("[MP Compat] Hegemony UI: row 479: WD2 purchased outpost choice synced");
        }

        private static object OutpostRecord(int tile)
        {
            var population = outpostPopulationCurrent.Invoke(null, null);
            return population == null ? null : outpostRecordAt.Invoke(population, [tile]);
        }

        private static bool IsPurchaseChoice(object dialog, out int tile, out object record)
        {
            tile = -1;
            record = null;
            var context = dialog == null ? null : outpostDialogContext.GetValue(dialog);
            if (context == null || !(bool)outpostContextFromBuy.GetValue(context))
                return false;
            tile = (int)outpostDialogTile.GetValue(dialog);
            record = OutpostRecord(tile);
            return record != null;
        }

        private static bool PreFinalizeOutpost(object __instance, WorldObjectDef __0)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || !IsPurchaseChoice(__instance, out var tile, out var record))
                return true;

            if (__0 != null && !(bool)recordChosen.GetValue(record))
                SyncedChooseOutpost(tile, __0);
            return false;
        }

        private static void SyncedChooseOutpost(int tile, WorldObjectDef def)
        {
            var record = def == null ? null : OutpostRecord(tile);
            if (record == null || (bool)recordChosen.GetValue(record))
                return;

            var openDialogs = new List<Window>();
            var windows = Current.Root?.uiRoot?.windows?.Windows;
            if (windows != null)
            {
                foreach (var window in windows)
                {
                    if (window.GetType() == outpostDialogCtor.DeclaringType && IsPurchaseChoice(window, out var openTile, out _) && openTile == tile)
                        openDialogs.Add(window);
                }
            }

            var dialog = openDialogs.Count > 0 ? openDialogs[0] : NewOutpostDialog(record);
            if (dialog != null)
                outpostFinalize.Invoke(dialog, [def]);

            foreach (var window in openDialogs)
            {
                if (window.IsOpen)
                    window.Close(false);
            }
        }

        // As WorldDominationConversion.Reopen builds it, without adding it to the window stack.
        private static object NewOutpostDialog(object record)
        {
            var name = (string)recordName.GetValue(record);
            var tier = Enum.ToObject(outpostTierField.FieldType, (int)recordTier.GetValue(record));
            var people = recordPeople.GetValue(record);
            var faction = people == null ? null : AccessTools.Field(people.GetType(), "originalFaction")?.GetValue(people);
            var tile = (int)AccessTools.Field(record.GetType(), "tile").GetValue(record);
            var context = Activator.CreateInstance(outpostContextType, [tile, name, -1, tier, faction, -1, true]);
            return outpostDialogCtor.Invoke([tile, name, -1, tier, context, null, false, null, null, false]);
        }

        // ---- Wave 3A: LandmarkHolding.get_Aspects UI read-only guard ----
        private static FieldInfo fHoldingAspects;
        private static MethodInfo mSiteEffectsAspects;

        private static void InstallLandmarkAspectsUiGuard()
        {
            try
            {
                var holdingT = AccessTools.TypeByName(Ns + "LandmarkHolding");
                var siteEffectsT = AccessTools.TypeByName(Ns + "SiteEffects");
                fHoldingAspects = holdingT == null ? null : AccessTools.DeclaredField(holdingT, "aspects");
                var mGetAspects = holdingT == null ? null : AccessTools.DeclaredPropertyGetter(holdingT, "Aspects");
                mSiteEffectsAspects = siteEffectsT == null ? null : AccessTools.DeclaredMethod(siteEffectsT, "Aspects", [typeof(PlanetTile)]);
                if (mGetAspects != null && fHoldingAspects != null && mSiteEffectsAspects != null)
                {
                    MpCompat.harmony.Patch(mGetAspects,
                        prefix: new HarmonyMethod(typeof(HegemonyUi), nameof(PreHoldingGetAspects)) { priority = Priority.First });
                    Log.Message("[MP Compat] Hegemony UI Wave3A: LandmarkHolding.get_Aspects UI read-only guard active.");
                }
            }
            catch (Exception ex)
            {
                Log.Error("[MP Compat] Hegemony UI Wave3A LandmarkHolding guard failed: " + ex);
            }
        }

        private static bool PreHoldingGetAspects(WorldObject __instance, ref object __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || __instance == null)
                return true;

            var cached = fHoldingAspects?.GetValue(__instance);
            if (cached != null)
            {
                __result = cached;
                return false;
            }
            __result = mSiteEffectsAspects.Invoke(null, [__instance.Tile]);
            return false;
        }
    }
}
