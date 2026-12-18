using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>JecsTools by jecrell and contributors</summary>
    /// <see href="https://github.com/jecrell/JecsTools"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=932008009"/>
    [MpCompatFor("jecrell.jecstools")]
    [MpCompatFor("zal.jecslitels")]
    [MpCompatFor("zal.jecsliterwom")]
    public class JecsTools
    {
        #region Main patch

        private static bool patched = false;

        public JecsTools(ModContentPack mod)
        {
            if (patched)
                return;
            patched = true;

            const int totalPatchCount = 5;
            var patchedElementsCount = 0;

            // AbilityUser
            if (PatchAbilities())
                patchedElementsCount++;

            // CompActivatableEffect
            {
                // Deactivate/Activate gizmo
                var type = AccessTools.TypeByName("CompActivatableEffect.CompActivatableEffect");
                if (type != null)
                {
                    MpCompat.RegisterLambdaMethod(type, "EquippedGizmos", 0, 1);
                    patchedElementsCount++;
                }
            }

            // CompInstalledPart
            {
                // 1.6: InstalledPartFloatMenuPatch.GetFloatMenus was replaced by a static constructor that
                // registers the same float menu with FloatMenuOptionProvider_HumanlikeOrders. The install
                // target callback (old lambda 3) is lambda 2 of that static constructor.
                // It lives in a closure class (<>c__DisplayClass0_0: groundPart, curThing, pawn), not on the type,
                // so it must be synced as a delegate - a sync method would need a writer for the closure type
                // ("No writer for type ...+<>c__DisplayClass0_0" when the target is picked).
                var type = AccessTools.TypeByName("CompInstalledPart.InstalledPartFloatMenuRegistration");
                if (type != null)
                {
                    MpCompat.RegisterLambdaDelegate(type, null, MethodType.StaticConstructor, 2);
                    patchedElementsCount++;
                }
                // Looking at the code, it seems there's no built-in way to uninstall those?
            }

            // CompSlotLoadable
            {
                var type = AccessTools.TypeByName("CompSlotLoadable.CompSlotLoadable");
                if (type != null)
                {
                    MP.RegisterSyncMethod(type, "TryCancel"); // Gizmo -> cancel
                    MP.RegisterSyncMethod(type, "TryGiveLoadSlotJob"); // Gizmo -> float menu -> load option
                    MP.RegisterSyncMethod(type, "TryEmptySlot"); // Gizmo -> float menu -> empty option

                    // 1.6: SloatLoadbleFloatMenuPatch.GetFloatMenus was replaced by a static constructor that registers
                    // the same float menu with FloatMenuOptionProvider_HumanlikeOrders. Equip is still lambda 1.
                    // Equip lives in a nested closure (<>c__DisplayClass0_1: loadableThing + CS$<>8__locals1/pawn),
                    // so sync it as a delegate (MP walks the nested closure); a sync method has no writer for it.
                    MpCompat.RegisterLambdaDelegate("CompSlotLoadable.SlotLoadableFloatMenuRegistration", null, MethodType.StaticConstructor, 1);

                    patchedElementsCount++;
                }
            }

            // CompToggleDef
            {
                var type = AccessTools.TypeByName("CompToggleDef.ToggleDefCardUtility");
                if (type != null)
                {
                    MP.RegisterSyncMethod(type, "SwapThing").SetContext(SyncContext.MapSelected);

                    patchedElementsCount++;
                }
            }

            // FIELD1w TPS: JecsTools.HarmonyPatches.Scenario_TickScenario_Postfix calls ConcurrentDictionary.Clear()
            // every world tick (~8.5 ms locking all buckets + allocating Tables even when empty). Track dirty flag on ApplyKnockback.
            PatchKnockbackTickClear();

            if (Prefs.DevMode)
                Log.Message($"Patched {patchedElementsCount} out of {totalPatchCount} elements of JecsTools.");
        }

        private static volatile bool knockbackDirty;

        private static void PatchKnockbackTickClear()
        {
            try
            {
                var hpType = AccessTools.TypeByName("JecsTools.HarmonyPatches");
                var kbType = AccessTools.TypeByName("JecsTools.HediffComp_Knockback");
                var mTick = hpType == null ? null : AccessTools.DeclaredMethod(hpType, "Scenario_TickScenario_Postfix", Type.EmptyTypes);
                var mApply = kbType == null ? null : AccessTools.DeclaredMethod(kbType, "ApplyKnockback");
                if (mTick == null || mApply == null) return;

                MpCompat.harmony.Patch(mApply, prefix: new HarmonyMethod(typeof(JecsTools), nameof(PreApplyKnockback)) { priority = Priority.First });
                MpCompat.harmony.Patch(mTick, prefix: new HarmonyMethod(typeof(JecsTools), nameof(PreScenarioTickScenarioPostfix)) { priority = Priority.First });
                Track2SMF.RegisterReset(() => knockbackDirty = true);
                Log.Message("[MPCompat - FIELD1w TPS] JecsTools: knockbackLastTicks dirty-flag guard active.");
            }
            catch (Exception ex)
            {
                Log.Warning("[MPCompat - FIELD1w TPS] JecsTools knockback guard failed: " + ex.Message);
            }
        }

        private static void PreApplyKnockback() => knockbackDirty = true;

        private static bool PreScenarioTickScenarioPostfix()
        {
            if (!knockbackDirty)
                return false;
            knockbackDirty = false;
            return true;
        }

        #endregion

        #region Abilities

        // PawnAbility
        private static AccessTools.FieldRef<object, ThingComp> pawnAbilityUserField;

        // CompAbilityUser
        private static AccessTools.FieldRef<object, object> compAbilityUserAbilityDataField;

        // AbilityData
        private static FastInvokeHandler abilityDataAllPowersGetter;

        // AbilityUserUtility
        private static FastInvokeHandler abilityUserUtilityGetCompsMethod;

        private static bool PatchAbilities()
        {
            // PawnAbility
            var type = AccessTools.TypeByName("AbilityUser.PawnAbility");
            if (type == null)
                return false;

            pawnAbilityUserField = AccessTools.FieldRefAccess<ThingComp>(type, "abilityUser");

            MP.RegisterSyncMethod(type, "UseAbility").SetPostInvoke(StopTargeting);
            MP.RegisterSyncWorker<object>(SyncPawnAbility, type);

            // CompAbilityUser
            compAbilityUserAbilityDataField = AccessTools.FieldRefAccess<object>("AbilityUser.CompAbilityUser:abilityData");
            abilityDataType = AccessTools.TypeByName("AbilityUser.AbilityData");
            MpCompat.harmony.Patch(AccessTools.PropertyGetter("AbilityUser.CompAbilityUser:AbilityData"),
                prefix: new HarmonyMethod(typeof(JecsTools), nameof(AbilityDataReadOnlyInInterface)));

            // AbilityData
            abilityDataAllPowersGetter = MethodInvoker.GetHandler(AccessTools.PropertyGetter("AbilityUser.AbilityData:AllPowers"));

            // AbilityUserUtility
            abilityUserUtilityGetCompsMethod = MethodInvoker.GetHandler(AccessTools.Method("AbilityUser.AbilityUserUtility:GetCompAbilityUsers"));

            return true;
        }

        // 1.7 lab (FIXES row 163, live save-state checksum run SS-A4 at MP 12,500): CompAbilityUser.AbilityData is
        // `abilityData ?? (abilityData = new AbilityData(this))`, and the field is saved (PostExposeData). CompGetGizmosExtra reads it,
        // so selecting any pawn with the comp on a drawing PC created and saved an empty container there (a dead raider's
        // ProjectJedi.CompForceUser: host empty AbilityData, arbiter null); the simulation reads it only once the user is initialized
        // (CompTick). In interface code an existing container is returned as is, a missing one is a throwaway, never stored.
        private static Type abilityDataType;

        private static bool AbilityDataReadOnlyInInterface(object __instance, ref object __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || LabOff.Row(163))
                return true;
            __result = compAbilityUserAbilityDataField(__instance) ?? Activator.CreateInstance(abilityDataType, __instance);
            return false;
        }

        private static void StopTargeting(object instance, object[] args)
        {
            // The job driver is assigning Find.Targeter.targetingSource, starting targeting again.
            // We need to stop targeting after casting or we'll start targeting again after casting.
            if (MP.IsExecutingSyncCommandIssuedBySelf)
                Find.Targeter.StopTargeting();
        }

        private static void SyncPawnAbility(SyncWorker sync, ref object ability)
        {
            if (sync.isWriting)
            {
                // The comp.props seems null, at least in some cases - which is what MP sync worker uses for syncing.
                // We need to sync it differently.
                var abilityUserComp = pawnAbilityUserField(ability);
                var comps = ((IEnumerable)abilityUserUtilityGetCompsMethod(null, abilityUserComp.parent)).Cast<ThingComp>().ToArray();

                var foundMatch = false;
                for (var index = 0; index < comps.Length; index++)
                {
                    var comp = comps[index];
                    var data = compAbilityUserAbilityDataField(comp);
                    var allPowers = (IList)abilityDataAllPowersGetter(data);
                    var innerIndex = allPowers.IndexOf(ability);

                    if (innerIndex >= 0)
                    {
                        foundMatch = true;
                        sync.Write(index);
                        sync.Write(innerIndex);
                        sync.Write(abilityUserComp.parent); // Parent pawn
                        break;
                    }
                }

                if (!foundMatch)
                    sync.Write(-1);
            }
            else
            {
                var index = sync.Read<int>();

                if (index < 0)
                    return;

                var innerIndex = sync.Read<int>();
                var pawn = sync.Read<Pawn>();

                var allComps = ((IEnumerable)abilityUserUtilityGetCompsMethod(null, pawn)).Cast<ThingComp>().ToArray();
                var comp = allComps[index];
                var data = compAbilityUserAbilityDataField(comp);
                var all = (IList)abilityDataAllPowersGetter(data);

                ability = all[innerIndex];
            }
        }

        #endregion
    }
}