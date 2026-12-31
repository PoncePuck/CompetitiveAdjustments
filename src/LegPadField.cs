// LegPadField.cs - a private PlayerLegPad field, without reflection on every access.

using System;
using HarmonyLib;
using UnityEngine;

namespace DashFallMod
{
    /// <summary>
    /// One private instance field of <see cref="PlayerLegPad"/>, read and written through a
    /// cached ref accessor.
    ///
    /// GoalieDashExtend and Stances steer the pads by writing the game's own private
    /// localPosition / localRotation and by clearing its two tweens. They did it with
    /// FieldInfo.GetValue and SetValue, from PlayerBody.FixedUpdate for every goalie and
    /// from PlayerLegPad.Update for every controlled pad on every rendered frame. Each of
    /// those calls goes through reflection, and each one that carries a Vector3 or a
    /// Quaternion boxes it, which is garbage on the two hottest paths the pads have.
    ///
    /// The call shape is deliberately the FieldInfo one (GetValue, SetValue, and null when
    /// the field is not there), so the code that uses it reads exactly as it did and still
    /// degrades the same way if a game update renames a field.
    /// </summary>
    internal sealed class LegPadField<T>
    {
        private readonly AccessTools.FieldRef<PlayerLegPad, T> _field;

        private LegPadField(AccessTools.FieldRef<PlayerLegPad, T> field) { _field = field; }

        /// <summary>
        /// Null when PlayerLegPad has no such field, or it is not a <typeparamref name="T"/>.
        /// Said once, here, rather than left to surface as a feature that does nothing.
        /// </summary>
        internal static LegPadField<T> Find(string name)
        {
            try
            {
                return new LegPadField<T>(AccessTools.FieldRefAccess<PlayerLegPad, T>(name));
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[COMPADJUST] PlayerLegPad.{name} is not available as {typeof(T).Name} " +
                                 $"({e.GetType().Name}: {e.Message}). The goalie pad features that use it are off.");
                return null;
            }
        }

        internal T GetValue(PlayerLegPad pad) => _field(pad);

        internal void SetValue(PlayerLegPad pad, T value) => _field(pad) = value;
    }
}
