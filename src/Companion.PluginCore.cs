using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using HarmonyLib;
using Unity.Netcode;
using DashFallMod.Client;

namespace CompetitiveCompanion
{
    public class PluginCore
    {
        private const string CMM_SYNC_CONFIG = "CPT_sync_config";
        private const string CMM_SYNC_REQUEST = "CPT_request_sync";

        public Harmony CCHarmony = new Harmony("CCHarmony");
        public static DashFallClientConfig config;
        private static float _lastSyncRequestTime = -999f;
        private bool EventListenersPresent = false;

        /// <summary>
        /// True once a CPT_sync_config has actually been received and applied this session.
        /// </summary>
        /// <remarks>
        /// This exists because the sync had no retry and could simply never arrive. The
        /// client asks once, from LoadSyncHandler, which runs on Event_OnClientStarted --
        /// before the connection is established, so the request goes nowhere -- and the
        /// server's own push rides on Event_OnClientConnected, which is not guaranteed to
        /// reach a client whose handler is not registered yet. In a captured join both
        /// halves missed: nine "Requested config sync" lines between 23:15:57 and 23:16:17
        /// and no reply, and the first "Synced server config" landed at 23:17:45, only
        /// because a puck spawn happened to ask again.
        ///
        /// For those 86 seconds the client held its LOCAL defaults for everything the
        /// package carries: FreeBladeEnabled false while the server had it on (the blade
        /// stops dead at the vanilla +/-4 -- this is the "freeblade doesn't work when you
        /// join for a bit" report), plus puck scale, ball mode, stick body collision, the
        /// spin limiter, and the server-wrapping status that decides the decode range.
        ///
        /// DashFallClientRunner.Update re-requests every couple of seconds until this
        /// flips, the same shape as the PPKB/ConfigFull retry beside it.
        /// </remarks>
        public static bool HasReceivedConfigSync { get; private set; }

        /// <summary>Forget this session's sync so the next connection asks for its own.</summary>
        public static void ResetConfigSyncState() => HasReceivedConfigSync = false;

