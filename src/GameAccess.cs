// GameAccess.cs - the parts of the game the beta stopped exposing.
//
// The beta keeps the same objects the mod has always worked with but closes the doors
// to them: manager singletons have no public Instance, player body state is get-only,
// and the dash, twist, slip and fall methods are private. Everything here reaches the
// same thing the pre-beta code reached, through an accessor built once at start-up, so
// nothing below costs a reflection lookup when it is called.
//
// Declared outside any namespace because the mod's files do not share one.

using System;
using System.Collections.Generic;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// The live instance of a <c>MonoBehaviourSingleton&lt;T&gt;</c> manager, or null before it
/// exists. The beta keeps it in a private static field of the generic base class; the game
/// itself hands managers around by reference and never asks for one by type.
/// </summary>
internal static class MonoSingleton<T> where T : MonoBehaviour
{
    private static readonly AccessTools.FieldRef<T> InstanceRef =
        AccessTools.StaticFieldRefAccess<T>(AccessTools.Field(typeof(MonoBehaviourSingleton<T>), "instance"));

    public static T Instance => InstanceRef();
}

/// <summary>Same as <see cref="MonoSingleton{T}"/> for a <c>NetworkBehaviourSingleton&lt;T&gt;</c>.</summary>
internal static class NetSingleton<T> where T : NetworkBehaviour
{
    private static readonly AccessTools.FieldRef<T> InstanceRef =
        AccessTools.StaticFieldRefAccess<T>(AccessTools.Field(typeof(NetworkBehaviourSingleton<T>), "instance"));

    public static T Instance => InstanceRef();
}

internal static class GameAccess
{
    // ── player body state ────────────────────────────────────────────────────────────
    // Up to B1231 these were public network variables (body.Stamina.Value = x). The beta
    // made them private behind get-only properties, so reads go through the property and
    // writes go through here.
    //
    // Stamina and speed have had two shapes in the beta. At first they stayed network
    // variables (CompressedNetworkVariable<float, byte>) and a write went to the variable.
    // A later build made them plain floats that the server sends to the owner itself, one
    // byte each, from PlayerBody.Server_SendOwnerState; a write goes through the game's
    // private SetStamina / SetSpeed, which also raise the change events the HUD listens to.
    // Which shape this build has is read once from the field's type, so the same mod DLL
    // runs on both.

    private static readonly bool OwnerStateIsPlainFloat =
        AccessTools.Field(typeof(PlayerBody), "stamina")?.FieldType == typeof(float);

    private static readonly AccessTools.FieldRef<PlayerBody, CompressedNetworkVariable<float, byte>> StaminaRef =
        OwnerStateIsPlainFloat ? null : AccessTools.FieldRefAccess<PlayerBody, CompressedNetworkVariable<float, byte>>("stamina");

    private static readonly AccessTools.FieldRef<PlayerBody, CompressedNetworkVariable<float, byte>> SpeedRef =
        OwnerStateIsPlainFloat ? null : AccessTools.FieldRefAccess<PlayerBody, CompressedNetworkVariable<float, byte>>("speed");

    private static readonly Action<PlayerBody, float> SetStaminaFloat = OwnerStateIsPlainFloat
        ? AccessTools.MethodDelegate<Action<PlayerBody, float>>(
            AccessTools.Method(typeof(PlayerBody), "SetStamina", new[] { typeof(float) }))
        : null;

    private static readonly Action<PlayerBody, float> SetSpeedFloat = OwnerStateIsPlainFloat
        ? AccessTools.MethodDelegate<Action<PlayerBody, float>>(
            AccessTools.Method(typeof(PlayerBody), "SetSpeed", new[] { typeof(float) }))
        : null;

    private static readonly AccessTools.FieldRef<PlayerBody, NetworkVariable<bool>> IsExtendedLeftRef =
        AccessTools.FieldRefAccess<PlayerBody, NetworkVariable<bool>>("isExtendedLeft");

    private static readonly AccessTools.FieldRef<PlayerBody, NetworkVariable<bool>> IsExtendedRightRef =
        AccessTools.FieldRefAccess<PlayerBody, NetworkVariable<bool>>("isExtendedRight");

