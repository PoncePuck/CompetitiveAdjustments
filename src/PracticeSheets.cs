// File: PracticeSheets.cs
// Where the ice is under a point, for code that measures height from world Y = 0.
//
// MaxPractice builds extra practice sheets during warmup as copies of the arena's rink.
// Its default layout stacks them 40 m below and above the arena (X and Z never change,
// so positions stay inside the game's network range), which puts a sheet's ice at
// y = -40 or y = +40 instead of y = 0. Any height in this mod that is read straight off
// world Y is then wrong by the whole offset on a sheet: a puck on the upper sheet is
// 40 m "high" sitting on the ice, and on the lower one it can never be high at all.
//
// MaxPractice already answers the question for its own fix of the game's one world-Y
// clamp (StickFloorPatch, on StickPositioner): RinkSheets.SheetFloorAt(position) is the
// Y offset of the sheet a position is on, on the server and on clients alike. It is 0
// on the arena's rink and whenever no sheet is up, so a height measured from it is the
// same float as before everywhere but on a sheet.
//
// Read by reflection, so this mod neither needs MaxPractice to build nor to run: without
// it, or if a later MaxPractice renames the method, the floor is 0 everywhere, which is
// what the code did before this file existed.

using System;
using System.Reflection;
using UnityEngine;

namespace CompetitiveAdjustments
{
    internal static class PracticeSheets
    {
        private const string AssemblyName = "MaxPractice";
        private const string TypeName = "MaxPractice.RinkSheets";
        private const string MethodName = "SheetFloorAt";

        // A mod can be loaded after this one, or enabled later from the game's mod list,
        // so a miss is looked up again, but not on every call: the lookup walks every
        // loaded assembly.
        private const float RetrySeconds = 10f;

        private static Func<Vector3, float> _floorAt;
        private static float _nextLookup;
        private static bool _reportedMissingMethod;
        private static bool _reportedFailure;

        /// <summary>
        /// World Y of the floor of the rink <paramref name="position"/> is on: the offset of
        /// the MaxPractice practice sheet there, 0 on the arena's own rink, and 0 whenever
        /// MaxPractice is not installed or has no sheet up.
        /// </summary>
        internal static float FloorAt(Vector3 position)
        {
            if (_floorAt == null)
            {
                float now = Time.realtimeSinceStartup;
                if (now < _nextLookup) return 0f;
                _nextLookup = now + RetrySeconds;
                if (!TryResolve()) return 0f;
            }

            try
            {
                float floor = _floorAt(position);
                return float.IsNaN(floor) || float.IsInfinity(floor) ? 0f : floor;
            }
            catch (Exception e)
            {
                if (!_reportedFailure)
                {
                    _reportedFailure = true;
                    ConfigManager.LogWarning($"PracticeSheets: {TypeName}.{MethodName} threw ({e.Message}); "
                                             + "measuring that height from world zero instead.");
                }
                return 0f;
            }
        }

        private static bool TryResolve()
        {
            try
            {
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (!string.Equals(assembly.GetName().Name, AssemblyName, StringComparison.Ordinal)) continue;

                    Type type = assembly.GetType(TypeName, false);
                    MethodInfo method = type?.GetMethod(MethodName,
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                        null, new[] { typeof(Vector3) }, null);

                    if (method == null || method.ReturnType != typeof(float))
                    {
                        if (!_reportedMissingMethod)
                        {
                            _reportedMissingMethod = true;
                            ConfigManager.LogWarning($"PracticeSheets: {AssemblyName} is loaded but has no "
                                                     + $"float {TypeName}.{MethodName}(Vector3); heights on its "
                                                     + "practice sheets are measured from world zero.");
                        }
                        continue;
                    }

                    _floorAt = (Func<Vector3, float>)Delegate.CreateDelegate(typeof(Func<Vector3, float>), method);
                    ConfigManager.Log($"PracticeSheets: {AssemblyName} found; heights on its practice sheets "
                                      + "are measured from the sheet's own ice.");
                    return true;
                }
            }
            catch (Exception e)
            {
                if (!_reportedFailure)
                {
                    _reportedFailure = true;
                    ConfigManager.LogWarning($"PracticeSheets: looking for {AssemblyName} failed: {e.Message}");
                }
            }

            return false;
        }
    }
}
