using UnityEngine;
using UnityEngine.Rendering;
using HarmonyLib;
using System;
using System.IO;
using System.Reflection;
using System.Collections.Generic;
using Unity.Netcode;


namespace CompetitivePuckTweaks.src {

    public class PluginCore {
        private const string CMM_SYNC_CONFIG = "CPT_sync_config";
        private const string CMM_SYNC_REQUEST = "CPT_request_sync";

        private static PluginCore _active;
        public Harmony _harmony = new Harmony("_harmony");
        // Returns the effective CompTweaks config: live values when
        // EnableCompTweaks is on, vanilla defaults when it is off.  Every
        // patch that reads PluginCore.config.X automatically respects the
        // master flag through this single accessor.
        public static CompetitiveAdjustments.CompTweaksConfig config => CompetitiveAdjustments.ConfigManager.CompTweaksEffective;
        // Raw config for the few UI / sync paths that need the user's saved
        // intent regardless of the master flag.
        public static CompetitiveAdjustments.CompTweaksConfig configRaw => CompetitiveAdjustments.ConfigManager.Config.CompTweaks;
        public static Dictionary<EntityId, Stick> StickMeshes = new Dictionary<EntityId, Stick>();
        // A set, not a list: the contact callback asks "is this collider a puck" twice for
        // every contact pair of every physics step.
        public static HashSet<EntityId> PuckIDs = new HashSet<EntityId>();
        public static UtilObj utilObj = new UtilObj();
        private bool EventListenersPresent = false;
        private bool _enabled;
        private bool _physicsListenersLoaded;
        private bool _syncRequestHandlerRegistered;

        // Captured vanilla values for the globally-applied physics knobs so
        // OnDisable can restore them when the mod is toggled off at runtime.
        // Without this, fixedDeltaTime / solverIterations / layer-collision
        // masks stay on the modded values for the rest of the session.
        private bool _vanillaPhysicsCaptured;
        private float _vanillaFixedDeltaTime;
        private int _vanillaSolverIterations;
        private int _vanillaTickRate;
        private bool _vanillaIgnore_6_6;
        private bool _vanillaIgnore_6_9;
        private bool _vanillaIgnore_6_8;