    /// <summary>
    /// Writes stamina the way B1231 stored it; see <see cref="StaminaRounding"/>.
    /// </summary>
    public static void SetStamina(this PlayerBody body, float value)
    {
        if (OwnerStateIsPlainFloat)
        {
            if (!StaminaRounding.Enabled)
            {
                SetStaminaFloat(body, value);
                return;
            }

            byte byteBefore = StaminaRounding.ByteOf(body.Stamina);
            SetStaminaFloat(body, value);
            body.RoundStaminaIfByteChanged(byteBefore);
            return;
        }

        CompressedNetworkVariable<float, byte> stamina = StaminaRef(body);
        if (!StaminaRounding.Enabled)
        {
            stamina.Value = value;
            return;
        }

        byte before = StaminaRounding.ByteOf(stamina);
        stamina.Value = value;
        StaminaRounding.RoundIfByteChanged(stamina, before);
    }

    /// <summary>The 0..255 step the body's stamina currently replicates as.</summary>
    public static byte StaminaByte(this PlayerBody body) =>
        OwnerStateIsPlainFloat ? StaminaRounding.ByteOf(body.Stamina) : StaminaRounding.ByteOf(StaminaRef(body));

    /// <summary>
    /// Rounds the body's stamina down to its replicated step if that step is no longer
    /// <paramref name="byteBefore"/>: what B1231 did after any write that moved it.
    /// </summary>
    public static void RoundStaminaIfByteChanged(this PlayerBody body, byte byteBefore)
    {
        if (!OwnerStateIsPlainFloat)
        {
            StaminaRounding.RoundIfByteChanged(StaminaRef(body), byteBefore);
            return;
        }

        if (StaminaRounding.TryRound(body.Stamina, byteBefore, out float rounded))
            SetStaminaFloat(body, rounded);
    }

    public static void SetSpeed(this PlayerBody body, float value)
    {
        if (OwnerStateIsPlainFloat) SetSpeedFloat(body, value);
        else SpeedRef(body).Value = value;
    }

    public static void SetIsExtendedLeft(this PlayerBody body, bool value) => IsExtendedLeftRef(body).Value = value;

    public static void SetIsExtendedRight(this PlayerBody body, bool value) => IsExtendedRightRef(body).Value = value;

    // ── player body actions ──────────────────────────────────────────────────────────
    // DashLeft/DashRight and TwistLeft/TwistRight are one private method each in the
    // beta, taking a direction: -1 is left, +1 is right (PlayerBody.OnPlayerDashLeftInput
    // calls Dash(-1f)). OnSlip and OnFall are the private Slip and Fall.

    /// <summary>The direction the beta's <c>Dash</c> and <c>Twist</c> take for "left".</summary>
    public const float Left = -1f;

    /// <summary>The direction the beta's <c>Dash</c> and <c>Twist</c> take for "right".</summary>
    public const float Right = 1f;

    private static readonly Action<PlayerBody, float> DashCall =
        AccessTools.MethodDelegate<Action<PlayerBody, float>>(AccessTools.Method(typeof(PlayerBody), "Dash", new[] { typeof(float) }));

    private static readonly Action<PlayerBody, float> TwistCall =
        AccessTools.MethodDelegate<Action<PlayerBody, float>>(AccessTools.Method(typeof(PlayerBody), "Twist", new[] { typeof(float) }));

    private static readonly Action<PlayerBody> SlipCall =
        AccessTools.MethodDelegate<Action<PlayerBody>>(AccessTools.Method(typeof(PlayerBody), "Slip", Type.EmptyTypes));

    private static readonly Action<PlayerBody> FallCall =
        AccessTools.MethodDelegate<Action<PlayerBody>>(AccessTools.Method(typeof(PlayerBody), "Fall", Type.EmptyTypes));

    public static void DashLeft(this PlayerBody body) => DashCall(body, Left);

    public static void DashRight(this PlayerBody body) => DashCall(body, Right);

    public static void TwistLeft(this PlayerBody body) => TwistCall(body, Left);

    public static void TwistRight(this PlayerBody body) => TwistCall(body, Right);

    public static void OnSlip(this PlayerBody body) => SlipCall(body);

    public static void OnFall(this PlayerBody body) => FallCall(body);

