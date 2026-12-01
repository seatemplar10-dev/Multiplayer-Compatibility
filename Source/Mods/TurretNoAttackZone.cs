using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;
using Verse.Profile;

namespace Multiplayer.Compat
{
    /// <summary>Turret exclusion area (SunsetModerTeam.TurretNoAttackZone, Steam 3632559268)</summary>
    /// <remarks>
    /// Designator_AreaNoAttackZone.SelectedUpdate() lazily creates Area_NoAttackZone and Area_NoAttackZone_ExplosionOnly
    /// inside local UI rendering, consuming Find.UniqueIDsManager.GetNextAreaID() x2 on one PC only -> AreaID desync.
    /// Fix in MP:
    /// 1) Create both areas deterministically in AreaManager.AddStartingAreas (and defensively inside synced DesignateSingleCell
    ///    for pre-patch saves where the areas were not yet added).
    /// 2) In SelectedUpdate, never construct new areas in UI — only call MarkForDraw() on areas that already exist.
    /// 3) Guard CanDesignateCell against null areas on pre-patch saves so hovering never NREs or allocates in UI.
    /// 4) Clear MoveableAreasExtension static dictionaries on ClearAllMapsAndWorld.
    /// </remarks>
    [MpCompatFor("sunsetmoderteam.turretnoattackzone")]
    public class TurretNoAttackZoneCompat
    {
        private const string LogPrefix = "[MPCompat - TurretNoAttackZone] ";

        private static Type areaNoAttackType;
        private static Type areaExplosionOnlyType;
        private static ConstructorInfo areaNoAttackCtor;
        private static ConstructorInfo areaExplosionOnlyCtor;

        private static FieldInfo designatorModeField;
        private static FastInvokeHandler designatorExplosionOnlyGetter;

        private static FieldInfo moveableNoAttackDictField;
        private static FieldInfo moveableExplosionOnlyDictField;

        public TurretNoAttackZoneCompat(ModContentPack mod)
        {
            var designatorType = AccessTools.TypeByName("NoAttackZone.Designator_AreaNoAttackZone");
            areaNoAttackType = AccessTools.TypeByName("NoAttackZone.Area_NoAttackZone");
            areaExplosionOnlyType = AccessTools.TypeByName("NoAttackZone.Area_NoAttackZone_ExplosionOnly");

            if (designatorType == null || areaNoAttackType == null || areaExplosionOnlyType == null)
            {
                Log.Warning(LogPrefix + "NoAttackZone types not found, compat skipped");
                return;
            }

            areaNoAttackCtor = AccessTools.DeclaredConstructor(areaNoAttackType, new[] { typeof(AreaManager) });
            areaExplosionOnlyCtor = AccessTools.DeclaredConstructor(areaExplosionOnlyType, new[] { typeof(AreaManager) });
            designatorModeField = AccessTools.DeclaredField(designatorType, "mode");
            var expProp = AccessTools.DeclaredPropertyGetter(designatorType, "explosionOnly");

            var selectedUpdate = AccessTools.DeclaredMethod(designatorType, "SelectedUpdate", Type.EmptyTypes);
            var canDesignateCell = AccessTools.DeclaredMethod(designatorType, "CanDesignateCell", new[] { typeof(IntVec3) });
            var designateSingleCell = AccessTools.DeclaredMethod(designatorType, "DesignateSingleCell", new[] { typeof(IntVec3) });
            var addStartingAreas = AccessTools.DeclaredMethod(typeof(AreaManager), nameof(AreaManager.AddStartingAreas), Type.EmptyTypes);

            if (areaNoAttackCtor == null || areaExplosionOnlyCtor == null || designatorModeField == null || expProp == null
                || selectedUpdate == null || canDesignateCell == null || designateSingleCell == null || addStartingAreas == null)
            {
                Log.Warning(LogPrefix + "required NoAttackZone members not found, compat skipped");
                return;
            }

            designatorExplosionOnlyGetter = MethodInvoker.GetHandler(expProp);

            var h = MpCompat.harmony;
            var self = typeof(TurretNoAttackZoneCompat);

            h.Patch(addStartingAreas, postfix: new HarmonyMethod(self, nameof(PostAddStartingAreas)));
            h.Patch(selectedUpdate, prefix: new HarmonyMethod(self, nameof(PreSelectedUpdate)) { priority = Priority.First });
            h.Patch(canDesignateCell, prefix: new HarmonyMethod(self, nameof(PreCanDesignateCell)) { priority = Priority.First });
            h.Patch(designateSingleCell, prefix: new HarmonyMethod(self, nameof(PreDesignateSingleCell)) { priority = Priority.First });

            var moveableExtType = AccessTools.TypeByName("NoAttackZone.MoveableAreasExtension");
            if (moveableExtType != null)
            {
                moveableNoAttackDictField = AccessTools.DeclaredField(moveableExtType, "noAttackZones");
                moveableExplosionOnlyDictField = AccessTools.DeclaredField(moveableExtType, "noAttackZonesExplosionOnly");
                var clearAll = AccessTools.DeclaredMethod(typeof(MemoryUtility), nameof(MemoryUtility.ClearAllMapsAndWorld));
                if (clearAll != null && (moveableNoAttackDictField != null || moveableExplosionOnlyDictField != null))
                {
                    h.Patch(clearAll, postfix: new HarmonyMethod(self, nameof(PostClearAllMapsAndWorld)));
                }
            }

            Log.Message(LogPrefix + "deterministic Area_NoAttackZone creation and UI AreaID guard active");
        }

