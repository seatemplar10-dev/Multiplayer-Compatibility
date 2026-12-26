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

                // AlphaSkills 1.7+ fixed the AmbiguousMatchException upstream by passing explicit parameter types.
                // Test TargetMethods() directly before installing the override so we don't alter upstream's 3-arg selection unnecessarily.
                try
                {
                    if (targetMethods.Invoke(null, null) is IEnumerable<MethodBase> probe)
                    {
                        foreach (var _ in probe) { }
                        Log.Message(Tag + "TargetMethods resolved cleanly upstream (fixed in this AlphaSkills build), shim skipped.");
                        return;
                    }
                }
                catch (AmbiguousMatchException) { }
                catch (TargetInvocationException tie) when (tie.InnerException is AmbiguousMatchException) { }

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
                var workers = new List<Type> { typeof(RitualOutcomeEffectWorker_FromQuality) };
                workers.AddRange(typeof(RitualOutcomeEffectWorker_FromQuality).AllSubclasses());

                foreach (var worker in workers)
                {
                    // Pick the highest-arity matching Apply overload per worker type so wrappers like
                    // VFE Empire's 3-arg Apply -> 4-arg Apply do not trigger AlphaSkills twice.
                    MethodInfo best = null;
                    int bestArity = -1;
                    foreach (var method in AccessTools.GetDeclaredMethods(worker))
                    {
                        if (method.Name != "Apply" || method.IsAbstract || method.ContainsGenericParameters)
                            continue;
                        var ps = method.GetParameters();
                        if (ps.Length >= Apply3Args.Length
                            && ps[0].ParameterType == Apply3Args[0]
                            && ps[1].ParameterType == Apply3Args[1]
                            && ps[2].ParameterType == Apply3Args[2]
                            && ps[1].Name == "totalPresence"
                            && ps.Length > bestArity)
                        {
                            best = method;
                            bestArity = ps.Length;
                        }
                    }
                    if (best != null)
                        list.Add(best);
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
