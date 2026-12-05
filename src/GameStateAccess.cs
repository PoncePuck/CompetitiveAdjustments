// GameStateAccess.cs - write access to player body state the beta made read-only.

using HarmonyLib;
using Unity.Netcode;

/// <summary>
/// Setters for the <see cref="PlayerBody"/> state the mod changes. Declared outside any
/// namespace because the mod's files do not share one and all of them need these.
///
/// Up to B1231 these were public network variables (<c>body.Stamina.Value = x</c>). The
/// beta keeps the same variables but makes them private (<c>stamina</c>, <c>speed</c>,
/// <c>isExtendedLeft</c>, <c>isExtendedRight</c>) behind get-only properties, so reads
/// go through the property and writes go through here to the variable itself. Writing
/// the variable is what the old code did, so replication to clients is unchanged.
/// </summary>
internal static class GameStateAccess
{
    private static readonly AccessTools.FieldRef<PlayerBody, CompressedNetworkVariable<float, byte>> StaminaRef =
        AccessTools.FieldRefAccess<PlayerBody, CompressedNetworkVariable<float, byte>>("stamina");

    private static readonly AccessTools.FieldRef<PlayerBody, CompressedNetworkVariable<float, byte>> SpeedRef =
        AccessTools.FieldRefAccess<PlayerBody, CompressedNetworkVariable<float, byte>>("speed");

    private static readonly AccessTools.FieldRef<PlayerBody, NetworkVariable<bool>> IsExtendedLeftRef =
        AccessTools.FieldRefAccess<PlayerBody, NetworkVariable<bool>>("isExtendedLeft");

    private static readonly AccessTools.FieldRef<PlayerBody, NetworkVariable<bool>> IsExtendedRightRef =
        AccessTools.FieldRefAccess<PlayerBody, NetworkVariable<bool>>("isExtendedRight");

    public static void SetStamina(this PlayerBody body, float value) => StaminaRef(body).Value = value;

    public static void SetSpeed(this PlayerBody body, float value) => SpeedRef(body).Value = value;

    public static void SetIsExtendedLeft(this PlayerBody body, bool value) => IsExtendedLeftRef(body).Value = value;

    public static void SetIsExtendedRight(this PlayerBody body, bool value) => IsExtendedRightRef(body).Value = value;
}
