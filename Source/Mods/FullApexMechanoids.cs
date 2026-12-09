using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Apex Mechanoids: FULL1127 class H sweep table (8 rows, helper PatchPushPopRand). Rand drawn on visual-only paths that differ per client.</summary>
    [MpCompatFor("mortis.apexmechanoids")]
    class FullApexMechanoids
    {
        private static readonly string[] Methods =
        {
            "ApexMechanoids.Mote_PulseWaveEmitter:SpawnRingFlecks",
            "ApexMechanoids.CompAbility_ShockwaveWarmup:SpawnChargeFlecks",
            "ApexMechanoids.Mote_ShockwaveEmitter:EmitRing",
            "ApexMechanoids.TerminusOverdriveCapeUtility:SpawnBurst",
            "ApexMechanoids.CompToxicPurifier:ThrowToxicAirPuffUp",
            "ApexMechanoids.Mote_ShockwaveBlastWave:EmitElectricalPulseFront",
            "ApexMechanoids.CompAbility_SpawnSirenSongNotes:CompTick"
        };

        public FullApexMechanoids(ModContentPack mod)
        {
            var found = new List<MethodBase>();
            foreach (var method in Methods)
            {
                var m = AccessTools.DeclaredMethod(method) ?? AccessTools.Method(method);
                if (m == null) Log.Error($"[MPCompat - FULL1127 H] Apex Mechanoids: method {method} not found");
                else found.Add(m);
            }
            PatchingUtilities.PatchPushPopRand(found);

            // ApplyWaveToPawn runs sim (StunFor + AddHediff) before a camera-gated fleck Rand.Range;
            // isolate ONLY the visual Rand.Range call instead of wrapping the entire sim method in PushPopRand.
            var applyWaveM = AccessTools.DeclaredMethod("ApexMechanoids.Mote_PulseWaveEmitter:ApplyWaveToPawn");
            if (applyWaveM != null)
                MpCompat.harmony.Patch(applyWaveM, transpiler: new HarmonyMethod(typeof(Wave1PlatformDeterminism), nameof(Wave1PlatformDeterminism.TranspileRandRangeToIsolated)));

            Log.Message($"[MPCompat - FULL1127 H] Apex Mechanoids: {found.Count} of {Methods.Length} visual methods patched + ApplyWaveToPawn fleck RNG isolated");
        }
    }
}
