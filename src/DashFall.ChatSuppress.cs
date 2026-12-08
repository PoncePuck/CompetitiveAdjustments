// DashFall.ChatSuppress.cs - keeps the game's chat from opening on top of the config panel.

using HarmonyLib;

namespace DashFallMod.Client
{
    /// <summary>
    /// Blocks the two chat-open actions while the F4 config panel is up.
    ///
    /// The panel already suppresses ordinary gameplay input through UiInputHold, which is what
    /// PlayerInput checks, and that covers the quick chats. All Chat and Team Chat do not look
    /// at that state: UINavigator subscribes to those two InputActions itself and gates them
    /// only on the UI phase, the open screen and its own list of UIViews. This panel is not a
    /// UIView, so it contributes nothing to that check and chat opened straight over it, leaving
    /// two focused text fields on screen competing for the same keystrokes.
    ///
    /// Patching the handler rather than disabling the InputActions is deliberate. Disabling an
    /// action means owning the job of re-enabling it, and any path that closes the panel without
    /// running our restore (a scene change, an exception, the mod being toggled off mid-session)
    /// would leave the player with chat permanently dead and no way to tell why.
    ///
    /// Up to B1231 the two handlers were UIManager.OnAllChatActionPerformed and
    /// OnTeamChatActionPerformed. In the beta both live on UINavigator and call this one method.
    /// </summary>
    [HarmonyPatch(typeof(UINavigator), "RequestChatInput")]
    public static class ChatSuppressWhilePanelOpen
    {
        [HarmonyPrefix]
        public static bool Prefix() => !DashFallClientRunner.IsPanelOpenStatic;
    }

    /// <summary>
    /// Applies <see cref="UiInputHold"/> to every UI state the game stores, so an open mod panel
    /// keeps the cursor and blocks skater input however often UIManager recomputes the state.
    /// The setter only raises UIStateChanged when the stored value differs, so holding it here
    /// costs no events.
    /// </summary>
    [HarmonyPatch(typeof(GlobalStateManager), nameof(GlobalStateManager.UIState), MethodType.Setter)]
    public static class UiInputHoldPatch
    {
        [HarmonyPrefix]
        public static void Prefix(ref UIState value) => value = UiInputHold.Apply(value);
    }
}
