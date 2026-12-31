using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using DashFallMod.Client;

namespace DashFallMod
{
    [HarmonyPatch(typeof(PlayerBodyV2), "OnNetworkPostSpawn")]
    public static class SprintShoulderTrailPatch
    {
        [HarmonyPostfix]
        public static void Postfix(PlayerBodyV2 __instance)
        {
            if (__instance == null) return;
            if (Application.isBatchMode) return;
            if (__instance.GetComponent<SprintShoulderTrail>() != null) return;

            __instance.gameObject.AddComponent<SprintShoulderTrail>();
        }
    }

    public class SprintShoulderTrail : MonoBehaviour
    {
        private static readonly Color TRAIL_WHITE = new Color(1f, 1f, 1f, 1f);

        private static readonly FieldInfo TorsoBoneField =
            typeof(PlayerMesh).GetField("torsoBone", BindingFlags.NonPublic | BindingFlags.Instance);

        private static Material _trailMaterial;

        private PlayerBodyV2 _body;
        // Trails are reused rather than built per sprint. Every sprint used to create two
        // GameObjects with a TrailRenderer and a Gradient, and every stop added a component that
        // destroyed them, which adds up with many players starting and stopping sprints. A
        // stopped pair is still detached and left to fade in place, as
        // before; it goes back into the pool once its tail has faded out.
        private sealed class TrailPair
        {
            public TrailRenderer Left, Right;
            public float FreeAt;   // Time.time after which the faded pair can be reused
            public int Stamp;      // settings the pair was last configured with
        }

        private static readonly Vector3 LeftOffset = new Vector3(-0.22f, 0.08f, 0f);
        private static readonly Vector3 RightOffset = new Vector3(0.22f, 0.08f, 0f);

        private readonly List<TrailPair> _pool = new List<TrailPair>(2);
        private TrailPair _active;
        private bool _wasEmitting;
        private Transform _shoulderParent;

        private static float TrailTime => Mathf.Clamp(DashFallConfigLoader.ClientConfig.SprintShoulderTrailTime, 0.05f, 3f);
        private static float TrailWidth => Mathf.Clamp(DashFallConfigLoader.ClientConfig.SprintShoulderTrailWidth, 0.01f, 0.5f);
        private static Color TrailStartColor => ParseHexColorOrDefault(DashFallConfigLoader.ClientConfig.SprintShoulderTrailStartColorHex, TRAIL_WHITE);
        private static Color TrailEndColor => ParseHexColorOrDefault(DashFallConfigLoader.ClientConfig.SprintShoulderTrailEndColorHex, TRAIL_WHITE);
        private static float TrailStartAlpha => Mathf.Clamp01(DashFallConfigLoader.ClientConfig.SprintShoulderTrailStartAlpha);
        private static float TrailEndAlpha => Mathf.Clamp01(DashFallConfigLoader.ClientConfig.SprintShoulderTrailEndAlpha);

        private static Color ParseHexColorOrDefault(string hex, Color fallback)
        {
            if (string.IsNullOrWhiteSpace(hex)) return fallback;
            string normalized = hex.Trim();
            if (!normalized.StartsWith("#")) normalized = "#" + normalized;
            return ColorUtility.TryParseHtmlString(normalized, out var parsed) ? parsed : fallback;
        }

        private void Awake()
        {
            _body = GetComponent<PlayerBodyV2>();
            if (_body == null) return;

            if (_body.Player == null)
            {
                enabled = false;
                return;
            }

            _shoulderParent = ResolveShoulderParent(_body);
            if (_shoulderParent == null)
            {
                enabled = false;
                return;
            }

            _pool.Add(NewPair());   // built at spawn, so the first sprint has nothing to build
        }

        private void LateUpdate()
        {
            if (_body == null || _shoulderParent == null)
            {
                enabled = false;
                return;
            }

            bool clientEnabled = DashFallConfigLoader.ClientConfig.EnableSprintShoulderTrail;
            bool serverEnabled = !PoncePuck.Keybinds.ServerBridge.HasReceivedFeatures ||
                                 PoncePuck.Keybinds.ServerBridge.ReceivedFeatures.SprintShoulderTrailEnabled;

            // No IsGrounded here. The server already ends a sprint the tick the body leaves
            // the ice (PlayerBody.ApplyInputs), so the replicated IsSprinting says it, and the
            // client's own IsGrounded is a raycast that finds no ice on a MaxPractice practice
            // sheet (drawn on clients without colliders), which kept the trail off there.
            bool emitting = clientEnabled && serverEnabled &&
                            _body.IsSprinting && !_body.IsSliding;

            if (emitting != _wasEmitting)
            {
                if (emitting)
                {
                    _active = TakePair();
                    _active.Left.emitting = true;
                    _active.Right.emitting = true;
                }
                else if (_active != null)
                {
                    Detach(_active.Left);
                    Detach(_active.Right);
                    _active.FreeAt = Time.time + TrailTime + 0.1f;
                    _pool.Add(_active);
                    _active = null;
                }

                _wasEmitting = emitting;
            }
        }

        private TrailPair NewPair()
        {
            return new TrailPair
            {
                Left = CreateShoulderTrail("SprintTrail_Left", _shoulderParent, LeftOffset),
                Right = CreateShoulderTrail("SprintTrail_Right", _shoulderParent, RightOffset),
                Stamp = SettingsStamp(),
            };
        }

