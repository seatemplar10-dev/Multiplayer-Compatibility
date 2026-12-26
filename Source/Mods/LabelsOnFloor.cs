using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Multiplayer.API;
using UnityEngine;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Labels on Floor (continued)</summary>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=3546003256"/>
    /// <remarks>
    /// Status: [unverified] compiled only, not run in game.
    /// <para>
    /// The mod replaces the vanilla zone rename window with <c>Dialog_RenameZoneWithColor</c>. Its OK button (<c>ApplyChanges</c>) writes the
    /// vanilla saved field <c>Zone.label</c> directly: <c>_zone.label = label;</c>. Multiplayer syncs only the <c>IRenameable.RenamableLabel</c>
    /// setter (what the vanilla rename window calls), so the new name existed on the clicking PC only. The saved zone names then differ, and so
    /// does the next automatic zone name, because <c>ZoneManager.NewZoneName</c> reads the labels of all zones.
    /// </para>
    /// <para>
    /// Fix: a transpiler on the dialog's <c>DoWindowContents</c> replaces its one <c>call ApplyChanges</c> by <see cref="ApplyZoneChangesHook"/>.
    /// In MP the hook reads the dialog's name and colour and sends <see cref="SyncApplyZoneChanges"/>, which on every PC sets <c>Zone.label</c>
    /// and the mod's saved <c>CustomZoneData</c> label and colour (a world component, found again from the zone), then marks the floor label
    /// cache dirty. The clicking PC writes nothing before the command runs. Single player runs the mod's own <c>ApplyChanges</c>.
    /// The caller is patched, not <c>ApplyChanges</c> itself: that one is 95 bytes of IL, and a tier-1 <c>DoWindowContents</c> could inline its
    /// original body past a patch on it.
    /// </para>
    /// <para>
    /// Multiplayer syncs <c>Designator_Rename.DesignateSingleCell</c>, so the rename window opened on every PC, and an OK or Enter in any copy
    /// renamed the zone again. A prefix on <c>WindowStack.Add</c> now drops both rename windows while another player's command runs, so only the
    /// issuing PC gets the window. The command still runs the rest of <c>DesignateSingleCell</c> on every PC (the mod's <c>GetZoneRenamer</c>
    /// there creates the empty custom data entry in the mod's cached world component; that is the live component again after the first
    /// <c>Draw</c> that follows a load, see the next paragraph, and may be an older one or null until then). Left local on purpose: the room
    /// rename window's data (<c>CustomRoomData</c>, read by the floor label drawing only).
    /// </para>
    /// <para>
    /// The mod builds its floor label state from its two world components once, at its first <c>Draw</c>, and builds it again only when
    /// <c>LabelsOnFloorMod.LabelPlacementHandler</c> is null. Multiplayer replaces the world on the host and at every join point
    /// (<c>MemoryUtility.ClearAllMapsAndWorld</c>), and a second load in one session does the same, so the floor labels kept reading the
    /// components of the old world. A postfix on <c>Game.FinalizeInit</c> (installed in single player too) sets that property to null through
    /// its private setter. The mod's own <c>Draw</c> then calls <c>InitializeWorldComponents</c> with the live components. That call makes a new
    /// mesh handler, placement handler and label drawer and reuses the label holder: the old mesh handler is dropped once per load (its
    /// <c>ClearCache</c> is not called).
    /// </para>
    /// </remarks>
    [MpCompatFor("falconne.LabelsOnFloor")]
    public class LabelsOnFloor
    {
        private const string LogPrefix = "[MPCompat - Labels on Floor] ";

        // LabelsOnFloor.LabelsOnFloorMod.Instance (static getter), .LabelPlacementHandler (getter) and LabelPlacementHandler.SetDirty()
        // Optional: when one of them is missing the rename is still synced, only the floor label cache is not refreshed.
        private static MethodInfo modInstanceGetter;
        private static MethodInfo placementHandlerGetter;
        private static MethodInfo setDirty;
        private static bool setDirtyTakesBool;

        // Dialog_RenameZoneWithColor (legacy)
        private static MethodInfo applyChanges;
        private static MethodInfo applyZoneChangesHook;
        private static FastInvokeHandler applyChangesInvoker;
        private static AccessTools.FieldRef<object, Zone> dialogZoneField;
        private static AccessTools.FieldRef<object, string> dialogNameField;
        private static AccessTools.FieldRef<object, Color?> dialogColorField;

        // Dialog_RenameAreaUnified (History 1.7)
        private static Type unifiedDialogType;
        private static Type zoneAdapterType;
        private static Type roomAdapterType;
        private static Type labelOrientationType;
        private static FieldInfo unifiedCustomDataField;
        private static FieldInfo unifiedCurNameField;
        private static FieldInfo unifiedSelectedColorField;
        private static FieldInfo unifiedShowLabelField;
        private static FieldInfo unifiedPositionOffsetField;
        private static FieldInfo unifiedOrientationField;
        private static MethodInfo unifiedCustomLabelFromName;
        private static MethodInfo unifiedOrigPreview, unifiedOrigApply, unifiedOrigRevert, unifiedOrigReset;
        private static MethodInfo adapterGetAreaType;
        private static MethodInfo adapterGetDefaultName;
        private static FieldInfo adapterZoneField;
        private static FieldInfo adapterRoomDataField;

        // CustomZoneLabelManagerComponent & CustomZoneData (world component)
        private static Type zoneLabelManagerType;
        private static Type customZoneDataType;
        private static ConstructorInfo customZoneDataCtor;
        private static MethodInfo getCustomZoneDataFor;
        private static FastInvokeHandler getOrCreateCustomData;
        private static AccessTools.FieldRef<object, string> customDataLabelField;
        private static AccessTools.FieldRef<object, Color?> customDataColorField;
        private static FieldInfo customDataShowLabelField;
        private static FieldInfo customDataPositionOffsetField;
        private static FieldInfo customDataOrientationField;
        private static FieldInfo customDataVanillaLabelField;

        // CustomRoomLabelManagerComponent & CustomRoomData (world component)
        private static Type roomLabelManagerType;
        private static Type customRoomDataType;
        private static ConstructorInfo customRoomDataCtor;
        private static MethodInfo getCustomRoomDataFor;
        private static FieldInfo roomLabelsListField;
        private static FieldInfo roomDataLabelField, roomDataColorField, roomDataShowLabelField, roomDataPosField, roomDataOrientField;
        private static FieldInfo roomDataMapField, roomDataKeyCellField, roomDataRoomObjectField;

        // The rename windows, kept off the PCs that did not issue the rename command
        private static Type zoneDialogType;
        private static Type roomDialogType;
        // LabelsOnFloorMod.Instance (static getter) and the private setter of .LabelPlacementHandler, for the reset after a load
        private static MethodInfo resetInstanceGetter;
        private static MethodInfo placementHandlerSetter;

        public LabelsOnFloor(ModContentPack mod)
        {
            // Install world-component reset & row 435 FIRST, independent of dialog version so a future dialog rename never breaks them.
            InstallWorldComponentReset();
            InstallZoneCleanupFix();
            InitFloorLabelRefresh();

            zoneDialogType = AccessTools.TypeByName("LabelsOnFloor.Dialog_RenameZoneWithColor");
            roomDialogType = AccessTools.TypeByName("LabelsOnFloor.Dialog_RenameRoomWithColor");
            unifiedDialogType = AccessTools.TypeByName("LabelsOnFloor.Dialog_RenameAreaUnified");

            if (zoneDialogType != null)
            {
                InstallLegacyZoneDialog();
            }
            else if (unifiedDialogType != null)
            {
                InstallUnifiedAreaDialog();
            }
            else
            {
                Log.Error($"{LogPrefix}neither Dialog_RenameZoneWithColor nor Dialog_RenameAreaUnified found; zone rename stays local.");
                return;
            }

            // The window gate is separate: without it the rename is still synced, only every PC gets the window
            try
            {
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(WindowStack), nameof(WindowStack.Add), [typeof(Window)]),
                    prefix: new HarmonyMethod(typeof(LabelsOnFloor), nameof(PreWindowStackAdd)));
            }
            catch (Exception e)
            {
                Log.Warning($"{LogPrefix}cannot keep the rename window to the issuing PC, every PC opens it: {e.Message}");
            }
        }

        private static void InitFloorLabelRefresh()
        {
            try
            {
                var modType = AccessTools.TypeByName("LabelsOnFloor.LabelsOnFloorMod");
                var handlerType = AccessTools.TypeByName("LabelsOnFloor.LabelPlacementHandler");
                modInstanceGetter = AccessTools.DeclaredPropertyGetter(modType, "Instance");
                placementHandlerGetter = AccessTools.DeclaredPropertyGetter(modType, "LabelPlacementHandler");
                setDirty = AccessTools.DeclaredMethod(handlerType, "SetDirty", Type.EmptyTypes);
                if (setDirty != null)
                {
                    setDirtyTakesBool = false;
                }
                else
                {
                    setDirty = AccessTools.DeclaredMethod(handlerType, "SetDirty", [typeof(bool)]);
                    setDirtyTakesBool = setDirty != null;
                }
                if (modInstanceGetter == null || placementHandlerGetter == null || setDirty == null)
                    throw new MissingMemberException("LabelsOnFloorMod.Instance, LabelsOnFloorMod.LabelPlacementHandler or LabelPlacementHandler.SetDirty not found");
            }
            catch (Exception e)
            {
                modInstanceGetter = placementHandlerGetter = setDirty = null;
                Log.Warning($"{LogPrefix}cannot refresh the floor labels after a synced rename, other PCs show the new zone name after their next label refresh: {e.Message}");
            }
        }

        private static void InstallWorldComponentReset()
        {
            try
            {
                var modType = AccessTools.TypeByName("LabelsOnFloor.LabelsOnFloorMod")
                              ?? throw new TypeLoadException("type LabelsOnFloor.LabelsOnFloorMod not found");
                resetInstanceGetter = AccessTools.DeclaredPropertyGetter(modType, "Instance")
                                      ?? throw new MissingMethodException(modType.FullName, "get_Instance");
                placementHandlerSetter = AccessTools.DeclaredPropertySetter(modType, "LabelPlacementHandler")
                                         ?? throw new MissingMethodException(modType.FullName, "set_LabelPlacementHandler");
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(typeof(Game), nameof(Game.FinalizeInit))
                                       ?? throw new MissingMethodException(typeof(Game).FullName, nameof(Game.FinalizeInit)),
                    postfix: new HarmonyMethod(typeof(LabelsOnFloor), nameof(PostGameFinalizeInit)));
            }
            catch (Exception e)
            {
                resetInstanceGetter = placementHandlerSetter = null;
                Log.Warning($"{LogPrefix}cannot reset the floor label state after a game load, the floor labels can keep reading the world components of an earlier load: {e.Message}");
            }
        }

        private static void InstallZoneCleanupFix()
        {
            try
            {
                var dataType = AccessTools.TypeByName("LabelsOnFloor.CustomZoneData")
                               ?? throw new TypeLoadException("type LabelsOnFloor.CustomZoneData not found");
                validMapField = AccessTools.Field(dataType, "_map");
                validZoneIdField = AccessTools.Field(dataType, "ZoneId");
                MpCompat.harmony.Patch(AccessTools.DeclaredMethod(dataType, "IsZoneStillValid", Type.EmptyTypes)
                                       ?? throw new MissingMethodException(dataType.FullName, "IsZoneStillValid"),
                    prefix: new HarmonyMethod(typeof(LabelsOnFloor), nameof(PreIsZoneStillValid)));
            }
            catch (Exception e)
            {
                Log.Warning($"{LogPrefix}cannot keep the floor label zone data in multifaction, it can be deleted every 300 ticks: {e.Message}");
            }
        }

        private static void InitCustomZoneDataAccessors()
        {
            zoneLabelManagerType = AccessTools.TypeByName("LabelsOnFloor.CustomZoneLabelManagerComponent")
                                   ?? throw new TypeLoadException("type LabelsOnFloor.CustomZoneLabelManagerComponent not found");
            getOrCreateCustomData = MethodInvoker.GetHandler(
                AccessTools.DeclaredMethod(zoneLabelManagerType, "GetOrCreateCustomData", [typeof(Zone)])
                ?? throw new MissingMethodException(zoneLabelManagerType.FullName, "GetOrCreateCustomData"));
            var customDataType = AccessTools.TypeByName("LabelsOnFloor.CustomZoneData")
                                 ?? throw new TypeLoadException("type LabelsOnFloor.CustomZoneData not found");
            customDataLabelField = AccessTools.FieldRefAccess<string>(customDataType, "Label");
            customDataColorField = AccessTools.FieldRefAccess<Color?>(customDataType, "CustomColor");
            customDataShowLabelField = AccessTools.Field(customDataType, "ShowLabel");
            customDataPositionOffsetField = AccessTools.Field(customDataType, "PositionOffset");
            customDataOrientationField = AccessTools.Field(customDataType, "Orientation");
            customDataVanillaLabelField = AccessTools.Field(customDataType, "VanillaLabel");
            labelOrientationType = customDataOrientationField?.FieldType ?? AccessTools.TypeByName("LabelsOnFloor.LabelOrientation");
        }

        private static void InstallLegacyZoneDialog()
        {
            MethodInfo doWindowContents;
            try
            {
                doWindowContents = AccessTools.DeclaredMethod(zoneDialogType, nameof(Window.DoWindowContents), [typeof(Rect)])
                                   ?? throw new MissingMethodException(zoneDialogType.FullName, nameof(Window.DoWindowContents));
                applyChanges = AccessTools.DeclaredMethod(zoneDialogType, "ApplyChanges", Type.EmptyTypes)
                               ?? throw new MissingMethodException(zoneDialogType.FullName, "ApplyChanges");
                applyChangesInvoker = MethodInvoker.GetHandler(applyChanges);
                applyZoneChangesHook = AccessTools.DeclaredMethod(typeof(LabelsOnFloor), nameof(ApplyZoneChangesHook), [typeof(Window)])
                                       ?? throw new MissingMethodException(typeof(LabelsOnFloor).FullName, nameof(ApplyZoneChangesHook));
                dialogZoneField = AccessTools.FieldRefAccess<Zone>(zoneDialogType, "_zone");
                dialogNameField = AccessTools.FieldRefAccess<string>(zoneDialogType, "curName");
                dialogColorField = AccessTools.FieldRefAccess<Color?>(zoneDialogType, "selectedColor");

                InitCustomZoneDataAccessors();

                RewriteApplyCall(PatchProcessor.GetOriginalInstructions(doWindowContents), out var calls);
                if (calls != 1)
                    throw new InvalidOperationException($"{zoneDialogType.FullName}.DoWindowContents: expected 1 call of ApplyChanges, found {calls}");
            }
            catch (Exception e)
            {
                Log.Error($"{LogPrefix}legacy Dialog_RenameZoneWithColor lookup failed, zone rename stays local: {e}");
                return;
            }

            var patched = false;
            try
            {
                MP.RegisterSyncMethod(typeof(LabelsOnFloor), nameof(SyncApplyZoneChanges)).CancelIfAnyArgNull();
                patched = true;
                MpCompat.harmony.Patch(doWindowContents, transpiler: new HarmonyMethod(typeof(LabelsOnFloor), nameof(TranspileDoWindowContents)));
                Log.Message($"{LogPrefix}installed (legacy Dialog_RenameZoneWithColor): zone rename OK button synced.");
            }
            catch (Exception e)
            {
                if (patched)
                    MpCompat.harmony.Unpatch(doWindowContents, HarmonyPatchType.Transpiler, MpCompat.harmony.Id);
                Log.Error($"{LogPrefix}patching legacy Dialog_RenameZoneWithColor failed: {e}");
            }
        }

        private static void InstallUnifiedAreaDialog()
        {
            try
            {
                InitCustomZoneDataAccessors();
                var ifaceType = AccessTools.TypeByName("LabelsOnFloor.ICustomAreaData")
                                ?? throw new TypeLoadException("type LabelsOnFloor.ICustomAreaData not found");
                zoneAdapterType = AccessTools.TypeByName("LabelsOnFloor.CustomZoneDataAdapter")
                                  ?? throw new TypeLoadException("type LabelsOnFloor.CustomZoneDataAdapter not found");
                adapterGetAreaType = AccessTools.DeclaredMethod(ifaceType, "GetAreaType", Type.EmptyTypes)
                                     ?? throw new MissingMethodException(ifaceType.FullName, "GetAreaType");
                adapterGetDefaultName = AccessTools.DeclaredMethod(ifaceType, "GetDefaultName", Type.EmptyTypes);
                adapterZoneField = AccessTools.Field(zoneAdapterType, "_zone")
                                   ?? throw new MissingFieldException(zoneAdapterType.FullName, "_zone");

                unifiedCustomDataField = AccessTools.Field(unifiedDialogType, "_customData")
                                         ?? throw new MissingFieldException(unifiedDialogType.FullName, "_customData");
                unifiedCurNameField = AccessTools.Field(unifiedDialogType, "curName")
                                      ?? throw new MissingFieldException(unifiedDialogType.FullName, "curName");
                unifiedSelectedColorField = AccessTools.Field(unifiedDialogType, "selectedColor")
                                            ?? throw new MissingFieldException(unifiedDialogType.FullName, "selectedColor");
                unifiedShowLabelField = AccessTools.Field(unifiedDialogType, "showLabel")
                                        ?? throw new MissingFieldException(unifiedDialogType.FullName, "showLabel");
                unifiedPositionOffsetField = AccessTools.Field(unifiedDialogType, "positionOffset")
                                             ?? throw new MissingFieldException(unifiedDialogType.FullName, "positionOffset");
                unifiedOrientationField = AccessTools.Field(unifiedDialogType, "orientation")
                                          ?? throw new MissingFieldException(unifiedDialogType.FullName, "orientation");
                unifiedCustomLabelFromName = AccessTools.DeclaredMethod(unifiedDialogType, "CustomLabelFromName", Type.EmptyTypes);

                roomAdapterType = AccessTools.TypeByName("LabelsOnFloor.CustomRoomDataAdapter");
                adapterRoomDataField = roomAdapterType == null ? null : AccessTools.Field(roomAdapterType, "_roomData");

                // CustomZoneData read-only lookup & scratch ctor (prevents hotkey/open mutation of saved _zoneLabels)
                customZoneDataType = AccessTools.TypeByName("LabelsOnFloor.CustomZoneData");
                customZoneDataCtor = customZoneDataType == null ? null : AccessTools.Constructor(customZoneDataType, [typeof(Zone), typeof(Map), typeof(string)]);
                getCustomZoneDataFor = AccessTools.DeclaredMethod(zoneLabelManagerType, "GetCustomDataFor", [typeof(Zone)]);
                var mGetOrCreateZone = AccessTools.DeclaredMethod(zoneLabelManagerType, "GetOrCreateCustomData", [typeof(Zone)]);

                // CustomRoomLabelManagerComponent & CustomRoomData accessors (syncs room labels & prevents hotkey/open mutation)
                roomLabelManagerType = AccessTools.TypeByName("LabelsOnFloor.CustomRoomLabelManagerComponent");
                customRoomDataType = AccessTools.TypeByName("LabelsOnFloor.CustomRoomData");
                if (roomLabelManagerType != null && customRoomDataType != null)
                {
                    customRoomDataCtor = AccessTools.Constructor(customRoomDataType, [typeof(Room), typeof(Map), typeof(string), typeof(IntVec3)]);
                    getCustomRoomDataFor = AccessTools.DeclaredMethod(roomLabelManagerType, "GetCustomDataFor", [typeof(Room)]);
                    roomLabelsListField = AccessTools.Field(roomLabelManagerType, "_roomLabels");
                    roomDataLabelField = AccessTools.Field(customRoomDataType, "Label");
                    roomDataColorField = AccessTools.Field(customRoomDataType, "CustomColor");
                    roomDataShowLabelField = AccessTools.Field(customRoomDataType, "ShowLabel");
                    roomDataPosField = AccessTools.Field(customRoomDataType, "PositionOffset");
                    roomDataOrientField = AccessTools.Field(customRoomDataType, "Orientation");
                    roomDataMapField = AccessTools.Field(customRoomDataType, "_map");
                    roomDataKeyCellField = AccessTools.Field(customRoomDataType, "_keyCell");
                    roomDataRoomObjectField = AccessTools.Field(customRoomDataType, "RoomObject");
                }
                var mGetOrCreateRoom = roomLabelManagerType == null ? null : AccessTools.DeclaredMethod(roomLabelManagerType, "GetOrCreateCustomRoomDataFor", [typeof(Room), typeof(IntVec3)]);

                unifiedOrigPreview = AccessTools.DeclaredMethod(unifiedDialogType, "UpdateDataWithPreview", [typeof(Action)])
                                     ?? throw new MissingMethodException(unifiedDialogType.FullName, "UpdateDataWithPreview");
                unifiedOrigApply = AccessTools.DeclaredMethod(unifiedDialogType, "ApplyChanges", Type.EmptyTypes)
                                   ?? throw new MissingMethodException(unifiedDialogType.FullName, "ApplyChanges");
                unifiedOrigRevert = AccessTools.DeclaredMethod(unifiedDialogType, "RevertChanges", Type.EmptyTypes)
                                    ?? throw new MissingMethodException(unifiedDialogType.FullName, "RevertChanges");
                unifiedOrigReset = AccessTools.DeclaredMethod(unifiedDialogType, "ResetToDefaults", Type.EmptyTypes)
                                   ?? throw new MissingMethodException(unifiedDialogType.FullName, "ResetToDefaults");

                MP.RegisterSyncMethod(typeof(LabelsOnFloor), nameof(SyncApplyZoneUnified)).CancelIfAnyArgNull();
                MP.RegisterSyncMethod(typeof(LabelsOnFloor), nameof(SyncApplyRoomUnified)).CancelIfAnyArgNull();

                var h = MpCompat.harmony;

                // Detached scratch-copy prefixes on UI open: opening via hotkey/gizmo never mutates saved _zoneLabels/_roomLabels
                if (mGetOrCreateZone != null && getCustomZoneDataFor != null && customZoneDataCtor != null)
                    h.Patch(mGetOrCreateZone, prefix: new HarmonyMethod(typeof(LabelsOnFloor), nameof(PreGetOrCreateZoneUiDetached)));
                if (mGetOrCreateRoom != null && getCustomRoomDataFor != null && customRoomDataCtor != null)
                    h.Patch(mGetOrCreateRoom, prefix: new HarmonyMethod(typeof(LabelsOnFloor), nameof(PreGetOrCreateRoomUiDetached)));

                // Callsite transpiler over Dialog_RenameAreaUnified + nested lambdas (avoids JIT inlining of small private helpers)
                var transpiler = new HarmonyMethod(typeof(LabelsOnFloor), nameof(TranspileUnifiedDialogCallers));
                var candidates = new List<MethodInfo>(AccessTools.GetDeclaredMethods(unifiedDialogType));
                foreach (var nt in unifiedDialogType.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
                    candidates.AddRange(AccessTools.GetDeclaredMethods(nt));
                int transpiledCallers = 0;
                foreach (var m in candidates)
                {
                    if (m.IsAbstract || m.ContainsGenericParameters) continue;
                    if (m == unifiedOrigPreview || m == unifiedOrigApply || m == unifiedOrigRevert || m == unifiedOrigReset) continue;
                    try
                    {
                        var ins = PatchProcessor.GetCurrentInstructions(m);
                        bool callsTarget = false;
                        for (int i = 0; i < ins.Count; i++)
                        {
                            if (ins[i].operand is MethodInfo mi && (mi == unifiedOrigPreview || mi == unifiedOrigApply || mi == unifiedOrigRevert || mi == unifiedOrigReset))
                            {
                                callsTarget = true;
                                break;
                            }
                        }
                        if (callsTarget)
                        {
                            h.Patch(m, transpiler: transpiler);
                            transpiledCallers++;
                        }
                    }
                    catch { }
                }

                if (transpiledCallers == 0)
                    Log.Error($"{LogPrefix}Dialog_RenameAreaUnified: no callers found for ApplyChanges/UpdateDataWithPreview/RevertChanges/ResetToDefaults!");
                else
                    Log.Message($"{LogPrefix}installed (Dialog_RenameAreaUnified): {transpiledCallers} caller methods transpiled; zone + room edits synced and UI-open mutation isolated.");
            }
            catch (Exception e)
            {
                Log.Error($"{LogPrefix}Dialog_RenameAreaUnified setup failed, zone rename stays local: {e}");
            }
        }

        private static bool PreGetOrCreateZoneUiDetached(object __instance, Zone zone, ref object __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || LabOff.Row(371) || zone == null)
                return true;
            var existing = getCustomZoneDataFor.Invoke(__instance, [zone]);
            var copy = customZoneDataCtor.Invoke([zone, zone.Map, existing == null ? null : customDataLabelField(existing)]);
            if (existing != null)
            {
                customDataColorField(copy) = customDataColorField(existing);
                customDataShowLabelField?.SetValue(copy, customDataShowLabelField.GetValue(existing));
                customDataPositionOffsetField?.SetValue(copy, customDataPositionOffsetField.GetValue(existing));
                customDataOrientationField?.SetValue(copy, customDataOrientationField.GetValue(existing));
                customDataVanillaLabelField?.SetValue(copy, customDataVanillaLabelField.GetValue(existing));
            }
            __result = copy;
            return false;
        }

        private static bool PreGetOrCreateRoomUiDetached(object __instance, Room room, IntVec3 loc, ref object __result)
        {
            if (!MP.IsInMultiplayer || !MP.InInterface || MP.IsExecutingSyncCommand || LabOff.Row(371) || room?.Map == null)
                return true;
            var existing = getCustomRoomDataFor.Invoke(__instance, [room]);
            var existingMap = existing != null && roomDataMapField != null ? (roomDataMapField.GetValue(existing) as Map ?? room.Map) : room.Map;
            var existingCell = existing != null && roomDataKeyCellField != null ? (IntVec3)roomDataKeyCellField.GetValue(existing) : loc;
            string existingLabel = existing != null && roomDataLabelField != null ? (roomDataLabelField.GetValue(existing) as string ?? "") : "";
            var copy = customRoomDataCtor.Invoke([room, existingMap, existingLabel, existingCell]);
            if (existing != null)
            {
                roomDataColorField?.SetValue(copy, roomDataColorField.GetValue(existing));
                roomDataShowLabelField?.SetValue(copy, roomDataShowLabelField.GetValue(existing));
                roomDataPosField?.SetValue(copy, roomDataPosField.GetValue(existing));
                roomDataOrientField?.SetValue(copy, roomDataOrientField.GetValue(existing));
            }
            __result = copy;
            return false;
        }

        private static IEnumerable<CodeInstruction> TranspileUnifiedDialogCallers(IEnumerable<CodeInstruction> instructions)
        {
            var hookPreview = AccessTools.Method(typeof(LabelsOnFloor), nameof(HookUnifiedPreview));
            var hookApply = AccessTools.Method(typeof(LabelsOnFloor), nameof(HookUnifiedApply));
            var hookRevert = AccessTools.Method(typeof(LabelsOnFloor), nameof(HookUnifiedRevert));
            var hookReset = AccessTools.Method(typeof(LabelsOnFloor), nameof(HookUnifiedReset));
            foreach (var ins in instructions)
            {
                if (ins.operand is MethodInfo mi)
                {
                    if (mi == unifiedOrigPreview)
                    {
                        yield return new CodeInstruction(OpCodes.Call, hookPreview).WithLabels(ins.labels).WithBlocks(ins.blocks);
                        continue;
                    }
                    if (mi == unifiedOrigApply)
                    {
                        yield return new CodeInstruction(OpCodes.Call, hookApply).WithLabels(ins.labels).WithBlocks(ins.blocks);
                        continue;
                    }
                    if (mi == unifiedOrigRevert)
                    {
                        yield return new CodeInstruction(OpCodes.Call, hookRevert).WithLabels(ins.labels).WithBlocks(ins.blocks);
                        continue;
                    }
                    if (mi == unifiedOrigReset)
                    {
                        yield return new CodeInstruction(OpCodes.Call, hookReset).WithLabels(ins.labels).WithBlocks(ins.blocks);
                        continue;
                    }
                }
                yield return ins;
            }
        }

        private static bool IsUnifiedZoneDialog(object dialog, out Zone zone)
        {
            zone = null;
            if (dialog == null || unifiedCustomDataField == null || adapterGetAreaType == null)
                return false;
            var data = unifiedCustomDataField.GetValue(dialog);
            if (data == null) return false;
            if (!string.Equals(adapterGetAreaType.Invoke(data, null) as string, "Zone", StringComparison.Ordinal))
                return false;
            if (!zoneAdapterType.IsInstanceOfType(data))
                return false;
            zone = adapterZoneField.GetValue(data) as Zone;
            return zone != null;
        }

        private static bool IsUnifiedRoomDialog(object dialog, out Map map, out IntVec3 keyCell)
        {
            map = null;
            keyCell = IntVec3.Invalid;
            if (dialog == null || unifiedCustomDataField == null || adapterGetAreaType == null || roomAdapterType == null || adapterRoomDataField == null)
                return false;
            var adapter = unifiedCustomDataField.GetValue(dialog);
            if (adapter == null || !roomAdapterType.IsInstanceOfType(adapter))
                return false;
            if (!string.Equals(adapterGetAreaType.Invoke(adapter, null) as string, "Room", StringComparison.Ordinal))
                return false;
            var roomData = adapterRoomDataField.GetValue(adapter);
            if (roomData == null) return false;
            map = roomDataMapField?.GetValue(roomData) as Map;
            if (roomDataKeyCellField != null)
                keyCell = (IntVec3)roomDataKeyCellField.GetValue(roomData);
            if (map == null && roomDataRoomObjectField?.GetValue(roomData) is Room r)
            {
                map = r.Map;
                if (!keyCell.IsValid && r.Cells != null)
                {
                    foreach (var c in r.Cells) { keyCell = c; break; }
                }
            }
            return map != null && keyCell.IsValid && keyCell.InBounds(map);
        }

        private static void HookUnifiedPreview(object dialog, Action updateAction)
        {
            if (MP.IsInMultiplayer && !LabOff.Row(371) && (IsUnifiedZoneDialog(dialog, out _) || IsUnifiedRoomDialog(dialog, out _, out _)))
                return;
            unifiedOrigPreview.Invoke(dialog, [updateAction]);
        }

        private static void HookUnifiedRevert(object dialog)
        {
            if (MP.IsInMultiplayer && !LabOff.Row(371) && (IsUnifiedZoneDialog(dialog, out _) || IsUnifiedRoomDialog(dialog, out _, out _)))
                return;
            unifiedOrigRevert.Invoke(dialog, null);
        }

        private static void HookUnifiedApply(object dialog)
        {
            if (!MP.IsInMultiplayer || LabOff.Row(371))
            {
                unifiedOrigApply.Invoke(dialog, null);
                return;
            }

            string label = unifiedCustomLabelFromName != null
                ? unifiedCustomLabelFromName.Invoke(dialog, null) as string
                : (unifiedCurNameField.GetValue(dialog) as string)?.Trim().ToUpper();
            var color = (Color?)unifiedSelectedColorField.GetValue(dialog);
            var show = (bool?)unifiedShowLabelField.GetValue(dialog);
            var pos = (Vector2?)unifiedPositionOffsetField.GetValue(dialog);
            int orient = Convert.ToInt32(unifiedOrientationField.GetValue(dialog));

            if (IsUnifiedZoneDialog(dialog, out var zone))
            {
                SyncApplyZoneUnified(
                    zone,
                    label != null, label ?? "",
                    color.HasValue, color ?? default,
                    show.HasValue, show ?? false,
                    pos.HasValue, pos ?? default,
                    orient);
                return;
            }
            if (IsUnifiedRoomDialog(dialog, out var map, out var keyCell))
            {
                SyncApplyRoomUnified(
                    map, keyCell,
                    label != null, label ?? "",
                    color.HasValue, color ?? default,
                    show.HasValue, show ?? false,
                    pos.HasValue, pos ?? default,
                    orient);
                return;
            }
            unifiedOrigApply.Invoke(dialog, null);
        }

        private static void HookUnifiedReset(object dialog)
        {
            if (!MP.IsInMultiplayer || LabOff.Row(371))
            {
                unifiedOrigReset.Invoke(dialog, null);
                return;
            }

            bool isZone = IsUnifiedZoneDialog(dialog, out var zone);
            Map map = null;
            IntVec3 keyCell = IntVec3.Invalid;
            bool isRoom = !isZone && IsUnifiedRoomDialog(dialog, out map, out keyCell);
            if (!isZone && !isRoom)
            {
                unifiedOrigReset.Invoke(dialog, null);
                return;
            }

            var data = unifiedCustomDataField.GetValue(dialog);
            string defName = (data != null && adapterGetDefaultName != null ? adapterGetDefaultName.Invoke(data, null) as string : null)
                             ?? (isZone ? (zone.label ?? "Zone") : "Room");
            unifiedCurNameField.SetValue(dialog, defName.ToUpper());
            unifiedSelectedColorField.SetValue(dialog, null);
            unifiedShowLabelField.SetValue(dialog, null);
            unifiedPositionOffsetField.SetValue(dialog, null);
            if (labelOrientationType != null)
                unifiedOrientationField.SetValue(dialog, Enum.ToObject(labelOrientationType, 0));

            if (isZone)
                SyncApplyZoneUnified(zone, false, "", false, default, false, false, false, default, 0);
            else
                SyncApplyRoomUnified(map, keyCell, false, "", false, default, false, false, false, default, 0);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void SyncApplyZoneUnified(
            Zone zone,
            bool hasLabel, string label,
            bool hasColor, Color color,
            bool hasShowLabel, bool showLabel,
            bool hasPositionOffset, Vector2 positionOffset,
            int orientation)
        {
            if (zone == null)
                return;

            string normalizedLabel = hasLabel && !string.IsNullOrWhiteSpace(label) ? label : null;
            var manager = Find.World?.GetComponent(zoneLabelManagerType);
            var data = manager == null ? null : getOrCreateCustomData(manager, zone);
            string vanillaLabel = null;
            if (data != null)
            {
                if (customDataVanillaLabelField != null)
                {
                    vanillaLabel = customDataVanillaLabelField.GetValue(data) as string;
                    if (string.IsNullOrEmpty(vanillaLabel) && string.IsNullOrEmpty(customDataLabelField(data)))
                    {
                        vanillaLabel = zone.label;
                        customDataVanillaLabelField.SetValue(data, vanillaLabel);
                    }
                }
                customDataLabelField(data) = normalizedLabel;
                customDataColorField(data) = hasColor ? color : null;
                customDataShowLabelField?.SetValue(data, hasShowLabel ? (bool?)showLabel : null);
                customDataPositionOffsetField?.SetValue(data, hasPositionOffset ? (Vector2?)positionOffset : null);
                if (customDataOrientationField != null && labelOrientationType != null)
                    customDataOrientationField.SetValue(data, Enum.ToObject(labelOrientationType, orientation));
            }

            if (normalizedLabel != null)
            {
                zone.label = normalizedLabel;
            }
            else if (!string.IsNullOrEmpty(vanillaLabel))
            {
                zone.label = vanillaLabel;
            }
            else if (zone is RimWorld.Zone_Growing zg && zg.GetPlantDefToGrow() != null)
            {
                zone.label = zg.GetPlantDefToGrow().label;
            }

            RefreshFloorLabels();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void SyncApplyRoomUnified(
            Map map, IntVec3 keyCell,
            bool hasLabel, string label,
            bool hasColor, Color color,
            bool hasShowLabel, bool showLabel,
            bool hasPositionOffset, Vector2 positionOffset,
            int orientation)
        {
            if (map == null || !keyCell.InBounds(map) || roomLabelManagerType == null || customRoomDataCtor == null)
                return;
            var room = keyCell.GetRoom(map);
            if (room == null) return;
            var manager = Find.World?.GetComponent(roomLabelManagerType);
            if (manager == null) return;

            var data = getCustomRoomDataFor?.Invoke(manager, [room]);
            if (data == null && roomLabelsListField?.GetValue(manager) is System.Collections.IList list)
            {
                // Construct directly with `map` (never Find.CurrentMap, which differs per client in MP)
                data = customRoomDataCtor.Invoke([room, map, "", keyCell]);
                list.Add(data);
            }
            if (data == null) return;

            string normalizedLabel = hasLabel && !string.IsNullOrWhiteSpace(label) ? label : null;
            roomDataRoomObjectField?.SetValue(data, room);
            roomDataLabelField?.SetValue(data, normalizedLabel);
            roomDataColorField?.SetValue(data, hasColor ? (Color?)color : null);
            roomDataShowLabelField?.SetValue(data, hasShowLabel ? (bool?)showLabel : null);
            roomDataPosField?.SetValue(data, hasPositionOffset ? (Vector2?)positionOffset : null);
            if (roomDataOrientField != null && labelOrientationType != null)
                roomDataOrientField.SetValue(data, Enum.ToObject(labelOrientationType, orientation));

            RefreshFloorLabels();
        }

        // ---- zone data cleanup (FIXES row 435) ----------------------------------------------------------------------------------------

        // FIXES row 435. CustomZoneLabelManagerComponent.CleanupMissingZones runs every 300 ticks and removes each CustomZoneData whose
        // IsZoneStillValid() is false. GetZone() looks only in _map.zoneManager.AllZones. In a multifaction game the world tick sets every map's
        // zoneManager to the spectator faction's, so the zones of the player factions are never found and every entry (name, colour) is deleted.
        // Fix: in multifaction, the entry is valid when the map's current zone manager or any faction's zone manager of that map
        // (MultiplayerMapComp.factionData, found with Extensions.MpComp(map)) has a zone with its ZoneId. When nothing can be read it counts as valid (never delete).
        // Reads saved data only, no Rand, no local state: same result on every PC. Single player, plain co-op and lab switch row 435 run the original.
        private static FieldInfo validMapField;
        private static FieldInfo validZoneIdField;
        private static bool validInit;
        private static bool multifactionReady;
        private static bool dataReady;
        private static bool validWarned;
        private static Func<bool> multifactionGetter;
        private static Func<Map, object> mpCompGetter;
        private static FieldInfo factionDataField;
        private static FieldInfo factionZoneManagerField;

        // Harmony prefix: returning false skips the original, __result is ours.
        private static bool PreIsZoneStillValid(object __instance, ref bool __result)
        {
            if (!MP.IsInMultiplayer || LabOff.Row(435))
                return true;

            try
            {
                if (!validInit)
                {
                    validInit = true;
                    InitValidAccessors();
                }
                // FIXES row 435 v2: when the multifaction flag cannot be read, plain co-op must not change: run the original.
                if (!multifactionReady)
                    return true;
                if (!multifactionGetter())
                    return true;
                // multifaction is known true from here: when the faction data cannot be read, keep the entry (never delete).
                if (!dataReady)
                {
                    __result = true;
                    return false;
                }

                var map = validMapField.GetValue(__instance) as Map;
                if (map == null)
                    return true; // the original returns false for a null map, as before
                var id = (int)validZoneIdField.GetValue(__instance);

                if (HasZone(map.zoneManager, id))
                {
                    __result = true;
                    return false;
                }
                // FIXES row 435 v2: MultiplayerMapComp is not a MapComponent. Multiplayer keeps it in Multiplayer.game.mapComps and
                // finds it with Extensions.MpComp(Map). null = no faction data for this map: the original runs.
                var comp = mpCompGetter(map);
                if (comp != null && factionDataField.GetValue(comp) is System.Collections.IDictionary data)
                {
                    foreach (var fd in data.Values)
                    {
                        if (fd != null && HasZone(factionZoneManagerField.GetValue(fd) as ZoneManager, id))
                        {
                            __result = true;
                            return false;
                        }
                    }
                }
                return true; // no faction has the zone: the original (false) removes it
            }
            catch (Exception e)
            {
                // reading the multifaction flag or the faction data threw: keep the entry in multifaction only
                if (!validWarned)
                {
                    validWarned = true;
                    Log.Warning($"{LogPrefix}cannot read the faction zone managers, floor label zone data is kept: {e.Message}");
                }
                if (multifactionReady)
                {
                    __result = true;
                    return false;
                }
                return true;
            }
        }

        private static bool HasZone(ZoneManager zm, int id)
        {
            if (zm == null)
                return false;
            var zones = zm.AllZones;
            for (var i = 0; i < zones.Count; i++)
                if (zones[i].ID == id)
                    return true;
            return false;
        }

        private static void InitValidAccessors()
        {
            multifactionReady = false;
            dataReady = false;
            try
            {
                var mpType = AccessTools.TypeByName("Multiplayer.Client.Multiplayer")
                             ?? throw new TypeLoadException("Multiplayer.Client.Multiplayer");
                var gameCompGetter = AccessTools.DeclaredPropertyGetter(mpType, "GameComp")
                                     ?? throw new MissingMethodException("Multiplayer.Client.Multiplayer", "get_GameComp");
                var gameCompType = AccessTools.TypeByName("Multiplayer.Client.Comp.MultiplayerGameComp")
                                   ?? AccessTools.TypeByName("Multiplayer.Client.MultiplayerGameComp")
                                   ?? throw new TypeLoadException("MultiplayerGameComp");
                var multifactionField = AccessTools.Field(gameCompType, "multifaction")
                                        ?? throw new MissingFieldException(gameCompType.FullName, "multifaction");
                multifactionGetter = () =>
                {
                    var gc = gameCompGetter.Invoke(null, null);
                    return gc != null && (bool)multifactionField.GetValue(gc);
                };
                multifactionReady = true;
            }
            catch (Exception e)
            {
                // plain co-op keeps the original behaviour: no kept entries, only this one warning
                validWarned = true;
                Log.Warning($"{LogPrefix}row 435 cannot read the multifaction flag, floor label zone data cleanup is unchanged: {e.Message}");
                return;
            }

            try
            {
                var mapCompType = AccessTools.TypeByName("Multiplayer.Client.MultiplayerMapComp")
                                  ?? throw new TypeLoadException("MultiplayerMapComp");
                var extType = AccessTools.TypeByName("Multiplayer.Client.Extensions")
                              ?? throw new TypeLoadException("Multiplayer.Client.Extensions");
                var mpCompMethod = AccessTools.Method(extType, "MpComp", new[] { typeof(Map) })
                                   ?? throw new MissingMethodException("Multiplayer.Client.Extensions", "MpComp");
                mpCompGetter = m => mpCompMethod.Invoke(null, new object[] { m });
                factionDataField = AccessTools.Field(mapCompType, "factionData")
                                   ?? throw new MissingFieldException(mapCompType.FullName, "factionData");
                var fmdType = AccessTools.TypeByName("Multiplayer.Client.FactionMapData")
                              ?? throw new TypeLoadException("FactionMapData");
                factionZoneManagerField = AccessTools.Field(fmdType, "zoneManager")
                                          ?? throw new MissingFieldException(fmdType.FullName, "zoneManager");
                if (validMapField == null || validZoneIdField == null)
                    throw new MissingFieldException("CustomZoneData._map or ZoneId");
                dataReady = true;
            }
            catch (Exception e)
            {
                validWarned = true;
                Log.Warning($"{LogPrefix}row 435 accessors missing, floor label zone data is kept in multifaction: {e.Message}");
            }
        }

        // ---- the rename window ---------------------------------------------------------------------------------------------------------

        // Designator_Rename.DesignateSingleCell runs as a synced command on every PC and opens the rename window there.
        private static bool PreWindowStackAdd(Window window)
            => window == null || !MP.IsInMultiplayer || !MP.IsExecutingSyncCommand || MP.IsExecutingSyncCommandIssuedBySelf
               || !((zoneDialogType != null && zoneDialogType.IsInstanceOfType(window))
                    || (roomDialogType != null && roomDialogType.IsInstanceOfType(window))
                    || (unifiedDialogType != null && unifiedDialogType.IsInstanceOfType(window)))
               || LabOff.Row(371); // lab switch row 371 (package G, 17 Nov): off = old behaviour (window opens on every PC)

        // ---- the rename OK button -----------------------------------------------------------------------------------------------------

        private static IEnumerable<CodeInstruction> TranspileDoWindowContents(IEnumerable<CodeInstruction> instructions)
            => RewriteApplyCall(instructions, out _);

        // "ldarg.0; call instance ApplyChanges()" becomes "ldarg.0; call ApplyZoneChangesHook(Window)".
        // Both take the dialog from the stack and leave nothing, so only the call changes (it keeps the labels and blocks).
        private static List<CodeInstruction> RewriteApplyCall(IEnumerable<CodeInstruction> instructions, out int rewritten)
        {
            rewritten = 0;
            var result = new List<CodeInstruction>();
            foreach (var ci in instructions)
            {
                if (!ci.Calls(applyChanges))
                {
                    result.Add(ci);
                    continue;
                }

                var call = new CodeInstruction(OpCodes.Call, applyZoneChangesHook);
                call.labels.AddRange(ci.labels);
                call.blocks.AddRange(ci.blocks);
                result.Add(call);
                rewritten++;
            }
            return result;
        }

        // In the interface: single player runs the mod's own ApplyChanges, MP sends what the dialog holds as one command.
        // The mod trims the name, the label and the custom data get the trimmed name (ApplyChanges: "curName?.Trim() ?? """).
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ApplyZoneChangesHook(Window dialog)
        {
            if (!MP.IsInMultiplayer)
            {
                applyChangesInvoker(dialog);
                return;
            }

            // lab switch row 371 (package G, 17 Nov): off = old behaviour (the dialog's own local ApplyChanges)
            if (LabOff.Row(371))
            {
                applyChangesInvoker(dialog);
                return;
            }

            var color = dialogColorField(dialog);
            SyncApplyZoneChanges(dialogZoneField(dialog), dialogNameField(dialog)?.Trim() ?? "", color.HasValue, color ?? default);
        }

        // ---- synced -------------------------------------------------------------------------------------------------------------------

        // The zone rename, on every PC: the zone is named by the argument (found again by zone id through its map). The write is the one the
        // dialog made, and the same one the synced RenamableLabel setter makes. A call made while MP is not in a game, or while a command runs,
        // only runs the body.
        // NoInlining: Multiplayer patches this method (sync prefix) - its caller (the hook) must call it, never inline its body.
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void SyncApplyZoneChanges(Zone zone, string label, bool hasColor, Color color)
        {
            if (zone == null)
                return;

            zone.label = label;

            // The mod's saved per zone data: the label and colour fields ApplyChanges writes, set on the entry GetOrCreateCustomData finds by
            // zone ID. The component comes from the live world here, not from the mod's cached copy that its dialog and floor labels read.
            // The two are the same object after the first Draw that follows a load (the reset below); until that Draw the cached copy can be
            // an older one, and ApplyChanges would have written into it.
            var manager = Find.World?.GetComponent(zoneLabelManagerType);
            var data = manager == null ? null : getOrCreateCustomData(manager, zone);
            if (data != null)
            {
                customDataLabelField(data) = label;
                customDataColorField(data) = hasColor ? color : null;
            }

            RefreshFloorLabels();
        }

        // ---- the mod's cached world components ----------------------------------------------------------------------------------------

        // Game.FinalizeInit ends every game load and new game, in single player and multiplayer (hosting, join point, arbiter, joiner).
        // LabelsOnFloorMod.Draw takes the two world components only while LabelPlacementHandler is null, so a null here makes its next Draw
        // call InitializeWorldComponents with the live ones. The old mesh handler (and its cached meshes) is dropped once per load.
        // NoInlining: a Harmony postfix target.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void PostGameFinalizeInit()
        {
            if (resetInstanceGetter == null || placementHandlerSetter == null)
                return;

            try
            {
                var mod = resetInstanceGetter.Invoke(null, null);
                // new object[] { null }: a plain null would be read as "no arguments"
                if (mod != null)
                    placementHandlerSetter.Invoke(mod, new object[] { null });
            }
            catch (Exception e)
            {
                // cosmetic only: never let it stop the game from loading
                Log.Warning($"{LogPrefix}resetting the floor label state failed: {e.Message}");
            }
        }

        // Unsaved drawing cache of the mod, not simulation state: the clicking PC marked it dirty at the end of ApplyChanges.
        private static void RefreshFloorLabels()
        {
            if (setDirty == null)
                return;

            try
            {
                var mod = modInstanceGetter.Invoke(null, null);
                var handler = mod == null ? null : placementHandlerGetter.Invoke(mod, null);
                if (handler != null)
                    setDirty.Invoke(handler, setDirtyTakesBool ? new object[] { true } : null);
            }
            catch (Exception e)
            {
                // cosmetic only: never let it stop the command
                Log.Warning($"{LogPrefix}refreshing the floor labels failed: {e.Message}");
            }
        }
    }
}
