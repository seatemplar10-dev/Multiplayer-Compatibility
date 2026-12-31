using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Everybody Gets One by Memegoddess</summary>
    /// <remarks>
    /// FIXES row 505: CounterClipboardPaste.AddBillAndPasteCounter calls the synced BillStack.AddBill, which adds the bill on every PC
    /// from a copy, and then sets the person counter on the LOCAL bill object only (from this PC's clipboard). In Multiplayer the call
    /// is replaced by one synced call that adds the bill and sets the counter, from the clipboard serialized as XML, on every PC.
    /// FIXES Vlad List 2 Row 80: PersonCountWorldComp.OpenPersonCounter / PersonCounterEditor edited the live QuerySearch in place
    /// on the clicking PC only. In MP, open a detached clone and commit changes on Confirm via SyncedSetPersonCounter.
    /// </remarks>
    [MpCompatFor("memegoddess.everybodygetsone")]
    class EverybodyGetsOne
    {
        static FieldInfo clipboardField;
        static MethodInfo saveAsString, loadFromString, setPersonCounter, cloneForUseSingle;

        // Vlad List 2 Row 80: PersonCounterEditor detached edit + synced commit
        static FieldInfo fBillPersonCounters, fFilter, fFilterChanged, fActive, fParameters, fMapType, fSearchMaps;
        static MethodInfo mMakePersonCounter, mCloneForUse, mChanged;
        static ConstructorInfo cPersonCounterEditor;
        static readonly ConditionalWeakTable<object, Bill_Production> editorToBill = new ConditionalWeakTable<object, Bill_Production>();

        public EverybodyGetsOne(ModContentPack mod)
        {
            if (LabOff.Row(505))
            {
                Log.Message("[MPCompat - Everybody Gets One] row 505 switched off by the lab, counter paste not synced");
                return;
            }
            var paste = AccessTools.TypeByName("Everybody_Gets_One.CounterClipboardPaste");
            var clip = AccessTools.TypeByName("Everybody_Gets_One.CounterClipboard");
            var ext = AccessTools.TypeByName("Everybody_Gets_One.MapCompExtensions");
            var script = AccessTools.TypeByName("TD_Find_Lib.ScribeXmlFromString");
            var search = AccessTools.TypeByName("TD_Find_Lib.QuerySearch");
            if (paste == null || clip == null || ext == null || script == null || search == null)
            {
                Log.Error("[MPCompat - Everybody Gets One] row 505: types not found, counter paste can desync");
                return;
            }
            clipboardField = AccessTools.Field(clip, "Clipboard");
            saveAsString = AccessTools.Method(script, "SaveAsString");
            loadFromString = AccessTools.Method(script, "LoadFromString")?.MakeGenericMethod(search);
            setPersonCounter = AccessTools.Method(ext, "SetPersonCounter");
            cloneForUseSingle = AccessTools.Method(search, "CloneForUseSingle");
            var target = AccessTools.Method(paste, "AddBillAndPasteCounter");
            if (clipboardField == null || saveAsString == null || loadFromString == null || setPersonCounter == null || cloneForUseSingle == null || target == null)
            {
                Log.Error("[MPCompat - Everybody Gets One] row 505: members not found, counter paste can desync");
                return;
            }
            MpCompat.harmony.Patch(target, prefix: new HarmonyMethod(typeof(EverybodyGetsOne), nameof(Prefix)));
            MP.RegisterSyncMethod(typeof(EverybodyGetsOne), nameof(SyncedAddAndPaste)).ExposeParameter(1).CancelIfAnyArgNull();

            // Row 80: PersonCountWorldComp.OpenPersonCounter + SearchEditorRevertableWindow.PostClose
            try
            {
                var wcType = AccessTools.TypeByName("Everybody_Gets_One.PersonCountWorldComp");
                var editorType = AccessTools.TypeByName("Everybody_Gets_One.PersonCounterEditor");
                var revWinType = AccessTools.TypeByName("TD_Find_Lib.SearchEditorRevertableWindow");
                var drawerWinType = AccessTools.TypeByName("TD_Find_Lib.QueryDrawerWindow");
                var holderType = AccessTools.TypeByName("TD_Find_Lib.QueryHolder");
                var paramsType = AccessTools.TypeByName("TD_Find_Lib.SearchParameters");
                if (wcType != null && editorType != null && revWinType != null && drawerWinType != null && holderType != null && paramsType != null)
                {
                    fBillPersonCounters = AccessTools.Field(wcType, "billPersonCounters");
                    mMakePersonCounter = AccessTools.DeclaredMethod(wcType, "MakePersonCounter", new[] { typeof(Bill_Production) });
                    var mOpenCounter = AccessTools.DeclaredMethod(wcType, "OpenPersonCounter", new[] { typeof(Bill_Production) });
                    cPersonCounterEditor = AccessTools.DeclaredConstructor(editorType, new[] { search });
                    fFilter = AccessTools.Field(drawerWinType, "filter");
                    fFilterChanged = AccessTools.Field(holderType, "changed");
                    fActive = AccessTools.Field(search, "active");
                    fParameters = AccessTools.Field(search, "parameters");
                    fMapType = AccessTools.Field(paramsType, "mapType");
                    fSearchMaps = AccessTools.Field(paramsType, "searchMaps");
                    mCloneForUse = AccessTools.Method(search, "CloneForUse");
                    mChanged = AccessTools.Method(search, "Changed");
                    var mPostClose = AccessTools.DeclaredMethod(revWinType, "PostClose");

                    if (fBillPersonCounters != null && mMakePersonCounter != null && mOpenCounter != null && cPersonCounterEditor != null &&
                        fFilter != null && fFilterChanged != null && fActive != null && fParameters != null && fMapType != null &&
                        fSearchMaps != null && mCloneForUse != null && mChanged != null && mPostClose != null)
                    {
                        MP.RegisterSyncMethod(typeof(EverybodyGetsOne), nameof(SyncedSetPersonCounter));
                        MpCompat.harmony.Patch(mOpenCounter, prefix: new HarmonyMethod(typeof(EverybodyGetsOne), nameof(PreOpenPersonCounter)));
                        MpCompat.harmony.Patch(mPostClose, prefix: new HarmonyMethod(typeof(EverybodyGetsOne), nameof(PreEditorPostClose)));
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error("[MPCompat - Everybody Gets One] Row 80 PersonCounterEditor patch failed: " + ex);
            }

            Log.Message("[MPCompat - Everybody Gets One] row 505 + row 80: Everybody Gets One counter paste and editor synced");
        }

        static bool Prefix(BillStack stack, Bill bill)
        {
            if (!MP.IsInMultiplayer) return true;
            var clipboard = clipboardField.GetValue(null);
            if (clipboard == null || !(bill is Bill_Production))
            {
                stack.AddBill(bill);   // synced by Multiplayer, nothing to paste
                return false;
            }
            string xml = saveAsString.Invoke(null, new[] { clipboard }) as string;
            if (string.IsNullOrEmpty(xml)) stack.AddBill(bill);
            else SyncedAddAndPaste(stack, bill, xml);
            return false;
        }

        // Runs on every PC: BillStack.AddBill runs directly inside the command, then the counter is set on the bill that was added here.
        static void SyncedAddAndPaste(BillStack stack, Bill bill, string xml)
        {
            stack.AddBill(bill);
            var production = bill as Bill_Production;
            if (production == null) return;
            var loaded = loadFromString.Invoke(null, new object[] { xml, new object[0] });
            if (loaded == null) return;
            var counter = cloneForUseSingle.Invoke(loaded, new object[] { production.Map, null });
            setPersonCounter.Invoke(null, new[] { production, counter });
        }

        static bool PreOpenPersonCounter(object __instance, Bill_Production bill)
        {
            if (!MP.IsInMultiplayer || __instance == null || bill == null) return true;
            object existing = null;
            var dict = fBillPersonCounters.GetValue(__instance) as System.Collections.IDictionary;
            if (dict != null && dict.Contains(bill))
                existing = dict[bill];
            bool createdTemp = existing == null;
            if (createdTemp)
                existing = mMakePersonCounter.Invoke(__instance, new object[] { bill });
            if (existing == null) return false;

            object detached = existing;
            if (!createdTemp)
            {
                var parms = fParameters.GetValue(existing);
                var maps = parms != null ? fSearchMaps.GetValue(parms) as List<Map> : null;
                var mapTypeVal = parms != null ? fMapType.GetValue(parms) : null;
                detached = mCloneForUse.Invoke(existing, new object[] { null, null });
                if (detached != null)
                {
                    var dParms = fParameters.GetValue(detached);
                    if (dParms != null)
                    {
                        if (mapTypeVal != null) fMapType.SetValue(dParms, mapTypeVal);
                        if (maps != null) fSearchMaps.SetValue(dParms, new List<Map>(maps));
                    }
                }
            }
            if (detached == null) return false;

            var win = cPersonCounterEditor.Invoke(new object[] { detached }) as Window;
            if (win != null)
            {
                editorToBill.Remove(win);
                editorToBill.Add(win, bill);
                Find.WindowStack?.Add(win);
            }
            return false;
        }

        static bool PreEditorPostClose(Window __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null) return true;
            if (!editorToBill.TryGetValue(__instance, out var bill)) return true;
            editorToBill.Remove(__instance);
            if (bill == null || bill.deleted) return false;

            var filter = fFilter.GetValue(__instance);
            if (filter == null || !(bool)fFilterChanged.GetValue(filter)) return false;

            // Search property or QuerySearch itself (PersonCounterEditor passes QuerySearch to base QueryDrawerWindow(QueryHolder))
            var searchProp = AccessTools.Property(__instance.GetType(), "Search");
            var editedSearch = searchProp?.GetValue(__instance) ?? filter;
            string xml = saveAsString.Invoke(null, new[] { editedSearch }) as string;
            if (string.IsNullOrEmpty(xml)) return false;

            var parms = fParameters.GetValue(editedSearch);
            int mapTypeInt = parms != null ? Convert.ToInt32(fMapType.GetValue(parms)) : 0;
            var mapsList = parms != null ? fSearchMaps.GetValue(parms) as List<Map> : null;
            var chosenMapIds = mapsList != null
                ? mapsList.FindAll(m => m != null && Find.Maps.Contains(m)).ConvertAll(m => m.uniqueID).ToArray()
                : Array.Empty<int>();

            Find.WindowStack?.Add(Dialog_MessageBox.CreateConfirmation(
                "TD.KeepChanges".Translate(),
                () => SyncedSetPersonCounter(bill, xml, mapTypeInt, chosenMapIds)));
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SyncedSetPersonCounter(Bill_Production bill, string xml, int mapTypeInt, int[] chosenMapIds)
        {
            if (bill == null || bill.deleted || string.IsNullOrEmpty(xml)) return;
            var loaded = loadFromString.Invoke(null, new object[] { xml, new object[0] });
            if (loaded == null) return;
            var list = new List<Map>();
            if (chosenMapIds != null && Find.Maps != null)
            {
                for (int i = 0; i < chosenMapIds.Length; i++)
                {
                    int id = chosenMapIds[i];
                    for (int j = 0; j < Find.Maps.Count; j++)
                    {
                        if (Find.Maps[j] != null && Find.Maps[j].uniqueID == id)
                        {
                            list.Add(Find.Maps[j]);
                            break;
                        }
                    }
                }
            }
            if (list.Count == 0 && bill.Map != null)
                list.Add(bill.Map);
            // Bind area/zone filters to live maps via CloneForUse, then restore exact mapType + searchMaps
            var bound = mCloneForUse.Invoke(loaded, new object[] { list, null }) ?? loaded;
            fActive.SetValue(bound, true);
            var parms = fParameters.GetValue(bound);
            if (parms != null)
            {
                fMapType.SetValue(parms, Enum.ToObject(fMapType.FieldType, mapTypeInt));
                fSearchMaps.SetValue(parms, list);
            }
            setPersonCounter.Invoke(null, new[] { bill, bound });
            mChanged.Invoke(bound, null);
        }
    }
}
