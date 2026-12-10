using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>
    /// AlphaSkills compatibility shim for 10 Dec 2026+ VFE - Empire:
    /// VFE - Empire added a 4-parameter Apply(...) overload on RitualOutcomeEffectWorker_ArtExhibit,
    /// causing AlphaSkills_RitualOutcomeEffectWorker_FromQuality_Apply_Patches.TargetMethods()
    /// (which calls AccessTools.DeclaredMethod(subclass, "Apply") without parameter types) to throw
    /// AmbiguousMatchException in AlphaSkills' static constructor.
    /// </summary>
    [MpCompatFor("sarg.alphaskills")]
    public class AlphaSkillsApplyTargets
    {
        private const string Tag = "[MPCompat - AlphaSkills] ";
        private static readonly Type[] Apply3Args =
        {
            typeof(float),
            typeof(Dictionary<Pawn, int>),
            typeof(LordJob_Ritual)
        };

        public AlphaSkillsApplyTargets(ModContentPack mod)
        {
            try
            {
                var patchType = AccessTools.TypeByName("AlphaSkills.AlphaSkills_RitualOutcomeEffectWorker_FromQuality_Apply_Patches");
                var targetMethods = patchType == null ? null : AccessTools.DeclaredMethod(patchType, "TargetMethods", Type.EmptyTypes);
                if (targetMethods == null)
                {
                    Log.Warning(Tag + "TargetMethods not found, shim skipped.");
                    return;
                }

                MpCompat.harmony.Patch(
                    targetMethods,
                    prefix: new HarmonyMethod(typeof(AlphaSkillsApplyTargets), nameof(PreTargetMethods)) { priority = Priority.First });
                Log.Message(Tag + "Installed disambiguating TargetMethods shim for RitualOutcomeEffectWorker_FromQuality.Apply.");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "Shim init failed: " + ex);
            }
        }

        private static bool PreTargetMethods(ref IEnumerable<MethodBase> __result)
        {
            try
            {
                var list = new List<MethodBase>();
                var baseApply = AccessTools.DeclaredMethod(typeof(RitualOutcomeEffectWorker_FromQuality), "Apply", Apply3Args)
                    ?? AccessTools.DeclaredMethod(typeof(RitualOutcomeEffectWorker_FromQuality), "Apply");
                if (baseApply != null)
                    list.Add(baseApply);

                foreach (var subclass in typeof(RitualOutcomeEffectWorker_FromQuality).AllSubclasses())
                {
                    MethodInfo method = null;
                    try
                    {
                        method = AccessTools.DeclaredMethod(subclass, "Apply", Apply3Args);
                    }
                    catch
                    {
                        method = null;
                    }
                    if (method != null && !method.IsAbstract)
                        list.Add(method);
                }

                __result = list;
                return false;
            }
            catch (Exception ex)
            {
                Log.Warning(Tag + "PreTargetMethods fallback to original: " + ex.Message);
                return true;
            }
        }
    }
}
