using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Multiplayer.API;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>Alpha Biomes by Sarg Bjornson</summary>
    /// <see href="https://github.com/juanosarg/AlphaBiomes"/>
    /// <see href="https://steamcommunity.com/sharedfiles/filedetails/?id=1841354677"/>
    [MpCompatFor("sarg.alphabiomes")]
    class AlphaBiomes
    {
        private static AccessTools.FieldRef<object, Building> buildingField;
        private static FieldInfo agariluxParticlesField;

        public AlphaBiomes(ModContentPack mod)
        {
            if (!LabOff.Row(498)) // row 498: camera-gated Rand (GenView.ShouldSpawnMotesAt) differs per PC
            {
                PatchingUtilities.PatchPushPopRand("AlphaBiomes.MagmaSprayer:ThrowAirPuffUp");
                Log.Message("[MPCompat - Alpha Biomes] row 498: 1 camera-gated Rand methods push/pop");
            }
            var type = AccessTools.TypeByName("AlphaBiomes.Command_SetStoneType");

            buildingField = AccessTools.FieldRefAccess<Building>(type, "building");
            // SyncWorker needed as the <ProcessInput> methods require syncing of the `building` field
            MP.RegisterSyncWorker<Command>(SyncSetStoneType, type, shouldConstruct: true);
            MpCompat.RegisterLambdaMethod(type, "ProcessInput", Enumerable.Range(0, 6).ToArray());

            // Only TarSprayer:SteamSprayerTick is visual-only; CompGasProducer:CompTick (spawns real Gas_Mycotic/OcularGas)
            // and GameCondition_AcidRain:DoCellSteadyEffects (kills plants/rots items) are pure simulation.
            var rngFixMethods = new[]
            {
                "AlphaBiomes.TarSprayer:SteamSprayerTick",
                // AlphaBiomes.TarSprayer:ThrowAirPuffUp - only contained by above method
            };

            PatchingUtilities.PatchPushPopRand(rngFixMethods);

            // CompGasProducer:CompTick gates AB_AgariluxPrime GenSpawn.Spawn on local setting AB_UseAgariluxParticles;
            // force deterministic value in MP so both peers agree.
            var settingsT = AccessTools.TypeByName("AlphaBiomes.AlphaBiomes_Settings");
            agariluxParticlesField = settingsT == null ? null : AccessTools.Field(settingsT, "AB_UseAgariluxParticles");
            var gasTickM = AccessTools.DeclaredMethod("AlphaBiomes.CompGasProducer:CompTick");
            if (agariluxParticlesField != null && gasTickM != null)
                MpCompat.harmony.Patch(gasTickM, transpiler: new HarmonyMethod(typeof(AlphaBiomes), nameof(TranspileAgariluxParticles)));

            if (AccessTools.TypeByName("AlphaBiomes.CompRedAlcyioniteSolarConverter") != null)
                MpCompat.RegisterLambdaMethod("AlphaBiomes.CompRedAlcyioniteSolarConverter", "CompGetGizmosExtra", 0);
        }

        private static IEnumerable<CodeInstruction> TranspileAgariluxParticles(IEnumerable<CodeInstruction> instructions)
        {
            var helper = AccessTools.Method(typeof(AlphaBiomes), nameof(GetAgariluxParticlesDeterministic));
            foreach (var ci in instructions)
            {
                if (ci.opcode == OpCodes.Ldsfld && ci.operand as FieldInfo == agariluxParticlesField)
                {
                    ci.opcode = OpCodes.Call;
                    ci.operand = helper;
                }
                yield return ci;
            }
        }

        private static bool GetAgariluxParticlesDeterministic()
        {
            if (MP.IsInMultiplayer) return true;
            return agariluxParticlesField != null && (bool)agariluxParticlesField.GetValue(null);
        }

        private static void SyncSetStoneType(SyncWorker sync, ref Command command)
        {
            if (sync.isWriting)
                sync.Write(buildingField(command));
            else
                buildingField(command) = sync.Read<Building>();
        }
    }
}