        /// <summary>
        /// Core plugin enable function
        /// </summary>
        /// <returns>bool status of enable success</returns>
        public bool OnEnable() {
            if (_enabled) {
                ApplyLiveConfigFull();
                return true;
            }

            PluginCore.Log($"CPT version {CompetitiveAdjustments.SharedConstants.TWEAKS_VERSION} is installed.");

            bool canRunServer = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null ||
                                (NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer);
            if (!canRunServer) {
                PluginCore.Log($"Server runtime not active yet. Skipping CPT enable.");
                return false;
            }
            PluginCore.Log($"Enabling...");

            try {
                PluginCore.Log($"Using unified CompetitiveAdjustments config.");
                if (config.DisableShaftCollision == false) config.EnableMidStickCollider = false;

                if (config.UsePhysicsModificationEvents) utilObj = new UtilObj();

                HarmonyPatchHelper.PatchNamespaces(_harmony, "CompetitivePuckTweaks");

                if (config.UsePhysicsModificationEvents) {
                    utilObj.LoadListeners();
                    _physicsListenersLoaded = true;
                }

                PluginCore.Log($"{System.Linq.Enumerable.Count(_harmony.GetPatchedMethods())} harmony methods patched.");

                if (!_vanillaPhysicsCaptured) {
                    _vanillaFixedDeltaTime = Time.fixedDeltaTime;
                    _vanillaSolverIterations = Physics.defaultSolverIterations;
                    // Capture the tick rate too, not just the step. Restoring via
                    // PhysicsManager is what re-syncs the advertised object-sync interval;
                    // restoring Time.fixedDeltaTime alone would leave them diverged.
                    var pm = MonoSingleton<PhysicsManager>.Instance;
                    _vanillaTickRate = pm != null ? pm.TickRate : 0;
                    _vanillaIgnore_6_6 = Physics.GetIgnoreLayerCollision(StickOnBodyCollisions.STICK_LAYER, StickOnBodyCollisions.STICK_LAYER);
                    _vanillaIgnore_6_9 = Physics.GetIgnoreLayerCollision(StickOnBodyCollisions.STICK_LAYER, 9);
                    _vanillaIgnore_6_8 = Physics.GetIgnoreLayerCollision(StickOnBodyCollisions.STICK_LAYER, 8);
                    _vanillaPhysicsCaptured = true;
                }

                if (config.DisableStickCollision) Physics.IgnoreLayerCollision(StickOnBodyCollisions.STICK_LAYER, StickOnBodyCollisions.STICK_LAYER, true);

                if (CompetitiveAdjustments.ConfigManager.CompTweaksEffective?.ThinSkaterBodies == true)
                    Physics.IgnoreLayerCollision(StickOnBodyCollisions.STICK_LAYER, 9, !(CompetitiveAdjustments.ConfigManager.CompAdjustEffective?.StickBodyCollision == true));
                else
                    Physics.IgnoreLayerCollision(StickOnBodyCollisions.STICK_LAYER, 8, !(CompetitiveAdjustments.ConfigManager.CompAdjustEffective?.StickBodyCollision == true));

                ApplySimulationStep(config.FixedDeltaTime);
                Physics.defaultSolverIterations = config.SolverIterations;

                // Server side only: the beta raises ClientConnectedToServer on the server
                // for each client that connects, carrying its id.
                EventManager.Subscribe<ClientConnectedToServer>(SendSyncMessage);
                // A role change (skater <-> goalie) moves a stick in or out of the
                // DisableGoalieStickBodyCollision rule.
                EventManager.Subscribe<PlayerGameStateChanged>(StickOnBodyCollisions.OnPlayerGameStateChanged);
                EventListenersPresent = true;
                Log("Sync message listener added.");

                RegisterSyncRequestHandler();

                _enabled = true;
                _active = this;

                // Startup timing guard: if pucks already spawned before CPT finished enabling,
                // immediately enforce configured scale on all existing pucks.
                RescaleAllExistingPucks();

                // Same for players that were already in the game.
                StickOnBodyCollisions.RefreshStickBodyIgnores();

                return true;
            }
            catch (Exception e) {
                PluginCore.Log($"Failed to enable: {e}");
                return false;
            }
        }

        /// <summary>
        /// Core plugin disable function.
        /// </summary>
        /// <returns>bool corresponding to success or failure of disable</returns>
        public bool OnDisable() {
            PluginCore.Log($"Disabling...");
            try {
                _harmony.UnpatchSelf();
                Slash.Unsubscribe();
                StickOnBodyImmovable.Unsubscribe();
                StickOnBodyCollisions.RestoreStickPadRule();
                StickOnBodyCollisions.StopWatchingSticks();
                StickShaftUnstuck.RestoreAll();
                StickUnstuckRange.Reset();
                StickUnstuckContact.Reset();
                if (_physicsListenersLoaded) {
                    utilObj.UnloadListeners();
                    _physicsListenersLoaded = false;
                }
                if (EventListenersPresent) {
                    EventManager.Unsubscribe<ClientConnectedToServer>(SendSyncMessage);
                    EventManager.Unsubscribe<PlayerGameStateChanged>(StickOnBodyCollisions.OnPlayerGameStateChanged);
                }
                UnregisterSyncRequestHandler();
                EventListenersPresent = false;
                _enabled = false;
                if (_active == this) _active = null;

                // Restore the global physics knobs we trampled in OnEnable so a
                // mid-session toggle doesn't leave the game on the modded
                // simulation step / layer mask.
                if (_vanillaPhysicsCaptured) {
                    var pm = MonoSingleton<PhysicsManager>.Instance;
                    if (pm != null && _vanillaTickRate > 0)
                        pm.TickRate = _vanillaTickRate;
                    else
                        Time.fixedDeltaTime = _vanillaFixedDeltaTime;
                    Physics.defaultSolverIterations = _vanillaSolverIterations;
                    Physics.IgnoreLayerCollision(6, 6, _vanillaIgnore_6_6);
                    Physics.IgnoreLayerCollision(6, 9, _vanillaIgnore_6_9);
                    Physics.IgnoreLayerCollision(6, 8, _vanillaIgnore_6_8);
                    _vanillaPhysicsCaptured = false;
                }
                return true;
            }
            catch (Exception e) {
                PluginCore.Log($"Failed to disable: {e}");
                return false;
            }
        }