        /// <summary>
        /// Core plugin enable function.
        /// </summary>
        /// <returns>bool corresponding to success or failure of enable</returns>
        public bool OnEnable()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                Debug.Log($"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] This mod is only intended for clients.");
                return false;
            }
            Debug.Log($"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] Enabling CC version {CompetitiveAdjustments.SharedConstants.COMPANION_VERSION}...");
            try
            {
                // Use DashFall's unified client config for all companion-side client values.
                config = DashFallConfigLoader.ClientConfig ?? new DashFallClientConfig();

                HarmonyPatchHelper.PatchNamespaces(CCHarmony, "CompetitiveCompanion");
                Debug.Log($"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] Harmony patching complete.");

                EventManager.Subscribe<ClientStarted>(OnClientStarted);
                EventListenersPresent = true;

                // Try immediately in case the startup event already fired before this plugin enabled.
                LoadSyncHandler();

                return true;
            }
            catch (Exception e)
            {
                Debug.Log($"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] Failed to enable: {e}");
                return false;
            }
        }

        /// <summary>
        /// Core plugin disable function.
        /// </summary>
        /// <returns>bool corresponding to success or failure of disable</returns>
        public bool OnDisable()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                Debug.Log($"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] This mod is only intended for clients.");
                return false;
            }
            Debug.Log($"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] Disabling...");
            try
            {
                CCHarmony.UnpatchSelf();

                if (EventListenersPresent)
                {
                    EventManager.Unsubscribe<ClientStarted>(OnClientStarted);
                }
                UnloadSyncHandler();

                return true;
            }
            catch (Exception e)
            {
                Debug.Log($"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] Failed to disable: {e}");
                return false;
            }
        }

        private static void OnClientStarted(ClientStarted _) => LoadSyncHandler();

        public static void LoadSyncHandler()
        {
            try
            {
                if (NetworkManager.Singleton == null || NetworkManager.Singleton.CustomMessagingManager == null)
                {
                    Debug.Log($"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] Cannot register handler: NetworkManager or CMM is null");
                    return;
                }
                
                // Before the main handler: the server sends the pad scale first, and both
                // must be listening by the time the request below is answered.
                DashFallMod.GoaliePadScale.ClientRegister(NetworkManager.Singleton.CustomMessagingManager);
                DashFallMod.GoaliePadOffset.ClientRegister(NetworkManager.Singleton.CustomMessagingManager);
                DashFallMod.GoalieGloveBlocker.ClientRegister(NetworkManager.Singleton.CustomMessagingManager);
                CompetitivePuckTweaks.src.StickFlexVisual.ClientRegister(NetworkManager.Singleton.CustomMessagingManager);
                CompetitivePuckTweaks.src.StickFlexOwn.ClientRegister(NetworkManager.Singleton.CustomMessagingManager);
                NetworkManager.Singleton.CustomMessagingManager.RegisterNamedMessageHandler(CMM_SYNC_CONFIG, ReceiveMessage);
                Debug.Log($"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] Registered config sync message handler");
                RequestConfigSyncFromServer("LoadSyncHandler");
            }
            catch (Exception e)
            {
                Debug.LogError($"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] Failed to register config sync handler: {e}");
            }
        }

        public static void RequestConfigSyncFromServer(string reason = "manual")
        {
            try
            {
                var nm = NetworkManager.Singleton;
                if (nm == null || !nm.IsClient) return;
                var cmm = nm.CustomMessagingManager;
                if (cmm == null) return;

                float now = Time.unscaledTime;
                if (now - _lastSyncRequestTime < 0.5f) return;
                _lastSyncRequestTime = now;

                using (var writer = new FastBufferWriter(1, Unity.Collections.Allocator.Temp))
                {
                    writer.WriteValueSafe((byte)1);
                    cmm.SendNamedMessage(CMM_SYNC_REQUEST, NetworkManager.ServerClientId, writer);
                }

                Debug.Log($"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] Requested config sync from server ({reason}).");
            }
            catch (Exception e)
            {
                Debug.LogError($"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] Failed to request config sync: {e.Message}");
            }
        }

        public static void UnloadSyncHandler(Dictionary<string, object> message = null)
        {
            var cmm = NetworkManager.Singleton?.CustomMessagingManager;
            if (cmm != null)
            {
                DashFallMod.GoaliePadScale.ClientUnregister(cmm);
                DashFallMod.GoaliePadOffset.ClientUnregister(cmm);
                DashFallMod.GoalieGloveBlocker.ClientUnregister(cmm);
                CompetitivePuckTweaks.src.StickFlexVisual.ClientUnregister(cmm);
                CompetitivePuckTweaks.src.StickFlexOwn.ClientUnregister(cmm);
                try { cmm.UnregisterNamedMessageHandler(CMM_SYNC_CONFIG); }
                catch (Exception e) { Debug.LogWarning($"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] UnloadSyncHandler unregister failed: {e.Message}"); }
            }
            Debug.Log($"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] Unregistered config sync message handler");
            // Session-scoped: the next server has to send its own before this client may
            // act on one, and the retry loop is what makes sure it asks for it.
            HasReceivedConfigSync = false;
            ResetPuckScale();
            DashFallMod.GoaliePadScale.ResetSynced();
            DashFallMod.GoaliePadOffset.ResetSynced();
            DashFallMod.GoalieGloveBlocker.ResetSynced();
        }

        public static void ResetPuckScale()
        {
            if (config == null) return;
            // Reset the uniform master AND every per-axis multiplier, otherwise a
            // wide/flat puck from the last server would persist (ComposeScale would
            // still apply PuckScaleX/Y/Z on top of the reset uniform 1).
            PluginCore.config.PuckScale = 1f;
            PluginCore.config.PuckScaleX = 1f;
            PluginCore.config.PuckScaleY = 1f;
            PluginCore.config.PuckScaleZ = 1f;
        }

        private static bool _warnedConfigSyncSize;

        private static void WarnConfigSyncSizeOnce(int actualBytes)
        {
            if (_warnedConfigSyncSize) return;
            _warnedConfigSyncSize = true;
            Debug.LogWarning(
                $"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] Ignoring config sync: payload is {actualBytes} bytes, " +
                $"expected {CompetitivePuckTweaks.src.ConfigSyncPackage.WireSizeBytes}. The server is running a different " +
                "CompetitiveAdjustments build. Puck scale, leg pad offset and the CompTweaks toggles will stay at local " +
                "defaults here rather than be set from misread values. Update the mod on BOTH the server and the client.");
        }

        /// <summary>
        /// Puts a CLIENT's CompTweaks section back to its defaults when the session ends.
        /// </summary>
        /// <remarks>
        /// On a client that section is a mirror of what the server sent: the pad offset and
        /// the flags UnpackBools writes. Nothing cleared it between sessions, and unlike
        /// CompAdjustEffective, CompTweaksEffective is not gated on a sync having arrived,
        /// so a vanilla server joined after a modded one was drawn with the previous
        /// server's pad offset and body flags. Never call this on a server, where the
        /// section is the operator's real config.
        /// </remarks>
        public static void ResetCompTweaksMirror()
        {
            var mirror = CompetitiveAdjustments.ConfigManager.Config?.CompTweaks;
            if (mirror == null) return;

            var defaults = new CompetitiveAdjustments.CompTweaksConfig();
            mirror.ButterflyPadOffset = defaults.ButterflyPadOffset;
            CompetitivePuckTweaks.src.ConfigSyncPackage.UnpackBools(
                CompetitivePuckTweaks.src.ConfigSyncPackage.PackBools(defaults), mirror);
        }

        private static void ReceiveMessage(ulong senderId, FastBufferReader messagePayload)
        {
            // Server to client only. Every other handler of that kind checks who sent it;
            // this one did not, and it is registered on a listen host too, so any client
            // could send the host a package and have it written into the live server config.
            if (!PoncePuck.Keybinds.ServerBridge.FromServer(senderId, CMM_SYNC_CONFIG)) return;

            if (config == null)
            {
                config = DashFallConfigLoader.ClientConfig ?? new DashFallClientConfig();
            }

            // Positional payload, no field names: a server on a different build
            // does not produce a parse error, it produces plausible numbers read
            // out of the wrong slots.  Refuse the whole message rather than apply
            // a half-wrong config, and say plainly what the operator has to do.
            int available = messagePayload.Length - messagePayload.Position;
            if (available != CompetitivePuckTweaks.src.ConfigSyncPackage.WireSizeBytes)
            {
                WarnConfigSyncSizeOnce(available);
                return;
            }

            try
            {
                CompetitivePuckTweaks.src.ConfigSyncPackage receivedPackage = new CompetitivePuckTweaks.src.ConfigSyncPackage();
                messagePayload.ReadValueSafe(out receivedPackage);
                config.PuckScale = receivedPackage.PuckScale;
                config.PuckScaleX = receivedPackage.PuckScaleX;
                config.PuckScaleY = receivedPackage.PuckScaleY;
                config.PuckScaleZ = receivedPackage.PuckScaleZ;
                // The pad offset goes straight to the CompTweaks mirror below, which is the
                // field the leg pad patch actually reads. It used to be copied onto the
                // client config as well, where nothing ever read it back.
                //
                // The puck fields above are [NonSerialized], so this save persists the
                // player's own preferences and deliberately does NOT persist the server's
                // puck shape. Writing that to disk meant the next launch started with the
                // last server's puck before any sync had happened.
                //
                // And for that same reason there is normally nothing to write: nothing this
                // message carries is persisted. The save used to run on every sync, which is
                // every puck spawn, as a synchronous file write on the main thread. It is
                // kept only for the one case where it did something, a config object the
                // loader does not hold yet.
                if (!ReferenceEquals(config, DashFallConfigLoader.ClientConfig))
                    DashFallConfigLoader.SaveClientConfig(config);

                // A listen host receives its own broadcast, through NGO's loopback. On a
                // CLIENT the config sections below are a display mirror of what the server
                // said, so overwriting them is the point. On a server they ARE the config,
                // and the package is built from the Effective sections, which collapse to
                // defaults when EnableCompTweaks / EnableCompAdjust is off. Writing that back
                // replaced the operator's saved flags with defaults in the live config, and
                // the next admin-editor save put the loss on disk. GoalNetTweaks
                // .SetSyncedTweaks has the same guard for the same reason.
                var nmRole = NetworkManager.Singleton;
                bool isServer = nmRole != null && nmRole.IsServer;

                if (!isServer)
                {
                    // Mirror into CompTweaks as well: that is the field the leg pad
                    // patch reads on both roles, and it is what keeps the client's pad
                    // collider on the same marker position the server is using.
                    var ctMirror = CompetitiveAdjustments.ConfigManager.Config?.CompTweaks;
                    if (ctMirror != null) ctMirror.ButterflyPadOffset = receivedPackage.LegPadOffset;
                }
                // Pads that already ran Awake were positioned before this arrived.
                DashFallMod.PlayerLegPadPatch.ReapplyAll();

                if (!isServer)
                {
                    // Unpack CompTweaks bool flags into the central config so the UI can display them
                    CompetitivePuckTweaks.src.ConfigSyncPackage.UnpackBools(
                        receivedPackage.BoolFlags,
                        CompetitiveAdjustments.ConfigManager.Config.CompTweaks);

                    // Unpack CompAdjust config so client visuals match the server
                    var df = CompetitiveAdjustments.ConfigManager.Config?.CompAdjust;
                    CompetitivePuckTweaks.src.ConfigSyncPackage.UnpackDashfall(receivedPackage, df);
                }
                else
                {
                    // The one part of the unpack that is replicated state, not config.
                    CompetitivePuckTweaks.src.ConfigSyncPackage.ApplyWrapStatus(receivedPackage);
                }

                // Re-derive the wire range NOW. The unpack above may have just changed
                // WrapSync.ServerIsWrapping, and that decides whether this client's decode
                // window stays vanilla or grows with the arena. RefreshRange's only other
                // caller is the arena refresh, which is driven by body spawns, so without
                // this the new status sits unread until some unrelated event happens to fire
                // one. The window that matters is a mid-session DISARM: the server widens
                // immediately, and until the client follows it decodes wide-encoded
                // coordinates against the vanilla window and everything collapses toward
                // rink centre. Enable() is idempotent and re-derives the range.
                try { DashFallMod.Net.SyncRangePatch.Enable(); } catch { }
                // Refresh player clip brushes with the newly-applied collider shape
                if (DashFallMod.Client.DashFallConfigLoader.ClientConfig?.ShowPlayerClipBrushes == true)
                    CompetitivePuckTweaks.src.ClientClipBrushes.ApplyPlayer(true);

                // Refresh ball mode and free blade for existing objects
                CompetitiveAdjustments.BallModeHelper.RefreshAllPucks();
                CompetitivePuckTweaks.src.StickAngleRefs.RefreshFreeBladeForAllPlayers();
                DashFallMod.ThinSkaterBodiesPatch.RefreshAllPlayers();

                // Set only once every field of the package has been applied. A sync that
                // threw part way through leaves this false, so the retry loop asks again
                // rather than settling for a half-applied config.
                HasReceivedConfigSync = true;

                Debug.Log($"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] Synced server config (PuckScale={receivedPackage.PuckScale}, LegPadOffset={receivedPackage.LegPadOffset}, flags=0x{receivedPackage.BoolFlags:X4})");
                
                // Apply the puck scale to any existing pucks immediately
                IReadOnlyList<Puck> pucks = PuckRegistry.GetPucks();
                UnityEngine.Vector3 puckScale = CompetitivePuckTweaks.src.PuckPatch.GetSyncedPuckScaleVector();
                Debug.Log($"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] Applying puck scale {puckScale} to {pucks.Count} existing pucks");
                foreach (Puck puck in pucks)
                {
                    if (puck == null) continue;
                    puck.transform.localScale = puckScale;
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] Error receiving config sync: {e}");
            }
        }
    }
}
