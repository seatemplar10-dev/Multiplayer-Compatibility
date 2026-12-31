using System;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Dubs Mint Menus by Dubwise</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=1446523594"/>
    [MpCompatFor("Dubwise.DubsMintMenus")]
    internal class DubsMintMenu
    {
        public DubsMintMenu(ModContentPack mod)
        {
            LongEventHandler.ExecuteWhenFinished(() => Patch("DubsMintMenus.MP_Util"));

            // FIXES row 469 (26 Nov 2026): MainTabWindow_MintBillMenu.DoInterface is Dubs' own copy of Bill.DoInterface. Its
            // suspend button writes bill.suspended on the clicking PC only; Multiplayer syncs that field only inside the vanilla
            // Bill.DoInterface. The other writes in it are already synced vanilla calls (BillStack.Reorder, BillStack.Delete,
            // Bill.DoConfigInterface opens Dialog_BillConfig) or local (Clipboard). So watch suspended around Dubs' DoInterface.
            if (LabOff.Row(469))
                Log.Message("[MPCompat - Dubs Mint Menus] row 469 switched off by the lab, bill suspend button not synced");
            else
                PatchSuspend();

            PatchPowerManagerAndCompletionMode();
        }

        private static AccessTools.FieldRef<RimWorld.CompFlickable, bool> fFlickWantSwitchOn;
        private static System.Reflection.FieldInfo fDmmSettings, fDmmCompletionMode, fActualDoComplete;
        private static System.Reflection.MethodInfo mFinishAdvance;

        private static void PatchPowerManagerAndCompletionMode()
        {
            try
            {
                var h = MpCompat.harmony;
                var me = typeof(DubsMintMenu);

                // #14: Dialog_PowerManager.SwitchOffAllOf mutates CompFlickable.wantSwitchOn unsynced
                var pmT = AccessTools.TypeByName("DubsMintMenus.Dialog_PowerManager");
                var mSwitchOff = pmT == null ? null : AccessTools.DeclaredMethod(pmT, "SwitchOffAllOf", new[] { typeof(ThingDef) });
                if (mSwitchOff != null && AccessTools.Field(typeof(RimWorld.CompFlickable), "wantSwitchOn") != null)
                {
                    fFlickWantSwitchOn = AccessTools.FieldRefAccess<RimWorld.CompFlickable, bool>("wantSwitchOn");
                    MP.RegisterSyncMethod(me, nameof(SyncSwitchOffAllOf)).CancelIfAnyArgNull();
                    h.Patch(mSwitchOff, prefix: new HarmonyMethod(me, nameof(PreSwitchOffAllOf)));
                }

                // #30: Patch_FinishProject:Postfix letter mode consumes nextLetterID per PC when Settings.ResearchCompletionMode differs
                var modT = AccessTools.TypeByName("DubsMintMenus.DubsMintMenusMod");
                var fpT = AccessTools.TypeByName("DubsMintMenus.HarmonyPatches+Patch_FinishProject");
                if (modT != null && fpT != null)
                {
                    fDmmSettings = AccessTools.Field(modT, "Settings");
                    var sType = fDmmSettings?.FieldType;
                    fDmmCompletionMode = sType == null ? null : AccessTools.Field(sType, "ResearchCompletionMode");
                    fActualDoComplete = AccessTools.Field(fpT, "ActualDoComplete");
                    mFinishAdvance = AccessTools.DeclaredMethod(fpT, "Advance", Type.EmptyTypes);
                    var mPost = AccessTools.DeclaredMethod(fpT, "Postfix", new[] { typeof(ResearchProjectDef) });
                    if (fDmmSettings != null && fDmmCompletionMode != null && fActualDoComplete != null && mFinishAdvance != null && mPost != null)
                        h.Patch(mPost, prefix: new HarmonyMethod(me, nameof(PreFinishProjectPostfix)) { priority = Priority.First });
                }
            }
            catch (Exception ex)
            {
                Log.Error("[MPCompat - Dubs Mint Menus] PowerManager/CompletionMode init failed: " + ex);
            }
        }

        private static bool PreSwitchOffAllOf(ThingDef def)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand) return true;
            if (def != null && Find.CurrentMap != null)
                SyncSwitchOffAllOf(Find.CurrentMap, def);
            return false;
        }

        private static void SyncSwitchOffAllOf(Map map, ThingDef def)
        {
            if (map == null || def == null || fFlickWantSwitchOn == null) return;
            var things = map.listerThings?.ThingsOfDef(def);
            if (things == null) return;
            for (int i = 0; i < things.Count; i++)
            {
                var item = things[i];
                if (item == null || item.Faction != RimWorld.Faction.OfPlayer) continue;
                var cf = item.TryGetComp<RimWorld.CompFlickable>();
                if (cf != null)
                {
                    fFlickWantSwitchOn(cf) = false;
                    RimWorld.FlickUtility.UpdateFlickDesignation(item);
                }
            }
        }

        // Positional binding on static Harmony Postfix(ResearchProjectDef proj)
        private static bool PreFinishProjectPostfix(ResearchProjectDef __0)
        {
            if (!MP.IsInMultiplayer || Scribe.mode != LoadSaveMode.Inactive) return true;
            var settings = fDmmSettings.GetValue(null);
            if (settings == null) return true;
            bool doComplete = (bool)fActualDoComplete.GetValue(null);
            // Enum DubsMintMenus.ResearchCompletionMode: Dialog = 0, None = 1, Letter = 2
            int mode = Convert.ToInt32(fDmmCompletionMode.GetValue(settings));
            if (doComplete && mode == 2 && __0 != null)
            {
                Messages.Message("ResearchFinished".Translate(__0.LabelCap), RimWorld.MessageTypeDefOf.PositiveEvent, historical: false);
                mFinishAdvance.Invoke(null, null);
                return false;
            }
            return true;
        }

        private static ISyncField suspendedField;
        private static ISyncField billPausedField;
        private static ISyncField[] billProductionFields;

        internal static void PatchSuspend()
        {
            var type = AccessTools.TypeByName("DubsMintMenus.MainTabWindow_MintBillMenu");
            var method = type == null ? null : AccessTools.DeclaredMethod(type, "DoInterface");
            if (method == null || AccessTools.Field(typeof(RimWorld.Bill), "suspended") == null)
            {
                Log.Error("[MPCompat - Dubs Mint Menus] row 469: MainTabWindow_MintBillMenu.DoInterface or Bill.suspended not found, the suspend button can desync");
                return;
            }
            suspendedField = SharedSyncFields.Get(typeof(RimWorld.Bill), "suspended"); // shared: Nice Bill Tab watches it too (27 Nov)

            // Reuse Multiplayer.Client.SyncFields' existing Bill_Production SyncFields (repeatMode, repeatCount,
            // targetCount, pauseWhenSatisfied, unpauseWhenYouHave, paused) so we never collide with NiceBillTab's
            // direct MP.RegisterSyncField calls on Bill_Production (Sync.RegisterSyncField throws on duplicate keys).
            var mpSyncFieldsT = AccessTools.TypeByName("Multiplayer.Client.SyncFields");
            if (mpSyncFieldsT != null)
            {
                billPausedField = AccessTools.Field(mpSyncFieldsT, "SyncBillPaused")?.GetValue(null) as ISyncField;
                if (AccessTools.Field(mpSyncFieldsT, "SyncBillProduction")?.GetValue(null) is Array prodArr)
                {
                    var list = new System.Collections.Generic.List<ISyncField>(prodArr.Length);
                    for (int i = 0; i < prodArr.Length; i++)
                    {
                        if (prodArr.GetValue(i) is ISyncField sf)
                            list.Add(sf);
                    }
                    if (list.Count > 0)
                        billProductionFields = list.ToArray();
                }
            }
            if (billPausedField == null && AccessTools.Field(typeof(RimWorld.Bill_Production), nameof(RimWorld.Bill_Production.paused)) != null)
                billPausedField = SharedSyncFields.Get(typeof(RimWorld.Bill_Production), nameof(RimWorld.Bill_Production.paused));
            if (billProductionFields == null)
            {
                billProductionFields = new[]
                {
                    SharedSyncFields.Get(typeof(RimWorld.Bill_Production), nameof(RimWorld.Bill_Production.repeatMode)),
                    SharedSyncFields.Get(typeof(RimWorld.Bill_Production), nameof(RimWorld.Bill_Production.repeatCount)),
                    SharedSyncFields.Get(typeof(RimWorld.Bill_Production), nameof(RimWorld.Bill_Production.targetCount)),
                    SharedSyncFields.Get(typeof(RimWorld.Bill_Production), nameof(RimWorld.Bill_Production.pauseWhenSatisfied)),
                    SharedSyncFields.Get(typeof(RimWorld.Bill_Production), nameof(RimWorld.Bill_Production.unpauseWhenYouHave)),
                };
            }

            MpCompat.harmony.Patch(method,
                prefix: new HarmonyMethod(typeof(DubsMintMenu), nameof(PreDoInterface)),
                finalizer: new HarmonyMethod(typeof(DubsMintMenu), nameof(PostDoInterface)));
            Log.Message("[MPCompat - Dubs Mint Menus] row 469: bill suspend + Bill_Production config fields synced");
        }

        // 27 Nov (row 469b, Neon review): WatchEnd only when this prefix ran WatchBegin. DoInterface runs with bill == null too;
        // an unmatched WatchEnd pops the next frame of Multiplayer's watch stack (SyncFieldUtil.FieldWatchPostfix), so an outer
        // watch would lose its later field changes.
        internal static void PreDoInterface(RimWorld.Bill bill, out bool __state)
        {
            __state = false;
            if (!MP.IsInMultiplayer || bill == null) return;
            MP.WatchBegin();
            __state = true;
            suspendedField.Watch(bill);
            if (bill is RimWorld.Bill_Production)
            {
                billPausedField?.Watch(bill);
                if (billProductionFields != null)
                {
                    for (int i = 0; i < billProductionFields.Length; i++)
                        billProductionFields[i]?.Watch(bill);
                }
            }
        }

        internal static void PostDoInterface(bool __state)
        {
            if (__state) MP.WatchEnd();
        }

        public static void Patch(string name)
        {
            var modType = AccessTools.TypeByName(name);

            var mpSyncMethod = AccessTools.TypeByName("Multiplayer.Client.SyncMethod");
            AccessTools.Field(modType, "RegisterRef").SetValue(null, AccessTools.Method(mpSyncMethod, "Register"));

            var mpSyncUtil = AccessTools.TypeByName("Multiplayer.Client.SyncFieldUtil");
            AccessTools.Field(modType, "FieldWatchPrefixRef").SetValue(null, AccessTools.Method(mpSyncUtil, "FieldWatchPrefix"));
            AccessTools.Field(modType, "FieldWatchPostfixRef").SetValue(null, AccessTools.Method(mpSyncUtil, "FieldWatchPostfix"));

            var mpSyncField = AccessTools.TypeByName("Multiplayer.Client.SyncField");
            AccessTools.Field(modType, "WatchRef").SetValue(null, AccessTools.Method(mpSyncField, "Watch"));
            AccessTools.Field(modType, "SetBufferChangesRef").SetValue(null, AccessTools.Method(mpSyncField, "SetBufferChanges"));

            var mpSync = AccessTools.TypeByName("Multiplayer.Client.Sync");
            AccessTools.Field(modType, "FieldRef").SetValue(null, AccessTools.Method(mpSync, "Field", new[] { typeof(Type), typeof(string) }));

            AccessTools.Method(modType, "asshai").Invoke(null, Array.Empty<object>());
        }
    }
}
