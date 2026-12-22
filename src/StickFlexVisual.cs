// File: StickFlexVisual.cs
// Draws the stick flex: the shaft bows while the stick is loaded and springs back when the
// shot is gone. The blade keeps its shape. What loads a stick, and by how much, is the
// server's business (StickMomentumFlex.cs); this file only draws what it is told.
//
// What arrives. Per stick, a bow in metres (how far the middle of the shaft stands off the
// straight line) and the side it bulges to, in the stick's own space. A spring carries the
// shaft there: it loads quickly and without overshoot, and lets go with a little, so the
// shaft whips through straight and settles, as a real one does.
//
// How a rigid mesh is bent. The game draws a stick as one mesh with the shaft tape and the
// blade tape as two more; Curved Stick hides the first and draws a skinned copy with a
// curved blade instead. None of those meshes is this mod's to change: the game winds the
// tapes around the stick mesh, and Curved Stick shares its meshes between sticks. So while
// a stick is bowed, each renderer that shows part of the shaft is hidden and a copy of what
// it was showing is drawn in its place, as a child of it, with the vertices moved. When the
// shaft is straight again the copies are switched off and the originals shown. A skinned
// renderer is copied as it is posed, so a curved blade stays curved.
//
// The shape. Along the line from the top of the shaft (0) to the blade (1), a point moves
// sideways by  bow x t^4 (1 - t)^3 / 0.008393:  nothing at either end, and no slope at
// either end, so the knob stays in the hands and the blade stays exactly where its collider
// is, at the angle it had. The most is at 4/7, a little toward the blade, and it is very
// flat at the blade's end (under a twelfth of the bow a tenth of the way up), so the heel
// of the blade is not dragged along. The rest of the blade sits beside that line, not on
// it, and is left out by distance from it.
//
// A shaft modelled as a box has vertices at its two ends only and cannot be bent at all,
// so the copy's triangles are first cut along the shaft until none spans more than a
// fourteenth of it.
//
// Clients only (and a host, for its own screen). Replays are not flexed.

