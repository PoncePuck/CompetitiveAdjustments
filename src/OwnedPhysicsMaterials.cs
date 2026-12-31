// OwnedPhysicsMaterials.cs - destroy a collider's private material copy with the collider.

using System.Collections.Generic;
using UnityEngine;

namespace CompetitivePuckTweaks.src
{
    /// <summary>
    /// Holds the physics material copies made for the colliders on one GameObject, and
    /// destroys them when that GameObject is destroyed.
    ///
    /// Reading <c>Collider.material</c> (as opposed to <c>sharedMaterial</c>) makes Unity
    /// clone the material so the collider has one of its own to change. That clone is a
    /// separate object: it is not destroyed with the collider, and nothing else refers to
    /// it afterwards. The body patches read <c>.material</c> on several colliders of every
    /// player body, and bodies are respawned at every faceoff, so a server left a handful
    /// of orphaned materials behind per player per faceoff for as long as it ran.
    ///
    /// The copies are kept exactly as they were, one per collider, so nothing about the
    /// physics changes. This only gives them an owner. The holder sits on the collider's
    /// own GameObject rather than on the player body, so a copy can never be destroyed
    /// while the collider that uses it is still alive.
    /// </summary>
    public sealed class OwnedPhysicsMaterials : MonoBehaviour
    {
        private readonly List<PhysicsMaterial> _materials = new List<PhysicsMaterial>();

        /// <summary>
        /// <c>collider.material</c>, with the copy remembered for cleanup. Null for a null
        /// collider, so a caller that dereferences the result fails as it did before.
        /// </summary>
        public static PhysicsMaterial Of(Collider collider)
        {
            if (collider == null) return null;

            PhysicsMaterial material = collider.material;
            if (material == null) return null;

            var holder = collider.GetComponent<OwnedPhysicsMaterials>();
            if (holder == null) holder = collider.gameObject.AddComponent<OwnedPhysicsMaterials>();
            if (!holder._materials.Contains(material)) holder._materials.Add(material);

            return material;
        }

        private void OnDestroy()
        {
            for (int i = 0; i < _materials.Count; i++)
                if (_materials[i] != null) Destroy(_materials[i]);
            _materials.Clear();
        }
    }
}
