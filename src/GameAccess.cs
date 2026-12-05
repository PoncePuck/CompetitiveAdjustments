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
    // keeps the same variables but makes them private behind get-only properties, so
    // reads go through the property and writes go through here to the variable itself.
    // Writing the variable is what the old code did, so replication is unchanged.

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
