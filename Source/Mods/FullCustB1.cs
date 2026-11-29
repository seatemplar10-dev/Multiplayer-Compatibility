using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Multiplayer.API;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>VPE - Deadlife: Deadlife_RemoveSgamblerFaction deletes AlliedShamblers directly from allFactions on every Game.LoadGame, leaving 99 dangling Faction references and mutating allFactions on MP join-point loads.</summary>
    [MpCompatFor("VPE.Deadlife.Sentinel")]
    internal class FullCustB1VpeDeadlife
    {
        public FullCustB1VpeDeadlife(ModContentPack mod)
        {
            var m = AccessTools.Method("VPE_Deadlife.Deadlife_RemoveSgamblerFaction:Postfix");
            if (m != null)
            {
                MpCompat.harmony.Patch(m, prefix: new HarmonyMethod(typeof(FullCustB1VpeDeadlife), nameof(SkipInMp)));
                Log.Message("[MPCompat - FULL1127 B1] VPE.Deadlife.Sentinel: skipped Deadlife_RemoveSgamblerFaction on MP Game.LoadGame");
            }
        }

        private static bool SkipInMp() => !MP.IsInMultiplayer;
    }

    /// <summary>Medieval Overhaul: fuel and stew pot ITabs use cloned thing filter UIs, so MP never sets the filter context.</summary>
    [MpCompatFor("dankpyon.medieval.overhaul")]
    internal class FullCustB1MedievalOverhaul
    {
        public FullCustB1MedievalOverhaul(ModContentPack mod)
        {
            foreach (var name in new[] { "MedievalOverhaul.ITab_Fuel", "MedievalOverhaul.ITab_StewPot" })
            {
                var type = AccessTools.TypeByName(name);
                MpCompat.harmony.Patch(AccessTools.Method(type, "FillTab"),
                    prefix: new HarmonyMethod(typeof(FullCustB1MedievalOverhaul), nameof(PreFillTab)),
                    postfix: new HarmonyMethod(typeof(FullCustB1MedievalOverhaul), nameof(PostFillTab)));
            }
            Log.Message("[MPCompat - FULL1127 B1] dankpyon.medieval.overhaul: ITab_Fuel/ITab_StewPot thing filter context registered");
        }

        private static void PreFillTab(ITab __instance)
        {
            if (__instance.SelThing is ThingWithComps thing)
                MP.SetThingFilterContext(new FuelFilterContext(thing));
        }

        private static void PostFillTab() => MP.SetThingFilterContext(null);

        private static ThingComp FuelComp(ThingWithComps thing)
        {
            var handler = AccessTools.TypeByName("MedievalOverhaul.ICompFuelHandler");
            var stat = AccessTools.TypeByName("MedievalOverhaul.CompRefuelableStat");
            return thing.AllComps.FirstOrDefault(c => handler != null && handler.IsInstanceOfType(c))
                ?? thing.AllComps.FirstOrDefault(c => stat != null && stat.IsInstanceOfType(c));
        }

        private record FuelFilterContext(ThingWithComps Thing) : ThingFilterContext
        {
            public override ThingFilter Filter
            {
                get
                {
                    var comp = FuelComp(Thing);
                    return comp == null ? null : AccessTools.Property(comp.GetType(), "AllowedFuelFilter")?.GetValue(comp) as ThingFilter;
                }
            }

            public override ThingFilter ParentFilter
            {
                get
                {
                    var comp = FuelComp(Thing);
                    var props = comp?.props;
                    return props == null ? null : AccessTools.Field(props.GetType(), "fuelFilter")?.GetValue(props) as ThingFilter;
                }
            }
        }
    }
}