    // ── movement ─────────────────────────────────────────────────────────────────────

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Movement, PlayerBody> BodyByMovement =
        new System.Runtime.CompilerServices.ConditionalWeakTable<Movement, PlayerBody>();

    /// <summary>
    /// The body a <c>Movement</c> drives. Up to B1231 Movement kept it in a public
    /// <c>PlayerBody</c> field; the beta dropped the field, but the two are still the same
    /// GameObject (Movement requires a PlayerBody component). Looked up once per Movement,
    /// because the callers run every physics tick.
    /// </summary>
    public static PlayerBody GetPlayerBody(this Movement movement)
    {
        if (!BodyByMovement.TryGetValue(movement, out PlayerBody body))
        {
            body = movement.GetComponent<PlayerBody>();
            BodyByMovement.Add(movement, body);
        }
        return body;
    }

    // ── UI views ─────────────────────────────────────────────────────────────────────

    private static class ViewOf<T> where T : UIView
    {
        public static T Cached;
    }

    /// <summary>
    /// One of the game's UI views (UIChat, UIMainMenu, UIPauseMenu...). Up to B1231 UIManager
    /// had a public field per view (<c>ui.Chat</c>, <c>ui.MainMenu</c>); the beta only keeps
    /// them in a private list, built in UIManager.Awake from the UIView components on its own
    /// GameObject, so that is where this finds them.
    /// </summary>
    public static T GetView<T>(this UIManager ui) where T : UIView
    {
        if (ui == null) return null;
        T view = ViewOf<T>.Cached;
        if (view == null) view = ViewOf<T>.Cached = ui.GetComponent<T>();
        return view;
    }

    // ── players ──────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Players whose character is on the ice, replay players excluded: what
    /// <c>PlayerManager.GetSpawnedPlayers()</c> returned before the player lists moved to
    /// the static <c>PlayerRegistry</c>. A new list each call, as that was, because callers
    /// walk it while a nested call asks again.
    /// </summary>
    public static List<Player> GetSpawnedPlayers()
    {
        IReadOnlyList<Player> players = PlayerRegistry.GetPlayers();
        var spawned = new List<Player>(players.Count);
        for (int i = 0; i < players.Count; i++)
        {
            Player player = players[i];
            if (player != null && player.IsCharacterSpawned) spawned.Add(player);
        }
        return spawned;
    }
}

/// <summary>
/// The B1231 stamina arithmetic, which the beta changed and every stamina value in the
/// mod's config was tuned on.
///
/// Stamina replicates as one byte (255 steps), and the server keeps a float beside it.
/// Up to B1231 the variable overwrote that float with the byte's value whenever the byte
/// changed, so every write that moved the byte also threw away the fraction of a step
/// below it. A drain therefore always cost a whole number of steps, rounded UP: the stock
/// sprint drain is 1.82 steps a tick at 100 Hz and cost 2, and a small drain of 0.2 steps
/// cost 1. The beta's variable keeps the float exact, which makes sprint last about 10%
/// longer at stock values and small continuous drains (the skating costs, which are
/// applied a few thousandths at a time) last close to twice as long.
///
/// With <c>CompTweaks.LegacyStaminaRounding</c> on the mod puts the old behaviour back on
/// the server: after any stamina write that moves the byte, the float is set to the byte's
/// value. The mod's own writes do it in <c>SetStamina</c>; the game's writes (sprint drain
/// and regeneration, jump, twist, dash) are covered by the patch in StaminaPatch.cs.
/// Clients only ever see the byte, so nothing changes for them.
///
/// The same rounding slowed recovery in B1231: a gain that crosses a step loses whatever
/// it had above that step, so each step takes a whole number of ticks. At the stock rate
/// that is 2% (10.2 s for a full bar instead of 10), at other regeneration rates and tick
/// rates it can be a quarter or more. <c>CompTweaks.LegacyStaminaRecoveryRounding</c>
/// decides whether that half is kept: on, a write that raises the byte is rounded like
/// any other (B1231 exactly); off, only writes that lower the byte are rounded, so drains
/// cost what they did in B1231 and recovery runs at the exact configured rate.
/// </summary>
internal static class StaminaRounding
{
    // The variable's own private setter for the float, so its change event still fires.
    // Only exists, and is only needed, on builds where stamina is still a network variable;
    // where it is a plain float the rounded value is written through PlayerBody.SetStamina.
    private static readonly Action<CompressedNetworkVariable<float, byte>, float> SetRaw;