        /// <summary>
        /// Sets the simulation step through PhysicsManager rather than writing
        /// Time.fixedDeltaTime directly.
        ///
        /// As of B1231 the physics step is also the object-synchronisation send rate:
        /// SynchronizedObjectManager.Awake subscribes its OnAfterSimulate to
        /// PhysicsManager.OnAfterSimulate, and that handler calls Server_Tick once per
        /// simulate step. Writing Time.fixedDeltaTime directly therefore changes how
        /// often the server actually sends, but leaves SynchronizedObjectManager.TickRate
        /// at its serialized value, so the tick header still advertises the old interval
        /// and every client sizes its buffer and extrapolation clamps from a lie.
        ///
        /// PhysicsManager.set_TickRate writes Time.fixedDeltaTime itself and fires
        /// Event_OnPhysicsManagerTickRateChanged, which SynchronizedObjectManagerController
        /// forwards into SynchronizedObjectManager.TickRate, which in turn calls
        /// clientReceiver.SetTickInterval. Going through the property is what keeps the
        /// advertised interval and the real send rate the same number.
        ///
        /// Note the knob quantises: TickRate is an int, so the step lands on 1/N seconds.
        /// Returns true when it went through PhysicsManager.
        /// </summary>
        private static bool ApplySimulationStep(float fixedDeltaTime) {
            if (fixedDeltaTime <= 0f) return false;

            var physicsManager = MonoSingleton<PhysicsManager>.Instance;
            if (physicsManager != null) {
                int tickRate = Mathf.Max(1, Mathf.RoundToInt(1f / fixedDeltaTime));
                physicsManager.TickRate = tickRate;
                return true;
            }

            // PhysicsManager not up yet (or a build without it). Fall back to the direct
            // write so behaviour is no worse than before, and say so, because in that
            // state the advertised sync interval will not match.
            Time.fixedDeltaTime = fixedDeltaTime;
            Log("PhysicsManager unavailable; wrote Time.fixedDeltaTime directly. "
                + "Object-sync tick interval may not match the physics step until it initialises.");
            return false;
        }

        public static void Log(string message) {
            Debug.Log($"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] " + message);
        }

        /// <summary>
        /// Logs a message formatted with mod name
        /// </summary>
        /// <param name="message">Message to be logged</param>
        public static void LogError(string message) {
            Debug.LogError($"[{CompetitiveAdjustments.SharedConstants.MOD_NAME}] " + message);
        }

        public static void Dbg(string message) {
            if (CompetitiveAdjustments.ConfigManager.Config.Dashfall.EnableDebugLogs)
                Log(message);
        }

        /// <summary>
        /// Whether Dbg writes anything. A caller that builds its message from object names
        /// or numbers asks this first: an interpolated string is put together before Dbg
        /// is called, whether or not it is then thrown away.
        /// </summary>
        public static bool DebugLogs =>
            CompetitiveAdjustments.ConfigManager.Config?.Dashfall?.EnableDebugLogs == true;

        /// <summary>
        /// Sends named custom message for syncing client config with server
        /// </summary>
        /// <param name="message">The client that has just connected to this server</param>
        public void SendSyncMessage(ClientConnectedToServer message) {
            ManualSync(message.ClientId);
        }

