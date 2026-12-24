// File: PhysicsStepHook.cs
// A call right before and right after each physics simulation step, whichever way the
// game is stepping physics.
//
// "Right before" matters: it is the only moment every script has added its forces for
// the step, so a rigidbody's accumulated force and torque are complete and its motion
// through the step can be worked out. FixedUpdate itself is too early (other scripts
// have not run yet) and PhysicsManager.OnBeforeSimulate is raised from a FixedUpdate in
// that mode, so it is too early as well.
//
//   SimulationMode.FixedUpdate   The engine steps physics itself, in the player loop's
//                                PhysicsFixedUpdate. Two entries are put around it.
//   SimulationMode.Script        PhysicsManager calls Physics.Simulate from Update and
//                                raises OnBeforeSimulate / OnAfterSimulate around that
//                                call, which is exactly the bracket wanted.
//
// Both are wired while anybody listens, and each only fires in its own mode, so a
// listener gets one Before and one After per step either way. The argument is the
// length of the step in seconds.

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.LowLevel;

namespace CompetitivePuckTweaks.src
{
    internal static class PhysicsStepHook
    {
        private struct BeforeStep { }
        private struct AfterStep { }

        private static Action<float> _before;
        private static Action<float> _after;
        private static bool _hooked;

        /// <summary>
        /// Whether the calls are wired in, so a listener that was added is being called.
        /// False only when the hook could not be put in, which is logged. For a listener
        /// that has another way to do its work when nothing is going to call it.
        /// </summary>
        internal static bool Hooked => _hooked;

        internal static void Add(Action<float> before, Action<float> after)
        {
            _before += before;
            _after += after;
            if (!_hooked) Hook();
        }

        internal static void Remove(Action<float> before, Action<float> after)
        {
            _before -= before;
            _after -= after;
            if (_hooked && _before == null && _after == null) Unhook();
        }

        private static void LoopBefore()
        {
            if (Physics.simulationMode == SimulationMode.FixedUpdate) _before?.Invoke(Time.fixedDeltaTime);
        }

        private static void LoopAfter()
        {
            if (Physics.simulationMode == SimulationMode.FixedUpdate) _after?.Invoke(Time.fixedDeltaTime);
        }

        private static void ScriptBefore(float step)
        {
            if (Physics.simulationMode == SimulationMode.Script) _before?.Invoke(step);
        }

        private static void ScriptAfter(float step)
        {
            if (Physics.simulationMode == SimulationMode.Script) _after?.Invoke(step);
        }

        private static void Hook()
        {
            try
            {
                PlayerLoopSystem root = PlayerLoop.GetCurrentPlayerLoop();
                PlayerLoopSystem[] phases = root.subSystemList;
                if (phases == null) return;

                for (int i = 0; i < phases.Length; i++)
                {
                    if (phases[i].type != typeof(UnityEngine.PlayerLoop.FixedUpdate) || phases[i].subSystemList == null) continue;

                    var steps = new List<PlayerLoopSystem>(phases[i].subSystemList);
                    int physics = steps.FindIndex(x => x.type == typeof(UnityEngine.PlayerLoop.FixedUpdate.PhysicsFixedUpdate));
                    if (physics < 0) return;

                    steps.Insert(physics + 1, new PlayerLoopSystem { type = typeof(AfterStep), updateDelegate = LoopAfter });
                    steps.Insert(physics, new PlayerLoopSystem { type = typeof(BeforeStep), updateDelegate = LoopBefore });
                    phases[i].subSystemList = steps.ToArray();
                    root.subSystemList = phases;
                    PlayerLoop.SetPlayerLoop(root);

                    PhysicsManager.OnBeforeSimulate += ScriptBefore;
                    PhysicsManager.OnAfterSimulate += ScriptAfter;
                    _hooked = true;
                    return;
                }
            }
            catch (Exception e) { PluginCore.LogError("PhysicsStepHook: hook failed: " + e.Message); }
        }

        private static void Unhook()
        {
            _hooked = false;
            try
            {
                PhysicsManager.OnBeforeSimulate -= ScriptBefore;
                PhysicsManager.OnAfterSimulate -= ScriptAfter;

                PlayerLoopSystem root = PlayerLoop.GetCurrentPlayerLoop();
                PlayerLoopSystem[] phases = root.subSystemList;
                if (phases == null) return;

                for (int i = 0; i < phases.Length; i++)
                {
                    if (phases[i].type != typeof(UnityEngine.PlayerLoop.FixedUpdate) || phases[i].subSystemList == null) continue;

                    var steps = new List<PlayerLoopSystem>(phases[i].subSystemList);
                    steps.RemoveAll(x => x.type == typeof(BeforeStep) || x.type == typeof(AfterStep));
                    phases[i].subSystemList = steps.ToArray();
                }
                root.subSystemList = phases;
                PlayerLoop.SetPlayerLoop(root);
            }
            catch (Exception e) { PluginCore.LogError("PhysicsStepHook: unhook failed: " + e.Message); }
        }
    }
}