    private static readonly bool Available;

    static StaminaRounding()
    {
        try
        {
            if (AccessTools.Field(typeof(PlayerBody), "stamina")?.FieldType == typeof(float))
            {
                Available = AccessTools.Method(typeof(PlayerBody), "SetStamina", new[] { typeof(float) }) != null;
                if (!Available) throw new MissingMethodException("PlayerBody.SetStamina(float)");
                return;
            }

            SetRaw = AccessTools.MethodDelegate<Action<CompressedNetworkVariable<float, byte>, float>>(
                AccessTools.Method(typeof(CompressedNetworkVariable<float, byte>), "SetRawValue"));
            Available = SetRaw != null;
        }
        catch (Exception e)
        {
            Debug.LogWarning("[COMPADJUST] Legacy stamina rounding is unavailable on this build, stamina keeps the "
                             + "game's own precision: " + e.Message);
        }
    }

    /// <summary>
    /// Read from the section itself rather than through CompTweaksEffective, so the switch
    /// is honoured whether or not the CompTweaks section as a whole is enabled.
    /// </summary>
    public static bool Enabled
    {
        get
        {
            if (!Available) return false;
            var config = CompetitiveAdjustments.ConfigManager.Config;
            return config != null && config.CompTweaks != null && config.CompTweaks.LegacyStaminaRounding;
        }
    }

    /// <summary>Whether a write that raises the byte is rounded too. Only read while Enabled.</summary>
    private static bool RoundRecovery
    {
        get
        {
            var config = CompetitiveAdjustments.ConfigManager.Config;
            return config == null || config.CompTweaks == null || config.CompTweaks.LegacyStaminaRecoveryRounding;
        }
    }

    public static byte ByteOf(CompressedNetworkVariable<float, byte> stamina) => ((NetworkVariable<byte>)stamina).Value;

    /// <summary>
    /// The step a plain-float stamina goes on the wire as. Same arithmetic as the game's
    /// NetworkUtils.CompressFloatToUnsignedByte(value, 0, 1), which is also what the
    /// network variable used before it: clamp to 0..1, times 255, truncated.
    /// </summary>
    public static byte ByteOf(float stamina) => (byte)(Mathf.Clamp01(stamina) * 255f);

    public static void RoundIfByteChanged(CompressedNetworkVariable<float, byte> stamina, byte byteBefore)
    {
        byte now = ByteOf(stamina);
        if (now == byteBefore || SetRaw == null) return;
        if (now > byteBefore && !RoundRecovery) return;
        SetRaw(stamina, now / 255f);
    }

    /// <summary>
    /// The plain-float form of <see cref="RoundIfByteChanged"/>: false when nothing is to be
    /// rounded, otherwise the value to store.
    ///
    /// The network variable kept the byte beside the float, so after rounding the byte was
    /// still the step that was rounded to. A plain float has no byte beside it; the step is
    /// worked out from the float again on the next write, and step / 255 does not always
    /// truncate back to the same step in single precision. The value is therefore nudged up
    /// by the smallest amount that makes it read back as its own step, so the next write
    /// compares against the same "before" step the variable would have held.
    /// </summary>
    public static bool TryRound(float stamina, byte byteBefore, out float rounded)
    {
        rounded = stamina;
        byte now = ByteOf(stamina);
        if (now == byteBefore) return false;
        if (now > byteBefore && !RoundRecovery) return false;

        rounded = now / 255f;
        for (int i = 0; i < 4 && ByteOf(rounded) < now; i++)
            rounded = BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(rounded) + 1);
        return true;
    }
}

/// <summary>
/// Lets one of the mod's own panels take the game's "a UI has the input" state while it is
/// open: cursor shown, skater input and mouse look blocked.
///
/// Up to B1231 a panel wrote <c>UIState.IsMouseRequired</c> itself. The beta's UIManager
/// rebuilds the whole <c>UIState</c> from its own views every frame, and the mod's panels are
/// not among them, so a value written from outside lasts one frame. The hold is applied to
/// every write of <c>GlobalStateManager.UIState</c> instead (the setter prefix in
/// DashFall.ChatSuppress.cs), which leaves the game's own computation alone and adds to it.
/// </summary>
internal static class UiInputHold
{
    private static readonly HashSet<object> Owners = new HashSet<object>();