        /// <summary>A pair whose old tail has faded, back on the shoulders and emptied; a new one
        /// only if every pooled pair is still fading.</summary>
        private TrailPair TakePair()
        {
            float now = Time.time;
            for (int i = 0; i < _pool.Count; i++)
            {
                var pair = _pool[i];
                if (pair.Left == null || pair.Right == null)
                {
                    DestroyPair(pair, 0f);
                    _pool.RemoveAt(i--);
                    continue;
                }
                if (pair.FreeAt > now) continue;

                _pool.RemoveAt(i);
                Attach(pair.Left, LeftOffset);
                Attach(pair.Right, RightOffset);

                // Settings are read when a sprint starts, as they were when each sprint built its
                // own trails, so a change in the menu still shows on the next sprint.
                int stamp = SettingsStamp();
                if (pair.Stamp != stamp)
                {
                    ApplySettings(pair.Left);
                    ApplySettings(pair.Right);
                    pair.Stamp = stamp;
                }
                return pair;
            }
            return NewPair();
        }

        private void Attach(TrailRenderer trail, Vector3 localOffset)
        {
            var t = trail.transform;
            t.SetParent(_shoulderParent, false);
            t.localPosition = localOffset;
            t.localRotation = Quaternion.identity;
            // Detaching keeps the world scale and attaching keeps the local one, so without this
            // a scaled shoulder bone would compound into the trail on every reuse.
            t.localScale = Vector3.one;
            trail.Clear();   // or the new trail would start with a line back to where the old one ended
        }

        private static void Detach(TrailRenderer trail)
        {
            if (trail == null) return;
            trail.emitting = false;
            trail.transform.SetParent(null, true);
        }

        private static void DestroyPair(TrailPair pair, float delay)
        {
            if (pair.Left != null) Destroy(pair.Left.gameObject, delay);
            if (pair.Right != null) Destroy(pair.Right.gameObject, delay);
        }

        private void OnDestroy()
        {
            // Pooled pairs are detached, so they do not go with the body. Fading ones finish first.
            float now = Time.time;
            foreach (var pair in _pool) DestroyPair(pair, Mathf.Max(0f, pair.FreeAt - now));
            _pool.Clear();
            if (_active != null) { DestroyPair(_active, 0f); _active = null; }
        }

        private static int SettingsStamp()
        {
            var c = DashFallConfigLoader.ClientConfig;
            unchecked
            {
                int h = c.SprintShoulderTrailTime.GetHashCode();
                h = h * 31 + c.SprintShoulderTrailWidth.GetHashCode();
                h = h * 31 + (c.SprintShoulderTrailStartColorHex ?? "").GetHashCode();
                h = h * 31 + (c.SprintShoulderTrailEndColorHex ?? "").GetHashCode();
                h = h * 31 + c.SprintShoulderTrailStartAlpha.GetHashCode();
                h = h * 31 + c.SprintShoulderTrailEndAlpha.GetHashCode();
                return h;
            }
        }

        private static Transform ResolveShoulderParent(PlayerBodyV2 body)
        {
            var mesh = body.GetComponentInChildren<PlayerMesh>();
            if (mesh == null) return body.transform;

            if (TorsoBoneField != null)
            {
                try
                {
                    var torso = TorsoBoneField.GetValue(mesh) as Transform;
                    if (torso != null) return torso;
                }
                catch { }
            }

            return mesh.transform;
        }

        private static TrailRenderer CreateShoulderTrail(string name, Transform parent, Vector3 localOffset)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localOffset;
            go.transform.localRotation = Quaternion.identity;

            var trail = go.AddComponent<TrailRenderer>();
            trail.endWidth = 0.01f;
            trail.minVertexDistance = 0.02f;
            trail.alignment = LineAlignment.View;
            trail.numCornerVertices = 2;
            trail.numCapVertices = 2;
            trail.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            trail.receiveShadows = false;
            trail.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
            trail.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            trail.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
            trail.autodestruct = false;
            ApplySettings(trail);
            if (_trailMaterial == null)
            {
                _trailMaterial = new Material(Shader.Find("Sprites/Default"));
                _trailMaterial.color = TRAIL_WHITE;
            }
            trail.material = _trailMaterial;
            trail.emitting = false;
            return trail;
        }

        /// <summary>The parts of a trail the client config controls.</summary>
        private static void ApplySettings(TrailRenderer trail)
        {
            trail.time = TrailTime;
            trail.startWidth = TrailWidth;
            var gradient = new Gradient();
            var startColor = TrailStartColor;
            var endColor = TrailEndColor;
            gradient.SetKeys(
                new[]
                {
                    new GradientColorKey(startColor, 0f),
                    new GradientColorKey(startColor, 0.2f),
                    new GradientColorKey(endColor, 1f)
                },
                new[]
                {
                    new GradientAlphaKey(TrailStartAlpha, 0f),
                    new GradientAlphaKey(TrailStartAlpha, 0.2f),
                    new GradientAlphaKey(TrailEndAlpha, 1f)
                }
            );
            trail.colorGradient = gradient;
        }
    }
}
