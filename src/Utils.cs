using System;
using Unity.Collections;
using UnityEngine;

namespace CompetitivePuckTweaks.src {
    public class UtilObj {

        public void LoadListeners() {
            PluginCore.Log("Loading ModificationEvent...");
            Physics.ContactModifyEvent += this.ModificationEvent;
            // Slash multiplies the mass scales this handler assigns, so it has to run after it.
            Slash.MoveToEndOfContactChain();
            PluginCore.Log("ModificationEvent loaded");
        }

        public void UnloadListeners() {
            Physics.ContactModifyEvent -= this.ModificationEvent;
            PluginCore.Log("ModificationEvent unloaded");
        }

        public void ModificationEvent(PhysicsScene scene, NativeArray<ModifiableContactPair> pairs) {
            try {
                var puckIds = PluginCore.PuckIDs;
                var stickMeshes = PluginCore.StickMeshes;
                float stickOnPuck = PluginCore.config.StickOnPuckInverseMass;

                // Length, not Count(). NativeArray has no Count of its own, so that was
                // LINQ's: it boxes the array and walks every element, and it sat in the loop
                // condition, so a batch of n pairs cost n allocations and n*n steps before
                // any pair was looked at. Every pair with a modifiable collider is in here.
                // The two collider IDs are read once per pair for a similar reason: each
                // read is a call into the engine.
                int pairCount = pairs.Length;
                for (int j = 0; j < pairCount; j++) {
                    ModifiableContactPair pair = pairs[j];

                    EntityId colId = pair.colliderEntityId;
                    EntityId otherColId = pair.otherColliderEntityId;

                    bool colIsPuck = puckIds.Contains(colId);
                    bool otherColIsPuck = puckIds.Contains(otherColId);
                    bool colIsStick = stickMeshes.TryGetValue(colId, out Stick stick);
                    bool otherColIsStick = stickMeshes.TryGetValue(otherColId, out Stick otherStick);

                    if ((colIsPuck && otherColIsStick) || (colIsStick && otherColIsPuck)) {
                        ModifiableMassProperties newMass = pair.massProperties;

                        if (colIsStick) {
                            newMass.inverseMassScale = stickOnPuck;
                            newMass.inverseInertiaScale = stickOnPuck;

                        }
                        if (otherColIsStick) {
                            newMass.otherInverseMassScale = stickOnPuck;
                            newMass.otherInverseInertiaScale = stickOnPuck;
                        }
                        pair.massProperties = newMass;
                    }
                    else if (colIsStick && otherColIsStick) {
                        int contactCount = pair.contactCount;
                        for (int i = 0; i < contactCount; i++) {
                            ModifiableMassProperties newMass = pair.massProperties;

                            float colZ = stick.transform.InverseTransformPoint(pair.GetPoint(i)).z;
                            float otherColZ = otherStick.transform.InverseTransformPoint(pair.GetPoint(i)).z;

                            if (colZ < 0f && otherColZ < 0f)
                                continue;

                            float stickMass = Mathf.Clamp((Mathf.Clamp(colZ, -1f, 0.5f) + 1f) * 1.25f, 0.001f, 1.7f);
                            float otherStickMass = Mathf.Clamp((Mathf.Clamp(otherColZ, -1f, 0.5f) + 1f) * 1.25f, 0.001f, 1.7f);

                            float newScale = stickMass;
                            float otherNewScale = otherStickMass;

                            newMass.inverseInertiaScale = newScale;
                            newMass.inverseMassScale = newScale;
                            newMass.otherInverseInertiaScale = otherNewScale;
                            newMass.otherInverseMassScale = otherNewScale;

                            pair.massProperties = newMass;
                        }
                    }
                        
                }
            }
            catch (Exception e) { PluginCore.Log($"Exception in modification event: {e.Message}"); }
        }
    }
}