    private static readonly Action<UIManager> RefreshUIState =
        AccessTools.MethodDelegate<Action<UIManager>>(AccessTools.Method(typeof(UIManager), "RefreshUIState", Type.EmptyTypes));

    /// <summary>True while any panel holds the input.</summary>
    public static bool Active => Owners.Count > 0;

    public static void Acquire(object owner)
    {
        if (Owners.Add(owner)) Recompute();
    }

    /// <summary>
    /// Returns true when the game recomputed its UI state, which also has it set the cursor
    /// (ApplicationManager.SetMouseVisibility), so the caller should not restore one itself.
    /// </summary>
    public static bool Release(object owner)
    {
        return Owners.Remove(owner) && Recompute();
    }

    /// <summary>What the setter prefix adds to a state the game is about to store.</summary>
    public static UIState Apply(UIState state) =>
        Active ? state with { IsMouseRequired = true, IsGameInputBlocked = true } : state;

    // Has the game work its state out again now instead of on its next frame, so opening or
    // closing a panel takes effect at once. The write passes through the setter prefix.
    private static bool Recompute()
    {
        UIManager ui = MonoSingleton<UIManager>.Instance;
        if (ui == null) return false;
        RefreshUIState(ui);
        return true;
    }
}

/// <summary>
/// Named events shared between mods (the ruleset's dive notice, the arena sync).
///
/// Up to B1231 these went through <c>EventManager.TriggerEvent(name, dictionary)</c>, which
/// any mod could listen to by name. The beta's events are keyed by message TYPE instead,
/// and two mods share no type of their own, so the name and payload travel together on
/// one channel made only of framework types:
/// <c>KeyValuePair&lt;string, Dictionary&lt;string, object&gt;&gt;</c>, the key being the event name.
///
/// This is the same helper, with the same three methods and the same channel, as
/// <c>Codebase.ModEvents</c> in the Ruleset mods' beta branch, which is what makes the two
/// sides meet: Ruleset and Stats listen for <c>oomtm450_ruleset</c> and
/// <c>Event_CompetitiveAdjustments_OnArenaSync</c> through it. Keep the two in step.
/// </summary>
internal static class ModEvents
{
    // The listeners this assembly registered, each with the wrapper that is actually
    // subscribed to the game's EventManager, so it can be unsubscribed again.
    private static readonly Dictionary<(string EventName, Action<Dictionary<string, object>> Listener), Action<KeyValuePair<string, Dictionary<string, object>>>> Wrappers =
        new Dictionary<(string, Action<Dictionary<string, object>>), Action<KeyValuePair<string, Dictionary<string, object>>>>();

    private static readonly object Locker = new object();

    /// <summary>Calls <paramref name="listener"/> whenever the named event is triggered, by any mod.</summary>
    public static void AddEventListener(string eventName, Action<Dictionary<string, object>> listener)
    {
        Action<KeyValuePair<string, Dictionary<string, object>>> wrapper;
        lock (Locker)
        {
            if (Wrappers.ContainsKey((eventName, listener))) return;

            wrapper = namedEvent =>
            {
                if (namedEvent.Key == eventName) listener(namedEvent.Value);
            };
            Wrappers.Add((eventName, listener), wrapper);
        }

        EventManager.Subscribe(wrapper);
    }

    /// <summary>Removes a listener added with <see cref="AddEventListener"/>.</summary>
    public static void RemoveEventListener(string eventName, Action<Dictionary<string, object>> listener)
    {
        Action<KeyValuePair<string, Dictionary<string, object>>> wrapper;
        lock (Locker)
        {
            if (!Wrappers.TryGetValue((eventName, listener), out wrapper)) return;
            Wrappers.Remove((eventName, listener));
        }

        EventManager.Unsubscribe(wrapper);
    }

    /// <summary>Triggers a named event. A null message is sent as an empty dictionary.</summary>
    public static void TriggerEvent(string eventName, Dictionary<string, object> message = null) =>
        EventManager.Trigger(new KeyValuePair<string, Dictionary<string, object>>(eventName, message ?? new Dictionary<string, object>()));
}