        private static Area FindArea(AreaManager areaManager, Type areaType)
        {
            var areas = areaManager?.AllAreas;
            if (areas == null)
                return null;
            for (int i = 0; i < areas.Count; i++)
            {
                var a = areas[i];
                if (a != null && areaType.IsInstanceOfType(a))
                    return a;
            }
            return null;
        }

        private static void EnsureNoAttackAreas(AreaManager areaManager)
        {
            if (areaManager?.AllAreas == null)
                return;

            if (FindArea(areaManager, areaNoAttackType) == null)
                areaManager.AllAreas.Add((Area)areaNoAttackCtor.Invoke(new object[] { areaManager }));

            if (FindArea(areaManager, areaExplosionOnlyType) == null)
                areaManager.AllAreas.Add((Area)areaExplosionOnlyCtor.Invoke(new object[] { areaManager }));
        }

        private static void PostAddStartingAreas(AreaManager __instance)
        {
            if (!MP.IsInMultiplayer || __instance == null)
                return;
            EnsureNoAttackAreas(__instance);
        }

        private static bool PreSelectedUpdate(Designator __instance)
        {
            if (!MP.IsInMultiplayer)
                return true;

            GenUI.RenderMouseoverBracket();
            var am = __instance?.Map?.areaManager;
            if (am != null)
            {
                FindArea(am, areaNoAttackType)?.MarkForDraw();
                FindArea(am, areaExplosionOnlyType)?.MarkForDraw();
            }
            return false;
        }

        private static bool PreCanDesignateCell(Designator __instance, IntVec3 c, ref AcceptanceReport __result)
        {
            if (!MP.IsInMultiplayer)
                return true;

            var map = __instance?.Map;
            if (map == null || !c.InBounds(map))
            {
                __result = false;
                return false;
            }

            var am = map.areaManager;
            Area noAttack = am != null ? FindArea(am, areaNoAttackType) : null;
            Area explosionOnly = am != null ? FindArea(am, areaExplosionOnlyType) : null;
            if (noAttack != null && explosionOnly != null)
                return true;

            // Pre-patch save where areas have not been created yet: never allocate in UI, allow Add so synced DesignateSingleCell creates them.
            var mode = (DesignateMode)designatorModeField.GetValue(__instance);
            if (mode != DesignateMode.Add)
            {
                bool hasExp = explosionOnly != null && explosionOnly[c];
                bool hasAll = noAttack != null && noAttack[c];
                __result = hasExp || hasAll;
                return false;
            }

            bool isExp = (bool)designatorExplosionOnlyGetter(__instance);
            Area target = isExp ? explosionOnly : noAttack;
            __result = target == null || !target[c];
            return false;
        }

        private static void PreDesignateSingleCell(Designator __instance)
        {
            if (!MP.IsInMultiplayer)
                return;
            var am = __instance?.Map?.areaManager;
            if (am != null)
                EnsureNoAttackAreas(am);
        }

        private static void PostClearAllMapsAndWorld()
        {
            try { (moveableNoAttackDictField?.GetValue(null) as IDictionary)?.Clear(); } catch { }
            try { (moveableExplosionOnlyDictField?.GetValue(null) as IDictionary)?.Clear(); } catch { }
        }
    }
}