        public static void ManualSync(ulong targetId) {
            Dbg($"Sending config sync message to client {targetId}...");

            var customMessagingManager = NetworkManager.Singleton?.CustomMessagingManager;
            if (customMessagingManager == null) {
                Log("Config sync skipped: CustomMessagingManager is null.");
                return;
            }

            // Ahead of the main package, on the same reliable ordered channel: the client
            // stops re-requesting once CPT_sync_config lands, so anything that should be
            // in place by then has to be sent first.
            DashFallMod.GoaliePadScale.ServerSend(customMessagingManager, targetId);
            DashFallMod.GoaliePadOffset.ServerSend(customMessagingManager, targetId);
            DashFallMod.GoalieGloveBlocker.ServerSend(customMessagingManager, targetId);

            ConfigSyncPackage messageContent = new ConfigSyncPackage(config, CompetitiveAdjustments.ConfigManager.CompAdjustEffective);
            using (var writer = new FastBufferWriter(1024, Unity.Collections.Allocator.Temp)) {
                writer.WriteValueSafe(messageContent);
                customMessagingManager.SendNamedMessage(CMM_SYNC_CONFIG, targetId, writer);
                Dbg($"Config sync sent to client {targetId}");
            }
        }

        // The CustomMessagingManager the request handler is currently registered against,
        // so a NetworkManager swap re-registers instead of leaving a handler on a dead one.
        private static CustomMessagingManager _syncCmm;

        /// <summary>
        /// Register the CPT_request_sync handler against the live CustomMessagingManager.
        /// Idempotent, and safe to call every frame; ServerBridge's Runner does exactly that.
        /// </summary>
        /// <remarks>
        /// This used to be a one-shot from OnEnable that silently gave up when the CMM was
        /// null, and it was never retried. That is fatal on a DEDICATED server and harmless
        /// on a host, which is why the symptom only ever showed up on dedicated:
        ///
        ///   Dedicated: headless, so canRunServer is true at plugin load and OnEnable runs
        ///              immediately -- minutes of mod loading BEFORE the server starts
        ///              listening. NetworkManager.Singleton.CustomMessagingManager is null,
        ///              the register silently no-ops, and every CPT_request_sync a client
        ///              ever sends is dropped for the life of the process.
        ///   Host:      not headless and IsServer is false at plugin load, so OnEnable bails
        ///              and is retried from StartHostPatch, by which time the CMM exists.
        ///
        /// With the request channel dead and the Event_OnClientConnected push not firing on
        /// B1231 either, the only surviving delivery was Tweaks.PuckPatch's fan-out on puck
        /// spawn. That is the "I can only free blade after spawning a puck with a completely
        /// different mod" report, exactly: the sync arrives when, and only when, some puck
        /// happens to spawn.
        ///
        /// Retrying is the fix, and the push added to ServerBridge.SendInitialStateToClient
        /// is the belt to this braces: that one rides on PPKB/Hello, which the client already
        /// retries every two seconds until it lands.
        /// </remarks>
        public static void EnsureSyncRequestHandler() {
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;

            var cmm = nm.CustomMessagingManager;
            // Players' own stick flex is listened for here too, on the same occasions.
            StickFlexOwn.ServerEnsureRegistered(cmm);
            if (cmm == null || cmm == _syncCmm) return;

            try {
                cmm.RegisterNamedMessageHandler(CMM_SYNC_REQUEST, OnSyncRequestReceived);
                _syncCmm = cmm;
                Log("Registered config sync request handler.");
            }
            catch (Exception e) {
                Log($"Failed to register sync request handler: {e.Message}");
            }
        }

        private void RegisterSyncRequestHandler() {
            EnsureSyncRequestHandler();
            _syncRequestHandlerRegistered = _syncCmm != null;
        }

