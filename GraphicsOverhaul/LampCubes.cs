// Static occlusion cubes for the point lights (part of the lamp shadows). The live shadows can afford only the setting's few
// lights a frame (each costs a cube's casters drawn on the CPU every frame); the rest stood under the guard, whose top-down
// height map can't tell one storey from the next or one room from another under the same roof: lamp-leak found a light under
// the bank's floor lighting the room above through it (108527 pixels at Medium, every one over 1.5 times the reference).
// So each point light near the camera gets, once, a small cube of the distances from it to the opaque scene (LampCube.shader:
// a hidden camera at the light, one face a frame, the nearest lights first), which it carries as its cookie; the deferred
// shader (DeferredShading.shader GOCubeStatic) compares each pixel's distance with it and lights only what the light sees.
// What it holds is what was at rest there when drawn (doors, parked vehicles, props included), without the characters, the
// bodies in motion, or the lamp's own small fixture; the live shadows add the movers and the soft edges for the lights that
// count most. A cube is drawn again when a body it holds moves (a door swung, a car driven off: else the cube keeps their old
// place, lamp-leak's village-close) or one it left out comes to rest, checked a few hundred bodies a frame. A light that moves
// is drawn again, and one that keeps moving keeps the guard. A light with a cookie of its own keeps it (and the guard).
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace GraphicsOverhaul
{
    internal sealed partial class LampShadows
    {
        /// <summary>Set by the plugin: the bundle's shaders (LampCube).</summary>
        public SkyFeature Sky;
        public bool CubeOn = true;   // the shader reads them (the self-test's switch: the cubes stay drawn either way)
        // Half floats (-1 / (1 + d) to about 1 cm at 20 m) with a 16-bit depth buffer: 128 a face on Low, 0.4 MB a cube (the kids'
        // 4 GB card); 256 from Medium, 1.6 MB a cube, 50 to 80 MB for the 34 to 51 cubes of the village and city views, 150 MB
        // at the cap. At 128 a texel is 20 cm at 13 m, and the read's normal offset of a texel moved a wall's edge some 5 px at
        // 30 m (lamp-leak village-close, the garage's jambs); at 256, 10 cm.
        public static int CubeRes(LampShadowQuality q) => q == LampShadowQuality.Low ? 128 : 256;
        public float CubeRadius = 100f;   // lights within this of the camera (on x and z: the game's lit square, LightReach.Edge)
        public int MaxCubes = 96;
        public float CubeBias = 0.03f, CubeNormalTexels = 1f;
        // How the shader reads a direction's texel (DeferredShading.shader GOCubeLookup): 0 as drawn; 1 each face's rows
        // flipped, 2 its columns, 3 both, 4 the top and bottom faces swapped. The self-test's: lamp-leak compares them.
        public int CubeMap = 0;
        /// <summary>The self-test's: faces drawn by the last Update, the CPU time it took, the cubes ready.</summary>
        public int LastCubeFaces { get; private set; }
        public double LastCubeMs { get; private set; }
        public int CubesReady { get; private set; }
        public double CubeMsTotal { get; private set; }
        public double CubeMsMax { get; private set; }
        public int CubeFacesTotal { get; private set; }
        private const string CubeName = "GraphicsOverhaul lamp cube";
        public static bool IsCube(Texture t) => t && t.name == CubeName;

        private sealed class Cube
        {
            public RenderTexture Rt; public int Faces, Res, Redraws; public Vector3 Pos; public bool Ready, Stale; public float DrawnAt;
            public readonly List<Renderer> Hide = new List<Renderer>();
            public readonly List<Held> Bodies = new List<Held>();   // the bodies in its reach when drawn: at rest (drawn) or moving (left out)
            public string Why;                                      // the last redraw's cause (the self-test's)
            public readonly HashSet<Rigidbody> Restless = new HashSet<Rigidbody>();   // moved again within 3 s of a redraw: left out for good
        }
        private struct Held { public Rigidbody B; public Vector3 P; public Quaternion R; public bool Moving, Restless; }
        private static bool InMotion(Rigidbody b) => !b.isKinematic && !b.IsSleeping() && (b.velocity.sqrMagnitude > 0.01f || b.angularVelocity.sqrMagnitude > 0.01f);
        private int _staleAt;   // the round robin's place in the cubes (bodies checked a frame: StaleChecks)
        public int StaleChecks = 300;
        private readonly Dictionary<Light, Cube> _cubes = new Dictionary<Light, Cube>();
        private readonly HashSet<Light> _movers = new HashSet<Light>();
        private Camera _cubeCam;
        private Vector3 _cubeAt;
        private bool _cubeAtSet;
        private int _cubeMask = ~0, _charMask = -1;
        private MeshRenderer[] _allRenderers;
        private float _allRenderersAt = -100f;
        private readonly Collider[] _overlap = new Collider[1024];
        private readonly HashSet<Rigidbody> _bodies = new HashSet<Rigidbody>();
        private readonly List<Renderer> _hiddenNow = new List<Renderer>();
        private static readonly int IdCubeCenter = Shader.PropertyToID("_GOCubeCenter"), IdLampCube = Shader.PropertyToID("_GOLampCube"),
            IdLampCubeMap = Shader.PropertyToID("_GOLampCubeMap");

        private bool CubesWanted => _quality.Value != LampShadowQuality.Off && Sky != null && Sky.LampCubeShader;

        /// <summary>From Before, on a camera the linear lighting runs on: where the cubes are wanted, and the shader's terms.</summary>
        private void CubesBefore(Camera cam)
        {
            _cubeAt = cam.transform.position;
            _cubeMask = cam.cullingMask;
            _cubeAtSet = true;
            Shader.SetGlobalVector(IdLampCube, CubeOn && CubesWanted ? new Vector4(1f, CubeBias, CubeNormalTexels, CubeRes(_quality.Value)) : Vector4.zero);
            Shader.SetGlobalFloat(IdLampCubeMap, CubeMap);
        }

        private static float Cheb(Vector3 a, Vector3 b) => Mathf.Max(Mathf.Abs(a.x - b.x), Mathf.Abs(a.z - b.z));

        /// <summary>Once a frame: drops the cubes no longer wanted and draws one face of the nearest light that needs one.</summary>
        private void UpdateCubes()
        {
            LastCubeFaces = 0;
            bool want = CubesWanted && _cubeAtSet;
            int res = CubeRes(_quality.Value);
            List<Light> gone = null;
            int ready = 0;
            foreach (var kv in _cubes)
            {
                var l = kv.Key;
                if (!want || !l || kv.Value.Res != res || Cheb(l.transform.position, _cubeAt) > 1.25f * CubeRadius) (gone ??= new List<Light>()).Add(l);
                else if (kv.Value.Ready) ready++;
            }
            if (gone != null) foreach (var l in gone) FreeCube(l);
            CubesReady = ready;
            if (!want) return;
            _movers.RemoveWhere(l => !l);
            CheckStale();

            Light next = null;
            float best = float.MaxValue;
            foreach (var l in _points)
            {
                if (!l || !l.isActiveAndEnabled || l.intensity <= 0f || _movers.Contains(l)) continue;
                if (l.cookie && !IsCube(l.cookie)) continue;   // the game's own cookie
                var p = l.transform.position;
                if (Cheb(p, _cubeAt) > CubeRadius) continue;
                if (_cubes.TryGetValue(l, out var c))
                {
                    bool moved = (c.Pos - p).sqrMagnitude > 0.0025f;
                    if (c.Ready && c.Faces == 0 && !moved && !c.Stale) continue;
                    if (moved && c.Ready && Time.unscaledTime - c.DrawnAt < 3f) { FreeCube(l); _movers.Add(l); continue; }   // it keeps moving
                    if (moved) c.Faces = 0;
                }
                float d = (p - _cubeAt).sqrMagnitude;
                if (d < best) { best = d; next = l; }
            }
            if (next == null) return;
            if (!_cubes.TryGetValue(next, out var cube))
            {
                if (_cubes.Count >= MaxCubes)
                {
                    Light far = null;
                    float fd = -1f;
                    foreach (var kv in _cubes) { float d = kv.Key ? (kv.Key.transform.position - _cubeAt).sqrMagnitude : float.MaxValue; if (d > fd) { fd = d; far = kv.Key; } }
                    if ((object)far == null || fd <= best) return;
                    FreeCube(far);
                }
                _cubes[next] = cube = new Cube { Res = res };
            }
            DrawFace(next, cube);
        }

        private void DrawFace(Light l, Cube c)
        {
            long t0 = Stopwatch.GetTimestamp();
            if (!c.Rt)
            {
                c.Rt = new RenderTexture(c.Res, c.Res, 16, RenderTextureFormat.RHalf)
                {
                    dimension = TextureDimension.Cube, name = CubeName, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp,
                    useMipMap = false, autoGenerateMips = false, hideFlags = HideFlags.HideAndDontSave
                };
                c.Rt.Create();
            }
            var p = l.transform.position;
            float reach = l.range * Mathf.Max(1f, GuardReach) * 1.05f;   // Update: the game's range (the reach stretches it per camera)
            if (c.Faces == 0)
            {
                c.Pos = p;
                if (c.Ready) c.Redraws++;
                c.Stale = false;
                GatherHidden(l, p, reach, c);
            }
            if (!_cubeCam)
            {
                var go = new GameObject("GraphicsOverhaul lamp cubes") { hideFlags = HideFlags.HideAndDontSave };
                _cubeCam = go.AddComponent<Camera>();
                _cubeCam.enabled = false;
                _cubeCam.renderingPath = RenderingPath.Forward;
                _cubeCam.allowHDR = false;
                _cubeCam.allowMSAA = false;
                _cubeCam.useOcclusionCulling = false;
                _cubeCam.depthTextureMode = DepthTextureMode.None;
                _cubeCam.clearFlags = CameraClearFlags.SolidColor;
                _cubeCam.backgroundColor = Color.clear;   // 0: nothing there
            }
            if (_charMask == -1)
            {
                _charMask = 0;
                foreach (var ln in new[] { "Player", "Ragdoll", "Character" }) { int n = LayerMask.NameToLayer(ln); if (n >= 0) _charMask |= 1 << n; }
            }
            var cc = _cubeCam;
            cc.transform.SetPositionAndRotation(p, Quaternion.identity);
            cc.nearClipPlane = 0.05f;
            cc.farClipPlane = Mathf.Max(1f, reach);
            cc.cullingMask = _cubeMask & ~_charMask;
            Shader.SetGlobalVector(IdCubeCenter, p);
            float sd = QualitySettings.shadowDistance;
            try
            {
                QualitySettings.shadowDistance = 0f;   // no shadow maps for this render
                foreach (var r in c.Hide) if (r && r.enabled && !r.forceRenderingOff) { r.forceRenderingOff = true; _hiddenNow.Add(r); }
                cc.SetReplacementShader(Sky.LampCubeShader, "RenderType");
                cc.RenderToCubemap(c.Rt, 1 << c.Faces);
            }
            finally
            {
                QualitySettings.shadowDistance = sd;
                foreach (var r in _hiddenNow) if (r) r.forceRenderingOff = false;
                _hiddenNow.Clear();
            }
            c.Faces++;
            LastCubeFaces++;
            if (c.Faces >= 6)
            {
                c.Faces = 0;
                c.Ready = true;
                c.DrawnAt = Time.unscaledTime;
                l.cookie = c.Rt;
            }
            LastCubeMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            CubeMsTotal += LastCubeMs;
            CubeMsMax = System.Math.Max(CubeMsMax, LastCubeMs);
            CubeFacesTotal++;
        }

        /// <summary>What a light's cube leaves out: its own small fixture (as lamp-leak's reference: a mesh under 2 m within
        /// 0.3 m of it) and the bodies that move within its reach.</summary>
        private void GatherHidden(Light l, Vector3 p, float reach, Cube c)
        {
            var hide = c.Hide;
            var bodies = c.Bodies;
            hide.Clear();
            bodies.Clear();
            if (Time.unscaledTime - _allRenderersAt > 5f || _allRenderers == null)
            {
                _allRenderersAt = Time.unscaledTime;
                _allRenderers = Object.FindObjectsByType<MeshRenderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            }
            foreach (var r in _allRenderers)
            {
                if (!r) continue;
                var b = r.bounds;
                float d2 = b.SqrDistance(p);
                if (d2 < 0.09f && Mathf.Max(b.size.x, Mathf.Max(b.size.y, b.size.z)) < 2f) { hide.Add(r); continue; }
                // As the reference (and Unity's casters, LampLeak.cs LkRefPrep): a renderer whose every material draws at the
                // transparent queue casts nothing, whatever its RenderType (the jelly lamps' shells, tagged Opaque, enclosed their
                // own light in the cube).
                if (d2 > reach * reach) continue;
                bool solid = false;
                foreach (var m in r.sharedMaterials) if (m && m.renderQueue < 2500) { solid = true; break; }
                if (!solid) hide.Add(r);
            }
            _bodies.Clear();
            int n = Physics.OverlapSphereNonAlloc(p, reach, _overlap, ~0, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < n; i++)
            {
                var rb = _overlap[i] ? _overlap[i].attachedRigidbody : null;
                if (!rb || !_bodies.Add(rb)) continue;
                bool restless = c.Restless.Contains(rb), moving = restless || InMotion(rb);
                bodies.Add(new Held { B = rb, P = rb.position, R = rb.rotation, Moving = moving, Restless = restless });
                if (moving) hide.AddRange(rb.GetComponentsInChildren<Renderer>());
            }
        }

        /// <summary>The self-test's: what a light's cube leaves out (the renderers it hid; the light's shadow casters in its reach that
        /// the replacement shader doesn't draw, for their RenderType, or its camera doesn't, for their layer), biggest first.</summary>
        public string CubeCensus(Light l)
        {
            if (!l || !_cubes.TryGetValue(l, out var c)) return "no cube";
            var p = l.transform.position;
            float reach = l.range * Mathf.Max(1f, GuardReach) * 1.05f;
            var drawn = new HashSet<string> { "Opaque", "TransparentCutout", "TreeOpaque", "TreeBark", "TreeLeaf", "TreeTransparentCutout" };
            int mask = _cubeMask & ~_charMask;
            var tags = new Dictionary<string, int>();
            var tagMiss = new List<KeyValuePair<float, string>>();
            var layerMiss = new List<KeyValuePair<float, string>>();
            int casters = 0;
            foreach (var r in Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
            {
                if (!r || !r.enabled || r.shadowCastingMode == ShadowCastingMode.Off || !(r is MeshRenderer || r is SkinnedMeshRenderer)) continue;
                var b = r.bounds;
                if (b.SqrDistance(p) > reach * reach || (l.cullingMask & (1 << r.gameObject.layer)) == 0) continue;
                casters++;
                float sz = b.size.magnitude;
                if ((mask & (1 << r.gameObject.layer)) == 0)
                {
                    layerMiss.Add(new KeyValuePair<float, string>(sz, $"'{r.name}' layer {LayerMask.LayerToName(r.gameObject.layer)} {sz:0.0} m"));
                    continue;
                }
                foreach (var m in r.sharedMaterials)
                {
                    if (!m) continue;
                    string t = m.GetTag("RenderType", false, "");
                    tags[t] = tags.TryGetValue(t, out int k) ? k + 1 : 1;
                    if (!drawn.Contains(t))
                        tagMiss.Add(new KeyValuePair<float, string>(sz, $"'{r.name}' '{(m.shader ? m.shader.name : "?")}' '{t}' queue {m.renderQueue} {sz:0.0} m {(c.Hide.Contains(r) ? "(hidden)" : "")}"));
                }
            }
            string Top(List<KeyValuePair<float, string>> xs) => string.Join(", ", xs.OrderByDescending(x => x.Key).Take(6).Select(x => x.Value));
            var hid = new List<string>();
            foreach (var r in c.Hide) if (r) hid.Add($"'{r.name}' {r.bounds.size.magnitude:0.0} m{(r.GetComponentInParent<Rigidbody>() ? " (a body)" : "")}");
            var held = new List<string>();
            foreach (var h in c.Bodies)
                if (h.B) held.Add($"'{h.B.name}'{(h.B.isKinematic ? " kinematic" : "")}{(h.Restless ? " restless" : h.Moving ? " left out, moving" : "")} moved {(h.B.position - h.P).magnitude:0.00} m {Quaternion.Angle(h.B.rotation, h.R):0} deg");
            var tagList = new List<string>();
            foreach (var kv in tags) tagList.Add($"'{kv.Key}' {kv.Value}");
            return $"{casters} casters in its reach {reach:0.#} m; drawn {Time.unscaledTime - c.DrawnAt:0} s ago, {c.Redraws} redraws (last: {c.Why ?? "none"}); " +
                   $"bodies {c.Bodies.Count} ({string.Join(", ", held.GetRange(0, Mathf.Min(10, held.Count)))}); hidden {c.Hide.Count} ({string.Join(", ", hid.GetRange(0, Mathf.Min(8, hid.Count)))}); " +
                   $"materials by RenderType: {string.Join(", ", tagList)}; not drawn for their RenderType: {tagMiss.Count} ({Top(tagMiss)}); " +
                   $"for their layer: {layerMiss.Count} ({Top(layerMiss)})";
        }

        /// <summary>A few hundred bodies a frame, round the cubes in turn: a cube whose held body moved (2 cm, 2 degrees) or whose
        /// left-out body came to rest is drawn again.</summary>
        private void CheckStale()
        {
            if (_cubes.Count == 0) return;
            if (_staleList.Count != _cubes.Count || _staleList.Exists(x => !_cubes.ContainsKey(x))) { _staleList.Clear(); _staleList.AddRange(_cubes.Keys); }
            int budget = StaleChecks, n = _staleList.Count;
            for (int k = 0; k < n && budget > 0; k++)
            {
                _staleAt = (_staleAt + 1) % n;
                var l = _staleList[_staleAt];
                if (!l || !_cubes.TryGetValue(l, out var c) || !c.Ready || c.Faces != 0 || c.Stale) continue;
                foreach (var h in c.Bodies)
                {
                    budget--;
                    if (h.Restless) continue;
                    if (!h.B) { c.Stale = true; c.Why = "a body went away"; break; }
                    if (h.Moving ? !InMotion(h.B) : (h.B.position - h.P).sqrMagnitude > 4e-4f || Quaternion.Angle(h.B.rotation, h.R) > 2f)
                    {
                        c.Stale = true;
                        c.Why = h.Moving ? $"'{h.B.name}' came to rest" : $"'{h.B.name}' moved";
                        if (!h.Moving && Time.unscaledTime - c.DrawnAt < 3f) { c.Restless.Add(h.B); c.Why += " again (left out for good)"; }
                        break;
                    }
                }
            }
        }
        private readonly List<Light> _staleList = new List<Light>();

        private void FreeCube(Light l)
        {
            if (!_cubes.TryGetValue(l, out var c)) return;
            _cubes.Remove(l);
            if (l && IsCube(l.cookie)) l.cookie = null;
            if (c.Rt) { c.Rt.Release(); Object.Destroy(c.Rt); }
        }

        private void DisposeCubes()
        {
            foreach (var l in new List<Light>(_cubes.Keys)) FreeCube(l);
            Shader.SetGlobalVector(IdLampCube, Vector4.zero);
            if (_cubeCam) Object.Destroy(_cubeCam.gameObject);
        }
    }
}
