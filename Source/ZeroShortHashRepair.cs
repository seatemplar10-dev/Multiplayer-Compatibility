using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace Multiplayer.Compat
{
    /// <summary>
    /// Deterministically assigns shortHashes to any Defs created after Verse.ShortHashGiver.GiveAllShortHashes()
    /// (such as MinifyEverything's late Blueprint_Install_* ThingDefs, which otherwise stay at shortHash == 0,
    /// colliding in DefDatabase.GetByShortHash, SaveCompression.thingDefsByShortHash, and MP Def serialization).
    /// Runs inside a nested LongEventHandler.ExecuteWhenFinished pass (after StaticConstructorOnStartupUtility.CallAll
    /// and before MultiplayerStatic's DoubleLongEvent calls CollectDefInfos()).
    /// </summary>
    internal static class ZeroShortHashRepair
    {
        private const string Tag = "[MPCompat - ShortHashRepair] ";

        internal static void Run()
        {
            try
            {
                var takenField = AccessTools.Field(typeof(ShortHashGiver), "takenHashesPerDeftype");
                var giveHashMethod = AccessTools.Method(typeof(ShortHashGiver), "GiveShortHash",
                    new[] { typeof(Def), typeof(Type), typeof(HashSet<ushort>) });
                var takenPerType = takenField?.GetValue(null) as Dictionary<Type, HashSet<ushort>>;
                if (takenPerType == null || giveHashMethod == null)
                {
                    Log.Warning(Tag + "ShortHashGiver internals unavailable; skipped.");
                    return;
                }

                var defTypes = GenDefDatabase.AllDefTypesWithDatabases()
                    .OrderBy(t => t.FullName, StringComparer.Ordinal)
                    .ToList();

                int totalFixed = 0;
                int typesFixed = 0;
                int saturatedCount = 0;

                for (int t = 0; t < defTypes.Count; t++)
                {
                    Type defType = defTypes[t];
                    Type dbType = typeof(DefDatabase<>).MakeGenericType(defType);
                    PropertyInfo allDefsProp = dbType.GetProperty("AllDefsListForReading", BindingFlags.Public | BindingFlags.Static);
                    if (allDefsProp == null)
                        continue;

                    if (allDefsProp.GetValue(null) is not IList allDefs || allDefs.Count == 0)
                        continue;

                    List<Def> zeroDefs = null;
                    for (int i = 0; i < allDefs.Count; i++)
                    {
                        if (allDefs[i] is Def d && d.shortHash == 0 && !string.IsNullOrEmpty(d.defName))
                        {
                            zeroDefs ??= new List<Def>();
                            zeroDefs.Add(d);
                        }
                    }

                    if (zeroDefs == null || zeroDefs.Count == 0)
                        continue;

                    if (!takenPerType.TryGetValue(defType, out HashSet<ushort> taken))
                    {
                        taken = new HashSet<ushort>();
                        takenPerType[defType] = taken;
                    }

                    // Ensure every already-assigned non-zero shortHash is registered in taken before assigning new ones.
                    for (int i = 0; i < allDefs.Count; i++)
                    {
                        if (allDefs[i] is Def d && d.shortHash != 0)
                            taken.Add(d.shortHash);
                    }

                    zeroDefs.Sort((a, b) => string.CompareOrdinal(a.defName, b.defName));

                    int fixedForType = 0;
                    for (int i = 0; i < zeroDefs.Count; i++)
                    {
                        if (taken.Count >= 65534)
                        {
                            saturatedCount += zeroDefs.Count - i;
                            Log.Error($"{Tag}{defType.Name} shortHash space saturated ({taken.Count}/65534); {zeroDefs.Count - i} defs left at 0.");
                            break;
                        }
                        giveHashMethod.Invoke(null, new object[] { zeroDefs[i], defType, taken });
                        fixedForType++;
                    }

                    if (fixedForType > 0)
                    {
                        if (dbType.GetField("defsByShortHash", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) is IDictionary byHash)
                            byHash.Clear();
                        dbType.GetMethod("InitializeShortHashDictionary", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                            ?.Invoke(null, null);
                        totalFixed += fixedForType;
                        typesFixed++;
                    }
                }

                if (totalFixed > 0 || saturatedCount > 0)
                    Log.Message($"{Tag}Assigned deterministic shortHashes to {totalFixed} zero-hash def(s) across {typesFixed} def type(s) (saturated={saturatedCount}).");
            }
            catch (Exception ex)
            {
                Log.Error(Tag + "failed: " + ex);
            }
        }
    }
}