        private void UnregisterSyncRequestHandler() {
            if (_syncCmm != null) {
                try { _syncCmm.UnregisterNamedMessageHandler(CMM_SYNC_REQUEST); }
                catch { }
                _syncCmm = null;
            }

            _syncRequestHandlerRegistered = false;
        }

        private static void OnSyncRequestReceived(ulong senderId, FastBufferReader reader) {
            ManualSync(senderId);
        }

        public void ApplyLiveConfigInstance() {
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer)
                return;

            if (config.UsePhysicsModificationEvents && !_physicsListenersLoaded) {
                utilObj.LoadListeners();
                _physicsListenersLoaded = true;
            }
            else if (!config.UsePhysicsModificationEvents && _physicsListenersLoaded) {
                utilObj.UnloadListeners();
                _physicsListenersLoaded = false;
            }

            ApplyLiveConfig();
        }

        public static void ApplyLiveConfigFull() {
            if (_active != null)
                _active.ApplyLiveConfigInstance();
            else
                ApplyLiveConfig();
        }

        public static void ApplyLiveConfig() {
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer)
                return;

            if (config.DisableShaftCollision == false)
                config.EnableMidStickCollider = false;

            Physics.IgnoreLayerCollision(StickOnBodyCollisions.STICK_LAYER, StickOnBodyCollisions.STICK_LAYER, config.DisableStickCollision);
            if (CompetitiveAdjustments.ConfigManager.CompTweaksEffective.ThinSkaterBodies)
                Physics.IgnoreLayerCollision(StickOnBodyCollisions.STICK_LAYER, 9, !(CompetitiveAdjustments.ConfigManager.CompAdjustEffective?.StickBodyCollision == true));
            else
                Physics.IgnoreLayerCollision(StickOnBodyCollisions.STICK_LAYER, 8, !(CompetitiveAdjustments.ConfigManager.CompAdjustEffective?.StickBodyCollision == true));
            ApplySimulationStep(config.FixedDeltaTime);
            Physics.defaultSolverIterations = config.SolverIterations;

            // Keep runtime pucks aligned with current config (e.g. /reload or config edits).
            RescaleAllExistingPucks();
            CompetitiveAdjustments.BallModeHelper.RefreshAllPucks();
            // The pad offset used to be applied to live pads on clients only (from the
            // sync), so an edit here moved every client's pads and left the server's own
            // colliders where they were until each goalie respawned.
            DashFallMod.PlayerLegPadPatch.ReapplyAll();
            DashFallMod.GoaliePadScale.ReapplyAll();
            DashFallMod.GoaliePadOffset.ReapplyAll();
            DashFallMod.GoalieGloveBlocker.ReapplyAll();
            DashFallMod.ThinSkaterBodiesPatch.RefreshAllPlayers();

            // Pick up DisableGoalieStickBodyCollision, StickPadCollision (or StickBodyCollision)
            // edits on /reload.
            StickOnBodyCollisions.RefreshStickBodyIgnores();

            // Stamina rates and costs live on each body and were only written at spawn,
            // so an edit did nothing until every player had respawned.
            StaminaPatch.ApplyToAllBodies();

            // Re-apply free blade / high sticking to existing players on /reload.
            StickAngleRefs.RefreshFreeBladeForAllPlayers();
        }

        private static void RescaleAllExistingPucks() {
            try {
                IReadOnlyList<Puck> pucks = PuckRegistry.GetPucks();
                if (pucks == null || pucks.Count == 0) return;

                Vector3 targetScale = CompetitivePuckTweaks.src.PuckPatch.GetSyncedPuckScaleVector();
                for (int i = 0; i < pucks.Count; i++) {
                    var puck = pucks[i];
                    if (puck == null) continue;
                    puck.transform.localScale = targetScale;
                }

                Log($"Applied puck scale {targetScale} to {pucks.Count} existing puck(s).");
            }
            catch (Exception e) {
                Log($"Failed to rescale existing pucks: {e.Message}");
            }
        }
    }
}
