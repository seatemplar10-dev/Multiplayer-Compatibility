using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>FULL1127 class B wave B2 (cu12): UI writes with no MP sync, one class per mod.</summary>
    internal static class FullCustB2
    {
        public const string LogB2 = "[MPCompat - FULL1127 B2] ";

        public static void Patch(MethodBase m, string pre, string post, Type owner, string what)
        {
            if (m == null) { Log.Error(LogB2 + what + ": target method not found"); return; }
            MpCompat.harmony.Patch(m,
                prefix: pre == null ? null : new HarmonyMethod(owner, pre),
                postfix: post == null ? null : new HarmonyMethod(owner, post));
        }

        public static void WatchEnd()
        {
            if (MP.IsInMultiplayer) MP.WatchEnd();
        }

        /// <summary>First field of a (nested) closure object whose value is of type T (searches nested closures).</summary>
        public static T FindClosureValue<T>(object closure, int depth = 0) where T : class
        {
            if (closure == null || depth > 3) return null;
            foreach (var f in closure.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                var v = f.GetValue(closure);
                if (v is T t) return t;
            }
            foreach (var f in closure.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (f.FieldType.Name.Contains("DisplayClass"))
                {
                    var r = FindClosureValue<T>(f.GetValue(closure), depth + 1);
                    if (r != null) return r;
                }
            }
            return null;
        }
    }

    /// <summary>UI Rethemed Colonist Card: CareButtons replaces the vanilla care widget, so the MP watch around the vanilla UI is skipped.
    /// selfTend toggle = watched field; medCare float menu lambdas = replaced by a synced setter.</summary>
    [MpCompatFor("lazyfridaystudio.uirethemed.colonistcard")]
    class FullCuColonistCard
    {
        static ISyncField selfTendField;

        public FullCuColonistCard(ModContentPack mod)
        {
            var t = AccessTools.TypeByName("UIRethemed.ColonistCard.CareButtons");
            if (t == null) { Log.Error(FullCustB2.LogB2 + "colonistcard: CareButtons not found"); return; }
            selfTendField = MpCompat.GetOrRegisterSyncField(typeof(Pawn_PlayerSettings), nameof(Pawn_PlayerSettings.selfTend));
            var selfTendM = AccessTools.Method(t, "SelfTend");
            if (selfTendM != null)
                MpCompat.harmony.Patch(selfTendM,
                    prefix: new HarmonyMethod(typeof(FullCuColonistCard), nameof(PreSelfTend)),
                    finalizer: new HarmonyMethod(typeof(FullCuColonistCard), nameof(FinSelfTend)));
            else
                Log.Error(FullCustB2.LogB2 + "colonistcard SelfTend: target method not found");
            FullCustB2.Patch(AccessTools.Method(t, "MedicineOptions"), null, nameof(PostMedicineOptions), typeof(FullCuColonistCard), "colonistcard MedicineOptions");
            MP.RegisterSyncMethod(typeof(FullCuColonistCard), nameof(SetMedCare));
            Log.Message(FullCustB2.LogB2 + "UI Rethemed Colonist Card: selfTend watch (finalizer-guarded) + medCare synced setter registered");
        }

        static void PreSelfTend(Pawn pawn, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || pawn?.playerSettings == null) return;
            MP.WatchBegin();
            selfTendField.Watch(pawn.playerSettings);
            __state = true;
        }

        static void FinSelfTend(bool __state)
        {
            if (__state) MP.WatchEnd();
        }

        static void PostMedicineOptions(List<FloatMenuOption> __result, Pawn pawn)
        {
            if (!MP.IsInMultiplayer || __result == null) return;
            for (int i = 0; i < 5 && i < __result.Count; i++)
            {
                var care = (MedicalCareCategory)i;
                var p = pawn;
                Action act = () => SetMedCare(p, care);
                var prop = AccessTools.Property(typeof(FloatMenuOption), "Action");
                if (prop != null && prop.CanWrite) prop.SetValue(__result[i], act);
                else AccessTools.Field(typeof(FloatMenuOption), "action")?.SetValue(__result[i], act);
            }
        }

        static void SetMedCare(Pawn pawn, MedicalCareCategory care)
        {
            if (pawn?.playerSettings != null) pawn.playerSettings.medCare = care;
        }
    }

    /// <summary>UI Rethemed Core: ManageAreasWindow.Copy (private instance of a Window) is replaced by a synced static taking the map and the source area.</summary>
    [MpCompatFor("lazyfridaystudio.uirethemed.core")]
    class FullCuCoreAreaCopy
    {
        static FieldInfo mapField;

        public FullCuCoreAreaCopy(ModContentPack mod)
        {
            var t = AccessTools.TypeByName("UIRethemed.Core.ManageAreasWindow");
            var m = t == null ? null : AccessTools.Method(t, "Copy");
            if (m == null) { Log.Error(FullCustB2.LogB2 + "core: ManageAreasWindow.Copy not found"); return; }
            mapField = AccessTools.Field(t, "map");
            FullCustB2.Patch(m, nameof(PreCopy), null, typeof(FullCuCoreAreaCopy), "core Copy");
            MP.RegisterSyncMethod(typeof(FullCuCoreAreaCopy), nameof(SyncCopy));
            Log.Message(FullCustB2.LogB2 + "UI Rethemed Core: ManageAreasWindow.Copy -> synced SyncCopy registered");
        }

        static bool PreCopy(object __instance, Area area)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || area == null) return true;
            var map = mapField?.GetValue(__instance) as Map;
            if (map == null) return true;
            SyncCopy(map, area);
            return false;
        }

        static void SyncCopy(Map map, Area area)
        {
            if (map.areaManager.TryMakeNewAllowed(out Area_Allowed val))
            {
                foreach (var c in area.ActiveCells) val[c] = true;
            }
            else
                Messages.Message("MaxAreasReached".Translate(10), MessageTypeDefOf.RejectInput, true);
        }
    }

    /// <summary>UI Rethemed Work: WorkTab.ToggleManual flips PlaySettings.useWorkPriorities on one PC.</summary>
    [MpCompatFor("lazyfridaystudio.uirethemed.work")]
    class FullCuWorkToggleManual
    {
        public FullCuWorkToggleManual(ModContentPack mod)
        {
            var t = AccessTools.TypeByName("UIRethemed.Work.WorkTab");
            var m = t == null ? null : AccessTools.Method(t, "ToggleManual");
            if (m == null) { Log.Error(FullCustB2.LogB2 + "work: WorkTab.ToggleManual not found"); return; }
            MP.RegisterSyncMethod(m);
            Log.Message(FullCustB2.LogB2 + "UI Rethemed Work: WorkTab.ToggleManual synced registered");
        }
    }

    /// <summary>MechTab: DoManualPrioritiesCheckbox writes PlaySettings.useWorkPriorities through a ref checkbox.</summary>
    [MpCompatFor("spacemoth.mechtab")]
    class FullCuMechTabManual
    {
        static ISyncField useField;

        public FullCuMechTabManual(ModContentPack mod)
        {
            var t = AccessTools.TypeByName("SM_MechTab.SM_MainTabWindow_MechsWork");
            var m = t == null ? null : AccessTools.Method(t, "DoManualPrioritiesCheckbox");
            if (m == null) { Log.Error(FullCustB2.LogB2 + "mechtab: DoManualPrioritiesCheckbox not found"); return; }
            // cu22: MP itself syncs PlaySettings.useWorkPriorities (Multiplayer.Client.SyncFields.SyncUseWorkPriorities, path
            // Verse.Current/Game/playSettings). A path-less RegisterSyncField(typeof(PlaySettings), ...) failed validation
            // (non-serializable type RimWorld.PlaySettings) and threw on Watch from the UI, so reuse MP's field.
            useField = AccessTools.Field(AccessTools.TypeByName("Multiplayer.Client.SyncFields"), "SyncUseWorkPriorities")?.GetValue(null) as ISyncField;
            if (useField == null) { Log.Error(FullCustB2.LogB2 + "mechtab: MP SyncUseWorkPriorities not found"); return; }
            FullCustB2.Patch(m, nameof(Pre), nameof(Post), typeof(FullCuMechTabManual), "mechtab");
            Log.Message(FullCustB2.LogB2 + "MechTab: useWorkPriorities watch registered");
        }

        static void Pre()
        {
            if (!MP.IsInMultiplayer || Current.Game?.playSettings == null) return;
            MP.WatchBegin();
            useField.Watch();
        }

        static void Post() => FullCustB2.WatchEnd();
    }

    /// <summary>Hospitality: GuestUtility.Adopt is synced, and ChoiceLetter_GuestJoinRequest.Option_Accept runs DontGetUpset() + Adopt() + RemoveLetter() atomically inside one synced command (local camera jump only on clicking peer).</summary>
    [MpCompatFor("orion.hospitality")]
    class FullCuHospitalityAdopt
    {
        static MethodInfo adoptM;
        static MethodInfo dontGetUpsetM;
        static FieldInfo letterGuestF;
        static Type joinRequestLetterT;
        static Type lordJobVisitColonyT;
        static FieldInfo getUpsetWhenLostF;

        public FullCuHospitalityAdopt(ModContentPack mod)
        {
            var t = AccessTools.TypeByName("Hospitality.Utilities.GuestUtility");
            adoptM = t == null ? null : AccessTools.Method(t, "Adopt");
            if (adoptM == null) { Log.Error(FullCustB2.LogB2 + "hospitality: GuestUtility.Adopt not found"); return; }
            MP.RegisterSyncMethod(adoptM);

            joinRequestLetterT = AccessTools.TypeByName("Hospitality.ChoiceLetter_GuestJoinRequest");
            lordJobVisitColonyT = AccessTools.TypeByName("Hospitality.LordJob_VisitColony");
            getUpsetWhenLostF = lordJobVisitColonyT == null ? null : AccessTools.Field(lordJobVisitColonyT, "getUpsetWhenLost");
            if (joinRequestLetterT != null)
            {
                letterGuestF = AccessTools.Field(joinRequestLetterT, "guest");
                dontGetUpsetM = AccessTools.DeclaredMethod(joinRequestLetterT, "DontGetUpset", Type.EmptyTypes);
                MethodInfo acceptLambda = null;
                try { acceptLambda = MpMethodUtil.GetLambda(joinRequestLetterT, "Option_Accept", MethodType.Getter, lambdaOrdinal: 0); }
                catch { }

                if (acceptLambda != null && letterGuestF != null && dontGetUpsetM != null && lordJobVisitColonyT != null && getUpsetWhenLostF != null)
                {
                    MP.RegisterSyncMethod(typeof(FullCuHospitalityAdopt), nameof(SyncAcceptGuestJoinRequest));
                    MpCompat.harmony.Patch(acceptLambda, prefix: new HarmonyMethod(typeof(FullCuHospitalityAdopt), nameof(PreOptionAccept)) { priority = Priority.First });
                    MpCompat.harmony.Patch(dontGetUpsetM, prefix: new HarmonyMethod(typeof(FullCuHospitalityAdopt), nameof(GuardDontGetUpset)) { priority = Priority.First });
                }
                else
                {
                    Log.Error(FullCustB2.LogB2 + "hospitality: ChoiceLetter_GuestJoinRequest.Option_Accept lambda or required fields not found; join-request letter sync not installed");
                }
            }

            Log.Message(FullCustB2.LogB2 + "Hospitality: GuestUtility.Adopt + ChoiceLetter_GuestJoinRequest.Option_Accept atomic sync registered");
        }

        static bool GuardDontGetUpset() => !MP.IsInMultiplayer || MP.IsExecutingSyncCommand;

        static bool PreOptionAccept(ChoiceLetter __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || __instance == null)
                return true;

            var guest = letterGuestF?.GetValue(__instance) as Pawn;
            if (guest != null && guest.Map != null)
                CameraJumper.TryJump(guest.Position, guest.Map);
            SyncAcceptGuestJoinRequest(__instance.ID, guest);
            return false;
        }

        static void SyncAcceptGuestJoinRequest(int letterId, Pawn guest)
        {
            // LetterStack is per-PC (multifaction filters & local right-click dismiss). Look up the letter
            // purely for optional local removal; NEVER return early when missing so every PC runs Adopt identically.
            ChoiceLetter letter = null;
            var letters = Find.LetterStack?.LettersListForReading;
            if (letters != null)
            {
                for (int i = 0; i < letters.Count; i++)
                {
                    if (letters[i] is ChoiceLetter cl && cl.ID == letterId && joinRequestLetterT.IsInstanceOfType(cl))
                    {
                        letter = cl;
                        break;
                    }
                }
            }

            var resolvedGuest = guest;
            if (resolvedGuest == null || !resolvedGuest.Spawned || resolvedGuest.Dead || resolvedGuest.Destroyed
                || (resolvedGuest.Faction != null && resolvedGuest.Faction.IsPlayer))
            {
                if (letter != null) Find.LetterStack.RemoveLetter(letter);
                return;
            }

            var lord = Verse.AI.Group.LordUtility.GetLord(resolvedGuest);
            if (lord != null && lord.ownedPawns != null && lord.ownedPawns.Count == 1
                && lordJobVisitColonyT != null && lordJobVisitColonyT.IsInstanceOfType(lord.LordJob))
            {
                getUpsetWhenLostF?.SetValue(lord.LordJob, false);
            }
            adoptM?.Invoke(null, new object[] { resolvedGuest });
            if (letter != null) Find.LetterStack.RemoveLetter(letter);
        }
    }

    /// <summary>OmniTab: CraftBillService.AddBill builds a bill, edits its filter/targetCount/quality and adds it to a table on one PC. Replaced by a synced static
    /// (recipe option rebuilt on every PC from RecipeDef + Precept).</summary>
    [MpCompatFor("scheigster.omnitab")]
    class FullCuOmniTabAddBill
    {
        static MethodInfo addBill;
        static ConstructorInfo optionCtor;
        static MethodInfo instanceGetter;
        static FieldInfo recipeF, preceptF;

        public FullCuOmniTabAddBill(ModContentPack mod)
        {
            var t = AccessTools.TypeByName("OmniTab.Services.Crafting.CraftBillService");
            var o = AccessTools.TypeByName("OmniTab.Services.Crafting.CraftRecipeOption");
            addBill = t == null ? null : AccessTools.Method(t, "AddBill");
            if (addBill == null || o == null) { Log.Error(FullCustB2.LogB2 + "omnitab: CraftBillService.AddBill / CraftRecipeOption not found"); return; }
            optionCtor = AccessTools.Constructor(o, new[] { typeof(RecipeDef), typeof(Precept_ThingStyle) });
            instanceGetter = AccessTools.PropertyGetter(t, "Instance");
            recipeF = AccessTools.Field(o, "Recipe");
            preceptF = AccessTools.Field(o, "Precept");
            FullCustB2.Patch(addBill, nameof(PreAdd), null, typeof(FullCuOmniTabAddBill), "omnitab");
            MP.RegisterSyncMethod(typeof(FullCuOmniTabAddBill), nameof(SyncAdd));
            Log.Message(FullCustB2.LogB2 + "OmniTab: CraftBillService.AddBill -> synced SyncAdd registered");
        }

        static bool PreAdd(ThingDef product, object recipeOption, ThingDef effectiveMaterial, QualityCategory selectedQuality, Building_WorkTable table)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand || recipeOption == null || table == null) return true;
            var recipe = recipeF.GetValue(recipeOption) as RecipeDef;
            if (recipe == null) return true;
            SyncAdd(product, recipe, preceptF.GetValue(recipeOption) as Precept, effectiveMaterial, selectedQuality, table);
            return false;
        }

        static void SyncAdd(ThingDef product, RecipeDef recipe, Precept precept, ThingDef effectiveMaterial, QualityCategory selectedQuality, Building_WorkTable table)
        {
            var option = optionCtor.Invoke(new object[] { recipe, precept as Precept_ThingStyle });
            addBill.Invoke(instanceGetter.Invoke(null, null), new object[] { product, option, effectiveMaterial, selectedQuality, table });
        }
    }

    /// <summary>Stockpile It: the two float menu lambdas call settings.filter.SetAllow on a live storage filter with no DrawnThingFilter (MP prefix lets it run locally).
    /// Each lambda is replaced by a synced static taking the StorageSettings and the defs.</summary>
    [MpCompatFor("sk.stockpileit")]
    class FullCuStockpileIt
    {
        public FullCuStockpileIt(ModContentPack mod)
        {
            var t = AccessTools.TypeByName("Stockpile_It_.StorageMenuUtility");
            if (t == null) { Log.Error(FullCustB2.LogB2 + "stockpileit: StorageMenuUtility not found"); return; }
            Reg(t, "<>c__DisplayClass0_1", "<CreateAddToStorageOption>b__0", nameof(PreSingle));
            Reg(t, "<>c__DisplayClass1_0", "<CreateAddSelectedItemsToStorageOption>b__2", nameof(PreMany));
            MP.RegisterSyncMethod(typeof(FullCuStockpileIt), nameof(SyncAllow));
            Log.Message(FullCustB2.LogB2 + "Stockpile It: add-to-storage float menu lambdas -> synced SyncAllow registered");
        }

        static void Reg(Type t, string cls, string method, string pre)
        {
            var nested = t.GetNestedType(cls, BindingFlags.NonPublic | BindingFlags.Public);
            var m = nested == null ? null : AccessTools.Method(nested, method);
            FullCustB2.Patch(m, pre, null, typeof(FullCuStockpileIt), "stockpileit " + method);
        }

        static bool PreSingle(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var settings = FullCustB2.FindClosureValue<StorageSettings>(__instance);
            var def = FullCustB2.FindClosureValue<ThingDef>(__instance);
            if (settings == null || def == null) return true;
            SyncAllow(settings, new List<ThingDef> { def });
            return false;
        }

        static bool PreMany(object __instance)
        {
            if (!MP.IsInMultiplayer || MP.IsExecutingSyncCommand) return true;
            var settings = FullCustB2.FindClosureValue<StorageSettings>(__instance);
            var defs = FullCustB2.FindClosureValue<List<ThingDef>>(__instance);
            if (settings == null || defs == null) return true;
            // the lambda re-checks parent settings and Allows per def at click time; keep that on the clicking side, then sync the result
            var parent = FindParent(__instance, settings);
            var todo = defs.Where(d => (parent == null || parent.AllowedToAccept(d)) && !settings.filter.Allows(d)).ToList();
            if (todo.Count > 0) SyncAllow(settings, todo);
            return false;
        }

        static StorageSettings FindParent(object closure, StorageSettings settings)
        {
            foreach (var f in closure.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                if (f.FieldType == typeof(StorageSettings) && f.GetValue(closure) is StorageSettings s && s != settings) return s;
            return null;
        }

        static void SyncAllow(StorageSettings settings, List<ThingDef> defs)
        {
            foreach (var d in defs) settings.filter.SetAllow(d, true);
        }
    }
}