using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace CompetitivePuckTweaks.src
{
    public static class StickFlexVisual
    {
        private static bool _warnedReceive;

        public static void ClientRegister(CustomMessagingManager cmm)
        {
            if (cmm == null) return;
            cmm.RegisterNamedMessageHandler(StickMomentumFlex.VisualMessageName, OnMessage);
        }

        public static void ClientUnregister(CustomMessagingManager cmm)
        {
            if (cmm == null) return;
            try { cmm.UnregisterNamedMessageHandler(StickMomentumFlex.VisualMessageName); } catch { }
        }

        private static void OnMessage(ulong senderId, FastBufferReader reader)
        {
            if (senderId != NetworkManager.ServerClientId) return;
            // A server has worked this out itself and must not take one off the wire.
            var nm = NetworkManager.Singleton;
            if (nm == null || nm.IsServer) return;
            if (reader.Length - reader.Position != StickMomentumFlex.VisualWireSizeBytes) return;

            try
            {
                reader.ReadValueSafe(out ulong stickId);
                reader.ReadValueSafe(out byte bendMm);
                reader.ReadValueSafe(out sbyte x);
                reader.ReadValueSafe(out sbyte y);
                reader.ReadValueSafe(out sbyte z);

                if (nm.SpawnManager == null || !nm.SpawnManager.SpawnedObjects.TryGetValue(stickId, out NetworkObject netObj)) return;
                if (netObj == null) return;
                Stick stick = netObj.GetComponent<Stick>();
                if (stick == null) return;

                Apply(stick, bendMm * 0.001f, new Vector3(x, y, z) / 127f);
            }
            catch (Exception e)
            {
                if (_warnedReceive) return;
                _warnedReceive = true;
                PluginCore.LogError("StickFlex: reading the visible flex failed (reported once): " + e.Message);
            }
        }

        /// <summary>
        /// Sets where a stick's shaft is to bow to: <paramref name="bend"/> metres at its
        /// middle, toward <paramref name="side"/> in the stick's own space. 0 lets it go.
        /// </summary>
        internal static void Apply(Stick stick, float bend, Vector3 side)
        {
            if (stick == null) return;

            StickFlexVisualBehaviour visual = stick.GetComponent<StickFlexVisualBehaviour>();
            if (visual == null)
            {
                // A stick that was never bowed has nothing to let go of.
                if (!(bend > 0f)) return;
                visual = stick.gameObject.AddComponent<StickFlexVisualBehaviour>();
            }
            visual.SetTarget(bend, side);
        }
    }

    /// <summary>Marks a renderer this file made, so it is never taken for part of the stick.</summary>
    public sealed class StickFlexProxy : MonoBehaviour { }

    public sealed class StickFlexVisualBehaviour : MonoBehaviour
    {
        // The spring. Loading: critically damped, there in about 50 ms. Letting go: a
        // shade over 12 Hz with one visible swing past straight (a quarter of the bow).
        private const float LOAD_RATE = 75f;
        private const float RELEASE_RATE = 80f;
        private const float RELEASE_DAMPING = 0.4f;
        private const float MAX_SPRING_STEP = 0.004f;

        // The side the bow bulges to follows what is sent at this rate, per second.
        private const float SIDE_FOLLOW_RATE = 30f;

        // Straight enough, and slow enough, to stop drawing copies.
        private const float REST_BEND = 0.0005f;
        private const float REST_SPEED = 0.02f;

        // A bow the server has said nothing more about for this long is let go: the
        // server repeats one it is holding every VISUAL_HEARTBEAT.
        private const float SILENCE_SECONDS = StickMomentumFlex.VISUAL_HEARTBEAT * 2.5f;

        // Most the shaft is ever drawn off straight, whatever is sent. Metres.
        private const float MAX_BEND = 0.3f;

        // t^4 (1 - t)^3 at its highest, t = 4/7.
        private const float PROFILE_PEAK = 0.008393f;

        // The shaft is cut until no triangle spans more than this share of its length.
        private const float SEGMENT_SHARE = 1f / 14f;

        // A point this far from the shaft's line still moves with it in full, one at the
        // second distance or more not at all. The shaft is about 3 cm across; the blade
        // stands well off the line everywhere but at its heel, where nothing moves anyway.
        private const float FULL_WITHIN = 0.06f;
        private const float NONE_BEYOND = 0.12f;

        // A copy is never cut into more triangles than this.
        private const int MAX_TRIANGLES = 60000;

        private sealed class Proxy
        {
            public Renderer Source;
            public MeshFilter SourceFilter;
            public SkinnedMeshRenderer SourceSkin;

            public GameObject Object;
            public MeshFilter Filter;
            public MeshRenderer Renderer;
            public Mesh Mesh;

            // What the copy was made from; made again when it changes.
            public bool Built;
            public int Signature;

            public Vector3[] Base;
            public Vector3[] Work;
            public int[] Moved;
            public float[] Weight;

            public bool InUse;
            public bool HidSource;
        }

        private Stick _stick;
        private readonly List<Proxy> _proxies = new List<Proxy>(4);
        private readonly List<Renderer> _rendererScratch = new List<Renderer>(8);

        private float _target;
        private float _bend;
        private float _speed;
        private Vector3 _side;
        private Vector3 _sideTarget;
        private float _heardAt;
        private bool _active;
        private bool _failed;

        private void Awake()
        {
            _stick = GetComponent<Stick>();
            enabled = false;
        }

        internal void SetTarget(float bend, Vector3 side)
        {
            if (float.IsNaN(bend)) bend = 0f;
            _target = Mathf.Clamp(bend, 0f, MAX_BEND);
            _heardAt = Time.unscaledTime;

            float magnitude = side.magnitude;
            if (_target > 0f && magnitude > 0.5f && !float.IsNaN(magnitude))
            {
                _sideTarget = side / magnitude;
                // A straight shaft takes the new side at once: there is nothing to turn.
                if (Mathf.Abs(_bend) < REST_BEND || _side == Vector3.zero) _side = _sideTarget;
            }

            if (_target > 0f || _active) enabled = true;
        }

        private void LateUpdate()
        {
            try { Step(); }
            catch (Exception e)
            {
                // Never leave a stick hidden behind a copy that could not be drawn.
                _failed = true;
                Deactivate();
                enabled = false;
                PluginCore.LogError("StickFlex: drawing the visible flex failed and is off for this stick: " + e);
            }
        }

        private void Step()
        {
            if (_failed || _stick == null) { enabled = false; return; }

            if (_target > 0f && Time.unscaledTime - _heardAt > SILENCE_SECONDS) _target = 0f;

            float dt = Mathf.Min(Time.deltaTime, 0.05f);
            if (dt > 0f)
            {
                // Going further out is loading; anything else is the shaft coming back.
                bool loading = _target > 0f && _target >= _bend;
                float rate = loading ? LOAD_RATE : RELEASE_RATE;
                float damping = loading ? 1f : RELEASE_DAMPING;

                int steps = Mathf.Max(1, Mathf.CeilToInt(dt / MAX_SPRING_STEP));
                float h = dt / steps;
                for (int i = 0; i < steps; i++)
                {
                    float acceleration = rate * rate * (_target - _bend) - 2f * damping * rate * _speed;
                    _speed += acceleration * h;
                    _bend += _speed * h;
                }
                _bend = Mathf.Clamp(_bend, -MAX_BEND, MAX_BEND);

                if (_sideTarget != Vector3.zero)
                {
                    Vector3 side = Vector3.Lerp(_side, _sideTarget, 1f - Mathf.Exp(-SIDE_FOLLOW_RATE * dt));
                    // Turning straight through the opposite side passes through nothing.
                    _side = side.sqrMagnitude > 0.0001f ? side.normalized : _sideTarget;
                }
            }

            if (_target <= 0f && Mathf.Abs(_bend) < REST_BEND && Mathf.Abs(_speed) < REST_SPEED)
            {
                _bend = 0f;
                _speed = 0f;
                Deactivate();
                enabled = false;
                return;
            }

            if (!_active) Activate();
            Draw();
        }

        private void OnDisable()
        {
            // Covers the stick being switched off mid-bow; a normal stop has done this.
            Deactivate();
        }

        private void OnDestroy()
        {
            Deactivate();
            for (int i = 0; i < _proxies.Count; i++)
            {
                Proxy proxy = _proxies[i];
                if (proxy.Mesh != null) Destroy(proxy.Mesh);
                if (proxy.Object != null) Destroy(proxy.Object);
            }
            _proxies.Clear();
        }

        // ── copies ──────────────────────────────────────────────────────────

        /// <summary>
        /// Hides every renderer that shows part of the shaft and puts its copy in its place.
        /// </summary>
        private void Activate()
        {
            _active = true;

            // The shaft's line, in the stick's own space: knob to blade.
            Vector3 top = _stick.ShaftHandleLocalPosition;
            Vector3 axis = _stick.BladeHandleLocalPosition - top;
            float length = axis.magnitude;
            if (!(length > 0.1f)) return;
            axis /= length;

            _stick.GetComponentsInChildren(false, _rendererScratch);
            for (int i = 0; i < _rendererScratch.Count; i++)
            {
                Renderer source = _rendererScratch[i];
                if (source == null || !source.enabled || source.forceRenderingOff) continue;
                if (source.GetComponent<StickFlexProxy>() != null) continue;

                MeshFilter filter = null;
                SkinnedMeshRenderer skin = source as SkinnedMeshRenderer;
                Mesh mesh;
                if (skin != null) mesh = skin.sharedMesh;
                else if (source is MeshRenderer)
                {
                    filter = source.GetComponent<MeshFilter>();
                    mesh = filter != null ? filter.sharedMesh : null;
                    // The game's own stick and tape meshes are readable (it winds the
                    // tape around them); one that is not is left as it is.
                    if (mesh != null && !mesh.isReadable) mesh = null;
                }
                else continue;   // a trail, a line, particles
                if (mesh == null || mesh.vertexCount == 0) continue;

                Proxy proxy = FindOrAddProxy(source, filter, skin);

                int signature = Signature(mesh, skin);
                if (!proxy.Built || proxy.Signature != signature)
                {
                    Build(proxy, mesh, top, axis, length);
                    proxy.Built = true;
                    proxy.Signature = signature;
                }

                // Nothing of it is on the shaft (the blade tape): leave it alone.
                if (proxy.Moved == null || proxy.Moved.Length == 0) continue;

                proxy.Renderer.sharedMaterials = source.sharedMaterials;
                proxy.Renderer.shadowCastingMode = source.shadowCastingMode;
                proxy.Renderer.receiveShadows = source.receiveShadows;
                proxy.Renderer.lightProbeUsage = source.lightProbeUsage;
                proxy.Renderer.reflectionProbeUsage = source.reflectionProbeUsage;
                proxy.Renderer.renderingLayerMask = source.renderingLayerMask;
                proxy.Object.layer = source.gameObject.layer;
                proxy.Object.SetActive(true);

                source.forceRenderingOff = true;
                proxy.HidSource = true;
                proxy.InUse = true;
            }
            _rendererScratch.Clear();
        }

        /// <summary>Shows the originals again and switches the copies off.</summary>
        private void Deactivate()
        {
            if (!_active) return;
            _active = false;

            for (int i = 0; i < _proxies.Count; i++)
            {
                Proxy proxy = _proxies[i];
                if (!proxy.InUse) continue;
                proxy.InUse = false;

                if (proxy.HidSource && proxy.Source != null) proxy.Source.forceRenderingOff = false;
                proxy.HidSource = false;
                if (proxy.Object != null) proxy.Object.SetActive(false);
            }

            // Copies of renderers that are gone (Curved Stick rebuilt its own) go too.
            for (int i = _proxies.Count - 1; i >= 0; i--)
            {
                Proxy proxy = _proxies[i];
                if (proxy.Source != null && proxy.Object != null) continue;
                if (proxy.Mesh != null) Destroy(proxy.Mesh);
                if (proxy.Object != null) Destroy(proxy.Object);
                _proxies.RemoveAt(i);
            }
        }

        private Proxy FindOrAddProxy(Renderer source, MeshFilter filter, SkinnedMeshRenderer skin)
        {
            for (int i = 0; i < _proxies.Count; i++)
                if (_proxies[i].Source == source && _proxies[i].Object != null) return _proxies[i];

            var proxy = new Proxy { Source = source, SourceFilter = filter, SourceSkin = skin };

            // A child of what it stands in for, so it has the same place, turn and scale
            // without being told, the blade's roll about the shaft included.
            proxy.Object = new GameObject("StickFlexProxy") { layer = source.gameObject.layer };
            proxy.Object.SetActive(false);
            proxy.Object.transform.SetParent(source.transform, false);
            proxy.Object.AddComponent<StickFlexProxy>();
            proxy.Filter = proxy.Object.AddComponent<MeshFilter>();
            proxy.Renderer = proxy.Object.AddComponent<MeshRenderer>();

            _proxies.Add(proxy);
            return proxy;
        }

        /// <summary>
        /// What a copy depends on: the mesh, and for a skinned one where its bones are,
        /// since that is the pose it is copied in.
        /// </summary>
        private static int Signature(Mesh mesh, SkinnedMeshRenderer skin)
        {
            unchecked
            {
                int hash = mesh.GetEntityId().GetHashCode() * 397 ^ mesh.vertexCount;
                if (skin == null) return hash;

                Transform[] bones = skin.bones;
                for (int i = 0; i < bones.Length; i++)
                {
                    Transform bone = bones[i];
                    if (bone == null) continue;
                    hash = hash * 31 + bone.localPosition.GetHashCode();
                    hash = hash * 31 + bone.localRotation.GetHashCode();
                    hash = hash * 31 + bone.localScale.GetHashCode();
                }
                return hash;
            }
        }

        // Scratch for Build: one stick is built at a time, on the main thread.
        private static readonly List<Vector3> _vertices = new List<Vector3>(4096);
        private static readonly List<Vector3> _normals = new List<Vector3>(4096);
        private static readonly List<Vector4> _tangents = new List<Vector4>(4096);
        private static readonly List<Vector2> _uv0 = new List<Vector2>(4096);
        private static readonly List<Vector2> _uv1 = new List<Vector2>(4096);
        private static readonly List<Color32> _colors = new List<Color32>(4096);
        private static readonly List<float> _along = new List<float>(4096);
        private static readonly List<int> _triangles = new List<int>(8192);
        private static readonly List<int> _output = new List<int>(16384);
        private static readonly Stack<int> _stack = new Stack<int>(64);
        private static readonly Dictionary<long, int> _midpoints = new Dictionary<long, int>(2048);
        private static readonly List<int> _moved = new List<int>(4096);
        private static readonly List<float> _weights = new List<float>(4096);

        /// <summary>
        /// Makes the copy of <paramref name="mesh"/> as its renderer is showing it now:
        /// cut finely enough along the shaft to bend, with how far each vertex moves for
        /// a bow of one.
        /// </summary>
        private void Build(Proxy proxy, Mesh mesh, Vector3 top, Vector3 axis, float length)
        {
            if (proxy.Mesh == null)
            {
                proxy.Mesh = new Mesh { name = "StickFlexMesh" };
                proxy.Mesh.MarkDynamic();
                proxy.Filter.sharedMesh = proxy.Mesh;
            }
            Mesh copy = proxy.Mesh;
            copy.Clear();

            // A skinned mesh is taken in the pose it is in, in its renderer's own space
            // (scale included, so the copy can sit under it untouched).
            Mesh read = mesh;
            Mesh baked = null;
            if (proxy.SourceSkin != null)
            {
                baked = new Mesh();
                proxy.SourceSkin.BakeMesh(baked, true);
                read = baked;
            }

            try
            {
                read.GetVertices(_vertices);
                read.GetNormals(_normals);
                read.GetTangents(_tangents);
                read.GetUVs(0, _uv0);
                read.GetUVs(1, _uv1);
                read.GetColors(_colors);
                int count = _vertices.Count;
                if (_normals.Count != count) _normals.Clear();
                if (_tangents.Count != count) _tangents.Clear();
                if (_uv0.Count != count) _uv0.Clear();
                if (_uv1.Count != count) _uv1.Clear();
                if (_colors.Count != count) _colors.Clear();

                // Where each vertex is along the shaft, 0 at the knob and 1 at the blade.
                Matrix4x4 toStick = _stick.transform.worldToLocalMatrix * proxy.Source.transform.localToWorldMatrix;
                _along.Clear();
                for (int i = 0; i < count; i++)
                    _along.Add(Vector3.Dot(toStick.MultiplyPoint3x4(_vertices[i]) - top, axis) / length);

                int subMeshes = read.subMeshCount;
                copy.subMeshCount = subMeshes;
                int budget = MAX_TRIANGLES;

                // Vertices first (cutting adds some), then the triangles of each part.
                var parts = new List<int>[subMeshes];
                for (int sub = 0; sub < subMeshes; sub++)
                {
                    if (read.GetTopology(sub) != MeshTopology.Triangles) { parts[sub] = new List<int>(); continue; }
                    read.GetTriangles(_triangles, sub);
                    Cut(_triangles, ref budget);
                    parts[sub] = new List<int>(_output);
                }

                copy.indexFormat = _vertices.Count > 65535
                    ? UnityEngine.Rendering.IndexFormat.UInt32
                    : UnityEngine.Rendering.IndexFormat.UInt16;
                copy.SetVertices(_vertices);
                if (_normals.Count > 0) copy.SetNormals(_normals);
                if (_tangents.Count > 0) copy.SetTangents(_tangents);
                if (_uv0.Count > 0) copy.SetUVs(0, _uv0);
                if (_uv1.Count > 0) copy.SetUVs(1, _uv1);
                if (_colors.Count > 0) copy.SetColors(_colors);
                for (int sub = 0; sub < subMeshes; sub++)
                    copy.SetTriangles(parts[sub], sub, false);

                // How far each vertex moves for a bow of one.
                _moved.Clear();
                _weights.Clear();
                for (int i = 0; i < _vertices.Count; i++)
                {
                    float t = _along[i];
                    if (!(t > 0f && t < 1f)) continue;

                    Vector3 inStick = toStick.MultiplyPoint3x4(_vertices[i]) - top;
                    float off = (inStick - axis * Vector3.Dot(inStick, axis)).magnitude;
                    float near = 1f - Mathf.InverseLerp(FULL_WITHIN, NONE_BEYOND, off);
                    float weight = t * t * t * t * (1f - t) * (1f - t) * (1f - t) / PROFILE_PEAK * near;
                    if (weight < 0.0005f) continue;

                    _moved.Add(i);
                    _weights.Add(weight);
                }

                proxy.Base = _vertices.ToArray();
                proxy.Work = _vertices.ToArray();
                proxy.Moved = _moved.ToArray();
                proxy.Weight = _weights.ToArray();

                // Room for the bow, so the stick is not culled when only that is on screen.
                copy.RecalculateBounds();
                Bounds bounds = copy.bounds;
                Vector3 scale = proxy.Source.transform.lossyScale;
                float smallest = Mathf.Min(Mathf.Abs(scale.x), Mathf.Abs(scale.y), Mathf.Abs(scale.z));
                bounds.Expand(2f * MAX_BEND / Mathf.Max(smallest, 0.01f));
                copy.bounds = bounds;
            }
            finally
            {
                if (baked != null) Destroy(baked);
            }
        }

        /// <summary>
        /// Cuts the triangles in <paramref name="triangles"/> along the shaft, into
        /// _output: any that spans more than SEGMENT_SHARE of it, on the part that bends,
        /// is halved across its longest run along the shaft until none does. An edge is
        /// always cut at its middle, and the middle is made once, so two triangles that
        /// share an edge still share it afterwards and no gap can open between them.
        /// </summary>
        private static void Cut(List<int> triangles, ref int budget)
        {
            _output.Clear();
            _midpoints.Clear();

            for (int i = 0; i + 2 < triangles.Count; i += 3)
            {
                _stack.Push(triangles[i + 2]);
                _stack.Push(triangles[i + 1]);
                _stack.Push(triangles[i]);

                while (_stack.Count > 0)
                {
                    int a = _stack.Pop(), b = _stack.Pop(), c = _stack.Pop();
                    float ta = _along[a], tb = _along[b], tc = _along[c];
                    float low = Mathf.Min(ta, Mathf.Min(tb, tc));
                    float high = Mathf.Max(ta, Mathf.Max(tb, tc));

                    if (budget <= 0 || high - low <= SEGMENT_SHARE || high <= 0f || low >= 1f)
                    {
                        _output.Add(a); _output.Add(b); _output.Add(c);
                        continue;
                    }

                    float ab = Mathf.Abs(ta - tb), bc = Mathf.Abs(tb - tc), ca = Mathf.Abs(tc - ta);
                    budget--;
                    if (ab >= bc && ab >= ca)
                    {
                        int m = Middle(a, b);
                        Push(a, m, c); Push(m, b, c);
                    }
                    else if (bc >= ca)
                    {
                        int m = Middle(b, c);
                        Push(a, b, m); Push(a, m, c);
                    }
                    else
                    {
                        int m = Middle(c, a);
                        Push(a, b, m); Push(m, b, c);
                    }
                }
            }
        }

        private static void Push(int a, int b, int c)
        {
            _stack.Push(c);
            _stack.Push(b);
            _stack.Push(a);
        }

        /// <summary>The vertex halfway between two others, made the first time it is asked for.</summary>
        private static int Middle(int a, int b)
        {
            long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
            if (_midpoints.TryGetValue(key, out int index)) return index;

            index = _vertices.Count;
            _vertices.Add((_vertices[a] + _vertices[b]) * 0.5f);
            _along.Add((_along[a] + _along[b]) * 0.5f);
            if (_normals.Count > 0) _normals.Add((_normals[a] + _normals[b]).normalized);
            if (_tangents.Count > 0)
            {
                Vector4 tangent = (_tangents[a] + _tangents[b]) * 0.5f;
                Vector3 direction = new Vector3(tangent.x, tangent.y, tangent.z).normalized;
                _tangents.Add(new Vector4(direction.x, direction.y, direction.z, _tangents[a].w));
            }
            if (_uv0.Count > 0) _uv0.Add((_uv0[a] + _uv0[b]) * 0.5f);
            if (_uv1.Count > 0) _uv1.Add((_uv1[a] + _uv1[b]) * 0.5f);
            if (_colors.Count > 0) _colors.Add(Color32.Lerp(_colors[a], _colors[b], 0.5f));

            _midpoints[key] = index;
            return index;
        }

        // ── every frame ─────────────────────────────────────────────────────

        private void Draw()
        {
            if (_side == Vector3.zero) return;
            Vector3 offset = _stick.transform.TransformDirection(_side) * _bend;

            for (int i = 0; i < _proxies.Count; i++)
            {
                Proxy proxy = _proxies[i];
                if (!proxy.InUse) continue;

                // What it stood in for is gone or was switched off: stop standing in.
                if (proxy.Source == null || proxy.Object == null || !proxy.Source.enabled)
                {
                    proxy.InUse = false;
                    if (proxy.HidSource && proxy.Source != null) proxy.Source.forceRenderingOff = false;
                    proxy.HidSource = false;
                    if (proxy.Object != null) proxy.Object.SetActive(false);
                    continue;
                }

                // A skin set mid-bow replaces the material, and frees the old one.
                if (proxy.Renderer.sharedMaterial != proxy.Source.sharedMaterial)
                    proxy.Renderer.sharedMaterials = proxy.Source.sharedMaterials;

                // In the copy's own space, which is its source's.
                Vector3 local = proxy.Source.transform.InverseTransformVector(offset);

                Vector3[] from = proxy.Base, to = proxy.Work;
                int[] moved = proxy.Moved;
                float[] weight = proxy.Weight;
                for (int k = 0; k < moved.Length; k++)
                {
                    int index = moved[k];
                    to[index] = from[index] + local * weight[k];
                }
                proxy.Mesh.SetVertices(to);
            }
        }
    }
}
