// FireControl GraphicsOverride – Graphics 4.3 – weltfester Regen, Dachabschirmung und echte Bodenaufpralle, Regenpartikel, Shader-Fehlerkorrektur (Unity 2023.2 / BepInEx 6 Mono)
// Das aktive PostProcessVolume.profile (Laufzeit-Kopie) wird angepasst.
// Originalprofil, vorhandene Materialien und Kamera bleiben unberuehrt.
// FireControl-Menue = Original / Realistisch / Cinematic; F10 = Diagnose.
#pragma warning disable CS8600, CS8602, CS8603, CS8604, CS8618, CS8625

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Unity.Mono;
using HarmonyLib;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace Notruf112ModMenu
{
    // This renderer is deliberately independent of the game's PostProcess stack.
    // One mesh draw per rain depth layer, one per ground impact layer. No per-drop GameObjects.
    public sealed class FCGraphicsRainRenderer : MonoBehaviour
    {
        private struct Drop
        {
            public Vector3 WorldPosition;
            public float Speed, Width, Length, Alpha, Seed;
            public float NextSkyCheck;
            public float TopSurfaceY;
            public bool SkyOpen;
        }
        private struct Impact
        {
            public Vector3 Position, Normal;
            public float Age, Lifetime, Size, Seed;
        }
        private const int NearDrops = 1050;
        private const int FarDrops = 1550;
        private const int MaxImpacts = 240;
        // World-space rain volumes; particles keep their world position while the camera moves.
        private const float NearRadius = 26f;
        private const float FarRadius = 55f;
        private const float SkyTestHeight = 115f;
        private const float ImmediateSkyRadius = 9f;
        private const float ShelterClearance = 0.22f;
        private float nextCameraShelterCheck;
        private bool cameraSheltered;
        private bool fieldInitialized;
        private Vector3 lastFieldCenter;
        private readonly Drop[] near = new Drop[NearDrops];
        private readonly Drop[] far = new Drop[FarDrops];
        private readonly Impact[] impacts = new Impact[MaxImpacts];
        private int impactCursor;
        private Camera cam;
        private Vector3 wind;
        private float intensity = 1f;
        private bool covered;
        private int hour = -1;
        private float nextImpactScan;
        private Mesh nearMesh, farMesh, impactMesh;
        private Material rainMaterial, impactMaterial;
        private Texture2D rainTexture, impactTexture;
        private GameObject nearObj, farObj, impactObj;
        private readonly System.Random rng = new System.Random(74219);
        // Reuse mesh buffers to avoid allocations and GC spikes every rendered frame.
        private readonly List<Vector3> dropVerts = new List<Vector3>(FarDrops * 4);
        private readonly List<Vector2> dropUVs = new List<Vector2>(FarDrops * 4);
        private readonly List<Color32> dropColors = new List<Color32>(FarDrops * 4);
        private readonly List<int> dropTris = new List<int>(FarDrops * 6);
        private readonly List<Vector3> impactVerts = new List<Vector3>(MaxImpacts * 52);
        private readonly List<Vector2> impactUVs = new List<Vector2>(MaxImpacts * 52);
        private readonly List<Color32> impactColors = new List<Color32>(MaxImpacts * 52);
        private readonly List<int> impactTris = new List<int>(MaxImpacts * 78);
        private float Rand(float a, float b) { return a + (float)rng.NextDouble() * (b - a); }

        internal void Configure(Camera camera, Vector3 weatherWind, float amount, bool shelter, int currentHour)
        {
            cam = camera; wind = weatherWind; intensity = amount; covered = shelter; hour = currentHour;
        }
        internal void SetCameraAndWind(Camera camera, Vector3 weatherWind)
        {
            cam = camera; wind = weatherWind;
        }
        private void Awake()
        {
            rainTexture = CreateStreakTexture();
            impactTexture = CreateImpactTexture();
            Shader shader = Shader.Find("Legacy Shaders/Particles/Alpha Blended");
            if (shader == null) shader = Shader.Find("Particles/Standard Unlit");
            if (shader == null) shader = Shader.Find("Sprites/Default");
            if (shader == null) { enabled = false; return; }
            rainMaterial = CreateMaterial(shader, rainTexture, "FC4.3 Real Rain Streaks");
            impactMaterial = CreateMaterial(shader, impactTexture, "FC4.3 Rain Impacts");
            nearMesh = CreateLayer("FC4.3 Near Rain", rainMaterial, out nearObj);
            farMesh = CreateLayer("FC4.3 Far Rain", rainMaterial, out farObj);
            impactMesh = CreateLayer("FC4.3 Ground Ripples and Splashes", impactMaterial, out impactObj);
            // Drops are initialized after a real game camera is known (Configure()).
        }
        private static Material CreateMaterial(Shader shader, Texture2D texture, string label)
        {
            Material m = new Material(shader);
            m.name = label;
            if (m.HasProperty("_MainTex")) m.SetTexture("_MainTex", texture);
            if (m.HasProperty("_Color")) m.SetColor("_Color", Color.white);
            if (m.HasProperty("_Mode")) m.SetFloat("_Mode", 2f);
            if (m.HasProperty("_SrcBlend")) m.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            if (m.HasProperty("_DstBlend")) m.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            if (m.HasProperty("_ZWrite")) m.SetInt("_ZWrite", 0);
            m.EnableKeyword("_ALPHABLEND_ON");
            m.renderQueue = 3000;
            return m;
        }
        private Mesh CreateLayer(string label, Material mat, out GameObject obj)
        {
            obj = new GameObject(label);
            obj.transform.SetParent(transform, false);
            MeshFilter filter = obj.AddComponent<MeshFilter>();
            MeshRenderer renderer = obj.AddComponent<MeshRenderer>();
            Mesh mesh = new Mesh(); mesh.name = label; mesh.MarkDynamic();
            mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            filter.sharedMesh = mesh;
            renderer.sharedMaterial = mat;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            return mesh;
        }
        private static Texture2D CreateStreakTexture()
        {
            Texture2D t = new Texture2D(32, 128, TextureFormat.RGBA32, false);
            t.wrapMode = TextureWrapMode.Clamp; t.filterMode = FilterMode.Bilinear;
            for (int y = 0; y < 128; y++) for (int x = 0; x < 32; x++)
            {
                float across = ((x + 0.5f) - 16f) / 16f;
                float length = (y + 0.5f) / 128f;
                float softEdge = Mathf.Exp(-across * across * 8.0f);
                float softEnds = Mathf.Pow(Mathf.Sin(length * Mathf.PI), 0.58f);
                float brightCore = 0.66f + 0.34f * Mathf.Exp(-across * across * 22f);
                t.SetPixel(x, y, new Color(1f, 1f, 1f, softEdge * softEnds * brightCore));
            }
            t.Apply(false, true); return t;
        }
        private static Texture2D CreateImpactTexture()
        {
            Texture2D t = new Texture2D(16, 16, TextureFormat.RGBA32, false);
            t.wrapMode = TextureWrapMode.Clamp; t.filterMode = FilterMode.Bilinear;
            // Solid texture: shape/softness of impact rings is encoded in per-vertex alpha.
            for (int y = 0; y < 16; y++) for (int x = 0; x < 16; x++)
                t.SetPixel(x, y, new Color(1f, 1f, 1f, 1f));
            t.Apply(false, true); return t;
        }
        private Drop CreateDrop(bool distant, bool spawnAtTop = false)
        {
            // A uniform distribution on the ground plane, NOT camera-relative billboards.
            // Spawn in a broad world-space cylinder that is gently streamed as the player moves.
            float radius = distant ? FarRadius : NearRadius;
            float r = Mathf.Sqrt(Rand(0f, 1f)) * radius;
            float angle = Rand(0f, Mathf.PI * 2f);
            Vector3 position = cam.transform.position +
                new Vector3(Mathf.Cos(angle) * r, 0f, Mathf.Sin(angle) * r);
            position.y += spawnAtTop ? Rand(10.5f, 15.5f) : Rand(-7f, 15.5f);
            Drop d = new Drop();
            d.WorldPosition = position;
            d.Speed = Rand(13f, 23f);
            d.Width = distant ? Rand(0.012f, 0.027f) : Rand(0.016f, 0.036f);
            d.Length = distant ? Rand(0.24f, 0.48f) : Rand(0.30f, 0.72f);
            d.Alpha = distant ? Rand(0.18f, 0.34f) : Rand(0.40f, 0.67f);
            d.Seed = Rand(0f, 6.28f);
            d.NextSkyCheck = Time.time;
            d.SkyOpen = false;
            d.TopSurfaceY = float.PositiveInfinity;
            return d;
        }
        // Shoot DOWN from the sky: upward raycasts initiated inside cabins/rooms
        // cannot reliably detect enclosing roof colliders. At any (x,z), the
        // uppermost solid surface is the rain cutoff height for that column.
        private static float GetTopSurfaceY(Vector3 worldPoint)
        {
            RaycastHit hit;
            Vector3 start = worldPoint + Vector3.up * SkyTestHeight;
            if (Physics.Raycast(start, Vector3.down, out hit, SkyTestHeight * 2f,
                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                return hit.point.y;
            return float.NegativeInfinity;
        }

        private static bool HasOpenSky(Vector3 worldPoint)
        {
            return worldPoint.y > GetTopSurfaceY(worldPoint) + ShelterClearance;
        }

        private void RefreshCameraShelter(Vector3 position)
        {
            if (Time.time < nextCameraShelterCheck) return;
            nextCameraShelterCheck = Time.time + 0.085f;
            // A downward sky scan also works if the camera is already enclosed
            // by a vehicle collider (upward raycasts from inside do not).
            cameraSheltered = GetTopSurfaceY(position) > position.y + 0.25f;
        }

        private static bool ContainsAny(string name, params string[] terms)
        {
            foreach (string term in terms)
                if (name.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        // Ripples MUST be on static terrain, streets or pavement only. Do not
        // accept arbitrary broad, thin meshes: roofs and vehicle body panels
        // frequently satisfy those size tests. If a surface is unknown, prefer
        // no ripple over an incorrect ripple on a prop or car.
        private static bool IsGroundImpactSurface(Collider collider, RaycastHit hit)
        {
            if (collider == null || hit.normal.y < 0.78f) return false;
            if (collider.attachedRigidbody != null) return false;
            if (collider is TerrainCollider) return true;

            bool namedGround = false;
            bool forbidden = false;
            Transform current = collider.transform;
            int depth = 0;
            while (current != null && depth++ < 12)
            {
                string n = current.name;
                if (ContainsAny(n, "vehicle", "veh_", "_veh", "car_", "_car", "car(",
                    "police", "polizei", "pol_", "_pol", "rtw", "ktw", "nef", "dlk",
                    "hlf", "lf24", "tlf", "ambulance", "firetruck", "truck", "bus",
                    "feuerwehr", "motorhood", "bonnet", "windshield", "windscreen",
                    "spoiler", "trunk", "kofferraum", "roof", "dach", "door", "tuer",
                    "mirror", "spiegel", "furniture", "container", "dumpster", "table",
                    "bench", "chair", "garage_door", "trafficlight", "traffic_light",
                    "lamppost", "lamp_post", "prop", "building", "house",
                    "haus", "ceiling", "decke", "interior", "indoor"))
                    forbidden = true;
                if (ContainsAny(n, "road", "street", "asphalt", "terrain", "ground",
                    "pavement", "sidewalk", "footpath", "walkway", "side_walk",
                    "gehweg", "strasse", "straße", "gravel", "grass", "parking",
                    "parkplatz", "tarmac", "landscape", "fahrbahn"))
                    namedGround = true;
                current = current.parent;
            }
            if (forbidden) return false;
            if (namedGround) return true;

            // Material names identify roads even when the physics object is
            // generically named. Inspect only the hit collider's own renderer;
            // do not inherit a road material from a broad scene hierarchy.
            Renderer renderer = collider.GetComponent<Renderer>();
            if (renderer != null)
            {
                Material[] mats = renderer.sharedMaterials;
                for (int i = 0; i < mats.Length; i++)
                {
                    Material mat = mats[i];
                    if (mat == null) continue;
                    string materialName = mat.name;
                    if (ContainsAny(materialName, "asphalt", "road", "street", "pavement",
                        "sidewalk", "gehweg", "tarmac", "fahrbahn")) return true;
                }
            }
            return false;
        }

        private void InitializeField()
        {
            if (cam == null) return;
            lastFieldCenter = cam.transform.position;
            for (int i = 0; i < near.Length; i++) near[i] = CreateDrop(false);
            for (int i = 0; i < far.Length; i++) far[i] = CreateDrop(true);
            fieldInitialized = true;
        }
        private void OnEnable()
        {
            if (nearObj != null) nearObj.SetActive(true);
            if (farObj != null) farObj.SetActive(true);
            if (impactObj != null) impactObj.SetActive(true);
        }
        private void OnDisable()
        {
            if (nearObj != null) nearObj.SetActive(false);
            if (farObj != null) farObj.SetActive(false);
            if (impactObj != null) impactObj.SetActive(false);
        }
        private void LateUpdate()
        {
            if (cam == null || rainMaterial == null) return;
            if (!fieldInitialized) InitializeField();
            // Teleport / major scene movement: rebuild locally without a visible world-space
            // patch left behind. Ordinary walking does not drag the rain along with the camera.
            if ((cam.transform.position - lastFieldCenter).sqrMagnitude > 100f * 100f)
                InitializeField();
            lastFieldCenter = cam.transform.position;
            float dt = Mathf.Min(0.05f, Time.deltaTime);
            float light = (hour >= 20 || (hour >= 0 && hour < 6)) ? 0.88f : 1f;
            RenderDrops(near, nearMesh, false, dt, light);
            RenderDrops(far, farMesh, true, dt, light);
            UpdateImpacts(dt);
        }
        private static void AddQuad(List<Vector3> verts, List<Vector2> uvs, List<Color32> colors,
            List<int> triangles, Vector3 a, Vector3 b, Vector3 c, Vector3 d, Color color)
        {
            int i = verts.Count;
            verts.Add(a); verts.Add(b); verts.Add(c); verts.Add(d);
            uvs.Add(new Vector2(0, 0)); uvs.Add(new Vector2(1, 0));
            uvs.Add(new Vector2(1, 1)); uvs.Add(new Vector2(0, 1));
            Color32 cc = color;
            colors.Add(cc); colors.Add(cc); colors.Add(cc); colors.Add(cc);
            triangles.Add(i); triangles.Add(i + 2); triangles.Add(i + 1);
            triangles.Add(i); triangles.Add(i + 3); triangles.Add(i + 2);
        }
        private static void Commit(Mesh mesh, List<Vector3> verts, List<Vector2> uv,
            List<Color32> color, List<int> triangles, Vector3 center, float radius)
        {
            if (mesh == null) return;
            mesh.Clear(false);
            mesh.SetVertices(verts); mesh.SetUVs(0, uv); mesh.SetColors(color);
            mesh.SetTriangles(triangles, 0, false);
            // Stable camera-space bounds; avoid Mesh.RecalculateBounds per frame.
            mesh.bounds = new Bounds(center, Vector3.one * radius);
        }
        private void RenderDrops(Drop[] drops, Mesh mesh, bool distant, float dt, float light)
        {
            List<Vector3> verts = dropVerts; verts.Clear();
            List<Vector2> uv = dropUVs; uv.Clear();
            List<Color32> colors = dropColors; colors.Clear();
            List<int> triangles = dropTris; triangles.Clear();
            Transform ct = cam.transform;
            Vector3 side = ct.right;
            Vector3 cameraPosition = ct.position;
            RefreshCameraShelter(cameraPosition);
            float immediateSkyRadiusSq = ImmediateSkyRadius * ImmediateSkyRadius;
            float radius = distant ? FarRadius : NearRadius;
            float radiusSq = radius * radius;
            float intensityBlend = Mathf.Clamp01(intensity / 1.35f);
            for (int i = 0; i < drops.Length; i++)
            {
                Drop d = drops[i];
                // Rain falls through WORLD space, independent of player/camera rotation.
                d.WorldPosition += (Vector3.down * d.Speed + wind * 0.30f) * dt;
                Vector3 offset = d.WorldPosition - cameraPosition;
                float horizontalSq = offset.x * offset.x + offset.z * offset.z;
                if (offset.y < -7f || horizontalSq > radiusSq || offset.y > 18f)
                    d = CreateDrop(distant, true);
                // Near the player and building/vehicle edges: do an immediate
                // sky test every frame, so an entire streak cannot step through
                // a ceiling while a cached outdoor result is still in use.
                Vector3 currentOffset = d.WorldPosition - cameraPosition;
                float currentHorizontalSq = currentOffset.x * currentOffset.x + currentOffset.z * currentOffset.z;
                bool immediate = !distant && currentHorizontalSq < immediateSkyRadiusSq;
                if (immediate || Time.time >= d.NextSkyCheck)
                {
                    d.TopSurfaceY = GetTopSurfaceY(d.WorldPosition);
                    d.SkyOpen = true;
                    d.NextSkyCheck = Time.time + (distant ? Rand(0.17f, 0.28f) : Rand(0.055f, 0.10f));
                }
                drops[i] = d;
                if (!d.SkyOpen) continue;

                // Under a roof, a cabin or an overhang, hide local rain even
                // when the particular thin roof has sparse/partial colliders.
                // Rain OUTSIDE the room or car stays visible through openings.
                if (cameraSheltered && (d.WorldPosition - cameraPosition).sqrMagnitude < 2.5f * 2.5f)
                    continue;

                // Check the whole visual streak (not just its center). An
                // extra margin handles fast movement at roof edges.
                if (d.WorldPosition.y - d.Length * 0.55f <= d.TopSurfaceY + ShelterClearance)
                    continue;
                Vector3 viewDirection = d.WorldPosition - cameraPosition;
                // Geometry behind the viewer needs no mesh, leaving performance for visible rain.
                if (Vector3.Dot(ct.forward, viewDirection) < -1.0f) continue;
                Vector3 falling = (Vector3.down + wind * 0.025f).normalized;
                Vector3 halfDown = falling * (d.Length * 0.5f);
                Vector3 halfWidth = side * (d.Width * 0.5f);
                float alpha = d.Alpha * light * Mathf.Lerp(0.88f, 1.0f, intensityBlend);
                Color tint = new Color(0.73f, 0.78f, 0.81f, alpha);
                Vector3 center = d.WorldPosition;
                AddQuad(verts, uv, colors, triangles,
                    center - halfDown - halfWidth, center - halfDown + halfWidth,
                    center + halfDown + halfWidth, center + halfDown - halfWidth, tint);
            }
            Commit(mesh, verts, uv, colors, triangles, cameraPosition, distant ? 130f : 65f);
        }
        private void UpdateImpacts(float dt)
        {
            for (int i = 0; i < impacts.Length; i++)
            {
                Impact imp = impacts[i];
                imp.Age += dt;
                impacts[i] = imp;
            }
            // Continue sampling rain impact surfaces even from a vehicle camera.
            // Indoor floors are not intentionally spawned: raycasts begin above scene surfaces.
            if (Time.time >= nextImpactScan)
            {
                nextImpactScan = Time.time + 0.065f;
                // Raycasts land on the *actual* road/terrain/roof/vehicle surface.
                Transform ct = cam.transform;
                Vector3 fwd = Vector3.ProjectOnPlane(ct.forward, Vector3.up).normalized;
                if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.forward;
                Vector3 right = Vector3.Cross(Vector3.up, fwd).normalized;
                for (int i = 0; i < 18; i++)
                {
                    float distance = Rand(1.8f, 20f);
                    float lateral = Rand(-0.72f, 0.72f) * distance;
                    Vector3 origin = ct.position + fwd * distance + right * lateral + Vector3.up * 8f;
                    RaycastHit hit;
                    if (!Physics.Raycast(origin, Vector3.down, out hit, 28f, ~0, QueryTriggerInteraction.Ignore)) continue;
                    // Only outdoor road/terrain/pavement may receive ripple rings.
                    // A car roof or other object is never a valid impact surface.
                    if (!IsGroundImpactSurface(hit.collider, hit)) continue;
                    // The downward scan starts above all occluding geometry, so
                    // sheltered indoor floors also fail this check.
                    if (!HasOpenSky(hit.point + Vector3.up * 0.18f)) continue;
                    Impact imp = new Impact();
                    imp.Position = hit.point + hit.normal * 0.018f;
                    imp.Normal = hit.normal;
                    imp.Age = 0f;
                    imp.Lifetime = Rand(0.29f, 0.58f);
                    imp.Size = Rand(0.055f, 0.19f) * intensity;
                    imp.Seed = Rand(0f, 6.28f);
                    impacts[impactCursor] = imp;
                    impactCursor = (impactCursor + 1) % MaxImpacts;
                }
            }
            var verts = impactVerts; verts.Clear();
            var uv = impactUVs; uv.Clear();
            var colors = impactColors; colors.Clear();
            var tris = impactTris; tris.Clear();
            Vector3 viewRight = cam.transform.right;
            for (int i = 0; i < impacts.Length; i++)
            {
                Impact imp = impacts[i];
                if (imp.Lifetime <= 0f || imp.Age >= imp.Lifetime) continue;
                float t = Mathf.Clamp01(imp.Age / imp.Lifetime);
                Vector3 normal = imp.Normal;
                Vector3 tangent = Vector3.Cross(normal, Vector3.forward).normalized;
                if (tangent.sqrMagnitude < 0.01f) tangent = Vector3.Cross(normal, Vector3.right).normalized;
                Vector3 bitangent = Vector3.Cross(normal, tangent).normalized;
                float radius = Mathf.Lerp(0.018f, imp.Size, Mathf.Sqrt(t));
                float inner = radius * 0.78f;
                float a = (1f - t) * (1f - t) * 0.38f;
                Color tint = new Color(0.76f, 0.82f, 0.86f, a);
                for (int seg = 0; seg < 10; seg++)
                {
                    float p0 = (seg / 10f) * Mathf.PI * 2f;
                    float p1 = ((seg + 1) / 10f) * Mathf.PI * 2f;
                    Vector3 d0 = tangent * Mathf.Cos(p0) + bitangent * Mathf.Sin(p0);
                    Vector3 d1 = tangent * Mathf.Cos(p1) + bitangent * Mathf.Sin(p1);
                    AddQuad(verts, uv, colors, tris,
                        imp.Position + d0 * inner, imp.Position + d1 * inner,
                        imp.Position + d1 * radius, imp.Position + d0 * radius, tint);
                }
                // Tiny rising water needles at the earliest stages of the collision.
                if (t < 0.43f)
                {
                    float height = (0.045f + imp.Size * 0.65f) * Mathf.Sin(t / 0.43f * Mathf.PI);
                    float alpha = (1f - t / 0.43f) * 0.58f;
                    for (int j = 0; j < 3; j++)
                    {
                        float angle = imp.Seed + j * 2.094f;
                        Vector3 direction = tangent * Mathf.Cos(angle) + bitangent * Mathf.Sin(angle);
                        Vector3 bottom = imp.Position + direction * (0.015f + j * 0.007f);
                        Vector3 top = bottom + normal * height + direction * (height * 0.42f);
                        Vector3 halfWidth = viewRight * 0.0045f;
                        AddQuad(verts, uv, colors, tris,
                            bottom - halfWidth, bottom + halfWidth,
                            top + halfWidth, top - halfWidth,
                            new Color(0.75f, 0.81f, 0.85f, alpha));
                    }
                }
            }
            Commit(impactMesh, verts, uv, colors, tris, cam.transform.position, 70f);
        }
        private void OnDestroy()
        {
            if (nearMesh != null) Destroy(nearMesh);
            if (farMesh != null) Destroy(farMesh);
            if (impactMesh != null) Destroy(impactMesh);
            if (rainMaterial != null) Destroy(rainMaterial);
            if (impactMaterial != null) Destroy(impactMaterial);
            if (rainTexture != null) Destroy(rainTexture);
            if (impactTexture != null) Destroy(impactTexture);
        }
    }

    [BepInPlugin("de.notruf112.firecontrol.graphicsdiagnostics", "FireControl Graphics Override", "4.3.0")]
    public sealed class FCGraphicsOverrideDiagnostics : BaseUnityPlugin
    {
        // Keine neue Abhaengigkeit auf Unity.Postprocessing.Runtime.dll erforderlich:
        // Die bereits vorhandenen Spielklassen werden ausschliesslich ueber Reflection angesprochen.
        private enum GraphicsPreset { Original, Realistisch, Cinematic }
        private GraphicsPreset graphicsPreset = GraphicsPreset.Realistisch;

        // Menuesteuerung durch die bestehende ModMenu-Instanz, ohne F9-Hotkey.
        private static FCGraphicsOverrideDiagnostics instance;
        private Harmony settingsHarmony;
        private const string ProfileKey = "graphicsProfile";
        private float nextSettingsRepair;
        private string SettingsPath => Path.Combine(Paths.ConfigPath, "FireControl", "Einstellungen.json");

        // 0=Original, 1=Realistisch, 2=Cinematic.
        public static int ActiveProfile => instance == null ? 1 : (int)instance.graphicsPreset;
        public static bool Ready => instance != null;

        public static bool SelectProfile(int index)
        {
            if (instance == null || index < 0 || index > 2) return false;
            try
            {
                if ((int)instance.graphicsPreset != index)
                {
                    instance.graphicsPreset = (GraphicsPreset)index;
                    instance.ApplySelectedGraphicsPreset();
                    instance.UpdateMaterialEffects(true);
                    instance.UpdateEnvironmentGraphics();
                    instance.UpdateWeatherParticles();
                }
                instance.PersistProfile();
                instance.Logger.LogInfo("[FC GRAPHICS] Menueauswahl: " + instance.graphicsPreset);
                return true;
            }
            catch (Exception ex)
            {
                instance.Logger.LogError("[FC GRAPHICS] Profilwechsel fehlgeschlagen: " + ex);
                return false;
            }
        }

        private static void AfterMainSettingsSaved()
        {
            // Der Hauptmod serialisiert nur ihm bekannte Felder. Darum wird der
            // zusaetzliche Grafikprofilwert nach jeder normalen Speicherung
            // wieder hinzugefuegt. Alle anderen Einstellungen bleiben erhalten.
            if (instance != null) instance.PersistProfile();
        }

        private void InstallSettingsSaveHook()
        {
            try
            {
                MethodInfo save = AccessTools.Method(typeof(ModMenu), "SaveAllSettings", new[] { typeof(bool) });
                if (save == null)
                {
                    Logger.LogWarning("[FC GRAPHICS] SaveAllSettings-Hook nicht gefunden; automatische Sicherung bleibt aktiv.");
                    return;
                }
                settingsHarmony = new Harmony("de.notruf112.firecontrol.graphics-profile-settings");
                settingsHarmony.Patch(save, postfix: new HarmonyMethod(typeof(FCGraphicsOverrideDiagnostics), nameof(AfterMainSettingsSaved)));
            }
            catch (Exception ex)
            {
                Logger.LogWarning("[FC GRAPHICS] Einstellungen-Hook nicht verfuegbar: " + ex.Message);
            }
        }

        private void LoadPreset()
        {
            graphicsPreset = GraphicsPreset.Realistisch;
            try
            {
                if (!File.Exists(SettingsPath)) return;
                string data = File.ReadAllText(SettingsPath);
                Match match = Regex.Match(data, "\"" + ProfileKey + "\"\\s*:\\s*([012])", RegexOptions.IgnoreCase);
                if (match.Success && int.TryParse(match.Groups[1].Value, out int value))
                    graphicsPreset = (GraphicsPreset)value;
            }
            catch (Exception ex)
            {
                Logger.LogWarning("[FC GRAPHICS] Profil konnte nicht geladen werden: " + ex.Message);
            }
        }

        private void PersistProfile()
        {
            try
            {
                if (!File.Exists(SettingsPath))
                {
                    // Erst den normalen Hauptmod seine vollstaendige
                    // Konfiguration erzeugen lassen, keine leere Teil-JSON.
                    ModMenu main = UnityEngine.Object.FindFirstObjectByType<ModMenu>();
                    MethodInfo save = AccessTools.Method(typeof(ModMenu), "SaveAllSettings", new[] { typeof(bool) });
                    if (main != null && save != null) save.Invoke(main, new object[] { true });
                }
                if (!File.Exists(SettingsPath)) return;
                string json = File.ReadAllText(SettingsPath);
                Match existing = Regex.Match(json, "\"" + ProfileKey + "\"\\s*:\\s*[012]", RegexOptions.IgnoreCase);
                string value = "\"" + ProfileKey + "\":" + (int)graphicsPreset;
                if (existing.Success)
                {
                    if (existing.Value == value) return;
                    json = json.Substring(0, existing.Index) + value + json.Substring(existing.Index + existing.Length);
                }
                else
                {
                    int closing = json.LastIndexOf('}');
                    if (closing < 0) return;
                    bool hasFields = json.Substring(0, closing).TrimEnd().EndsWith("{") == false;
                    json = json.Insert(closing, (hasFields ? "," : "") + value);
                }
                // Schreibt nur bei einer echten Aenderung und bewahrt alle
                // anderen JSON-Felder. Eigene temp-Datei vermeidet .tmp des Mods.
                string temp = SettingsPath + ".graphics.tmp";
                File.WriteAllText(temp, json, new UTF8Encoding(false));
                File.Copy(temp, SettingsPath, true);
                File.Delete(temp);
            }
            catch (Exception ex)
            {
                Logger.LogWarning("[FC GRAPHICS] Grafikprofil konnte nicht gespeichert werden: " + ex.Message);
            }
        }
        // volume.profile gibt den bereits vom Spiel benutzten Laufzeit-Klon zurueck.
        // sharedProfile (FELD!) wird niemals veraendert.
        private Component selectedVolume;
        private UnityEngine.Object runtimePostProfile;
        private readonly List<ParameterSnapshot> originalParameters = new List<ParameterSnapshot>();
        private sealed class ParameterSnapshot
        {
            public object Parameter;
            public object Value;
            public object OverrideState;
        }
        private float nextProfileCheck;
        private bool processingApplied;
        private Coroutine running;
        private bool autoDone;
        private float nextAutoAttempt;
        private const int MaxExamples = 16;
        // Materialeffekte sind AUSSCHLIESSLICH Laufzeit-Aenderungen. Keine dauerhaften Asset-Aenderungen.
        private readonly Dictionary<Material, float> paintGlossOriginal = new Dictionary<Material, float>();
        private readonly Dictionary<Material, float> paintMetalOriginal = new Dictionary<Material, float>();
        private readonly Dictionary<Renderer, Material[]> roadOriginalSlots = new Dictionary<Renderer, Material[]>();
        private readonly Dictionary<Material, Material> wetRoadCopies = new Dictionary<Material, Material>();
        private readonly HashSet<Material> roadUnsupported = new HashSet<Material>();
        private Coroutine materialJob;
        private bool materialScanCompleted;
        private bool roadIsWet;
        private bool weatherKnown;
        private string weatherName = "unbekannt";
        private string weatherSource = "keine";
        private int paintCount;
        private int roadRendererCount;
        private int roadCopyCount;
        private float nextWeatherCheck;
        private float nextMaterialRetry;
        private const float WetRoadGloss = 0.82f;
        private const float WetRoadDarkening = 0.70f;
        private const int MaterialScanBatch = 180;
        // Graphics 3.0: physically plausible local weather rendering and adaptive grading.
        // These are runtime objects only; scenes and shared material assets are not overwritten.
        private GameObject rainEmitterObject;
        private FCGraphicsRainRenderer advancedRain;
        private GameObject rainSplashObject;
        private GameObject rainDistanceObject;
        private ParticleSystem splashParticles;
        private Material rainParticleMaterial;
        private Material splashParticleMaterial;
        private Texture2D rainParticleTexture;
        private Texture2D splashParticleTexture;
        private Camera mainWeatherCamera;
        private float nextAdaptiveUpdate;
        private float nextWindUpdate;
        private Vector3 localWind;
        private bool weatherParticlesActive;
        private bool cameraUnderCover;
        private float precipitation;
        private string adaptiveInfo = "nicht gestartet";
        private int environmentHour = -1;
        private bool environmentHourKnown;
        private float originalFogDensity;
        private bool fogCaptured;
        private bool fogModified;
        private AnisotropicFiltering originalAnisotropy;
        private bool anisotropyCaptured;
                private string rainDiagnostics = "";
        

        private void Awake()
        {
            instance = this;
            LoadPreset();
            InstallSettingsSaveHook();
            originalAnisotropy = QualitySettings.anisotropicFiltering;
            anisotropyCaptured = true;
            SceneManager.sceneLoaded += SceneLoaded;
            nextAutoAttempt = Time.unscaledTime + 15f;
            nextProfileCheck = Time.unscaledTime + 8f;
            nextWeatherCheck = Time.unscaledTime + 5f;
            nextMaterialRetry = Time.unscaledTime + 11f;
            Logger.LogInfo("[FC GRAPHICS] 4.3 geladen: Profile ausschliesslich im FireControl-Menue, Start=" + graphicsPreset + ", F10 Diagnose.");
        }

        private void SceneLoaded(Scene scene, LoadSceneMode mode)
        {
            RestoreOriginalPostProcessing();
            StopMaterialJobAndRestore();
            DestroyWeatherParticles();
            RestoreAdaptiveEnvironment();
            mainWeatherCamera = null;
            environmentHourKnown = false;
            nextAdaptiveUpdate = Time.unscaledTime + 3f;
            if (scene.name.ToLowerInvariant().Contains("menu")) return;
            autoDone = false;
            nextAutoAttempt = Time.unscaledTime + 15f;
            nextProfileCheck = Time.unscaledTime + 8f;
            nextWeatherCheck = Time.unscaledTime + 5f;
            nextMaterialRetry = Time.unscaledTime + 11f;
        }

        private void Update()
        {
            if (Time.unscaledTime >= nextSettingsRepair)
            {
                nextSettingsRepair = Time.unscaledTime + 8f;
                PersistProfile();
            }
            if (Time.unscaledTime >= nextMaterialRetry && !materialScanCompleted && materialJob == null &&
                SceneManager.GetActiveScene().name == "world_main")
            {
                nextMaterialRetry = Time.unscaledTime + 30f;
                StartMaterialScan();
            }
            if (Time.unscaledTime >= nextWeatherCheck)
            {
                nextWeatherCheck = Time.unscaledTime + 5f;
                EvaluateWeather();
                if (materialScanCompleted) UpdateMaterialEffects(false);
                UpdateWeatherParticles();
            }
            if (Time.unscaledTime >= nextAdaptiveUpdate)
            {
                nextAdaptiveUpdate = Time.unscaledTime + 2.5f;
                UpdateEnvironmentGraphics();
            }
            if (weatherParticlesActive && advancedRain != null && mainWeatherCamera != null)
                advancedRain.SetCameraAndWind(mainWeatherCamera, localWind);
            if (Time.unscaledTime >= nextProfileCheck)
            {
                // Nur bis ein Volume gefunden wurde; danach kein periodischer Scan.
                nextProfileCheck = Time.unscaledTime + (processingApplied ? 3600f : 5f);
                if (!processingApplied) ApplySelectedGraphicsPreset();
            }
            if (Input.GetKeyDown(KeyCode.F10)) StartReport("Manueller Test (F10)");
            if (!autoDone && Time.unscaledTime >= nextAutoAttempt)
            {
                autoDone = true;
                StartReport("Automatischer Szenentest");
            }
        }

        private void StartReport(string reason)
        {
            if (running != null)
            {
                Logger.LogWarning("[FC GRAPHICS] Scan laeuft bereits.");
                return;
            }
            running = StartCoroutine(Scan(reason));
        }

        private void OnDestroy()
        {
            try { settingsHarmony?.UnpatchSelf(); } catch { }
            settingsHarmony = null;
            if (ReferenceEquals(instance, this)) instance = null;
            RestoreOriginalPostProcessing();
            StopMaterialJobAndRestore();
            DestroyWeatherParticles();
            RestoreAdaptiveEnvironment();
            SceneManager.sceneLoaded -= SceneLoaded;
            if (running != null) StopCoroutine(running);
        }

        // Aenderungen ausschliesslich am aktiven Laufzeit-Profil; Originalwerte werden
        // pro Parameter gesichert und bei ORIGINAL / Szenenwechsel wiederhergestellt.
        private void ApplySelectedGraphicsPreset()
        {
            try
            {
                if (graphicsPreset == GraphicsPreset.Original)
                {
                    RestoreOriginalPostProcessing();
                    Logger.LogInfo("[FC GRAPHICS] ORIGINAL – alle gespeicherten Werte wiederhergestellt.");
                    return;
                }
                if (!processingApplied && !CaptureRuntimeProfile())
                {
                    Logger.LogWarning("[FC GRAPHICS] Aktives PostProcessVolume bzw. Laufzeit-Profil noch nicht verfuegbar. Neuer Versuch in 5 s.");
                    nextProfileCheck = Time.unscaledTime + 5f;
                    return;
                }
                IEnumerable effects = Member(runtimePostProfile, "settings") as IEnumerable;
                if (effects == null)
                {
                    Logger.LogWarning("[FC GRAPHICS] Laufzeit-Profil hat keine Effektliste.");
                    return;
                }
                bool cinematic = graphicsPreset == GraphicsPreset.Cinematic;
                int count = 0;
                foreach (object effect in effects)
                {
                    if (effect == null) continue;
                    string name = effect.GetType().Name;
                    if (name == "Bloom")
                    {
                        ApplyFloatParameter(effect, "intensity", cinematic ? 3.8f : 2.5f);
                        ApplyFloatParameter(effect, "threshold", cinematic ? 1.35f : 1.8f);
                        ApplyFloatParameter(effect, "softKnee", 0.5f);
                        count++;
                    }
                    else if (name == "AmbientOcclusion")
                    {
                        ApplyFloatParameter(effect, "intensity", cinematic ? 1.1f : 0.8f);
                        ApplyFloatParameter(effect, "radius", cinematic ? 0.35f : 0.28f);
                        count++;
                    }
                    else if (name == "ColorGrading")
                    {
                        ApplyFloatParameter(effect, "contrast", cinematic ? 20f : 10f);
                        ApplyFloatParameter(effect, "saturation", cinematic ? -6f : 2f);
                        ApplyFloatParameter(effect, "postExposure", cinematic ? 0.1f : 0.06f);
                        count++;
                    }
                }
                UpdateAdaptivePostProcessing(effects);
                Logger.LogInfo("[FC GRAPHICS] " + graphicsPreset + " | bearbeitete Gruppen=" + count +
                    " | aktive Werte: " + ActiveValues());
                if (count != 3) Logger.LogWarning("[FC GRAPHICS] Nicht alle drei Effektgruppen gefunden – pruefe Profil-Diagnose.");
            }
            catch (Exception ex)
            {
                Logger.LogError("[FC GRAPHICS] Live-Profil konnte nicht angepasst werden: " + ex);
                RestoreOriginalPostProcessing();
            }
        }

        private void ApplyFloatParameter(object effect, string name, float value)
        {
            object parameter = Member(effect, name);
            if (parameter == null) { Logger.LogWarning("[FC GRAPHICS] Parameter fehlt: " + effect.GetType().Name + "." + name); return; }
            Type type = parameter.GetType();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            FieldInfo valueField = type.GetField("value", flags);
            FieldInfo stateField = type.GetField("overrideState", flags);
            PropertyInfo valueProp = valueField == null ? type.GetProperty("value", flags) : null;
            PropertyInfo stateProp = stateField == null ? type.GetProperty("overrideState", flags) : null;
            if (valueField == null && (valueProp == null || !valueProp.CanWrite))
            {
                Logger.LogWarning("[FC GRAPHICS] value nicht schreibbar: " + name);
                return;
            }
            bool known = false;
            foreach (ParameterSnapshot item in originalParameters) if (ReferenceEquals(item.Parameter, parameter)) { known = true; break; }
            if (!known) originalParameters.Add(new ParameterSnapshot
            {
                Parameter = parameter,
                Value = Member(parameter, "value"),
                OverrideState = Member(parameter, "overrideState")
            });
            if (valueField != null) valueField.SetValue(parameter, value);
            else valueProp.SetValue(parameter, value, null);
            if (stateField != null) stateField.SetValue(parameter, true);
            else if (stateProp != null && stateProp.CanWrite) stateProp.SetValue(parameter, true, null);
        }

        private bool CaptureRuntimeProfile()
        {
            Type t = FindType("UnityEngine.Rendering.PostProcessing.PostProcessVolume");
            if (t == null) return false;
            // Profil ist in PostProcessing v2 eine Property (Laufzeit-Klon),
            // sharedProfile ist ein Feld (Original-Asset). Nicht verwechseln.
            PropertyInfo profileProperty = t.GetProperty("profile", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (profileProperty == null) return false;
            foreach (UnityEngine.Object obj in Resources.FindObjectsOfTypeAll(t))
            {
                Component volume = obj as Component;
                if (volume == null || !volume.gameObject.scene.IsValid() || !volume.gameObject.activeInHierarchy) continue;
                Behaviour behaviour = volume as Behaviour;
                if (behaviour != null && !behaviour.enabled) continue;
                // Nur Volumes, die fuer die Hauptkamera wirksam sein koennten.
                object global = Member(volume, "isGlobal");
                if (global is bool b && !b) continue;
                UnityEngine.Object profile = profileProperty.GetValue(volume, null) as UnityEngine.Object;
                if (profile == null || Member(profile, "settings") == null) continue;
                selectedVolume = volume;
                runtimePostProfile = profile;
                processingApplied = true;
                Logger.LogInfo("[FC GRAPHICS] LIVE-Profil gefunden: " + profile.name +
                    " | Volume=" + PathOf(volume.transform) + " | Original-sharedProfile=" +
                    ((Member(volume, "sharedProfile") as UnityEngine.Object)?.name ?? "null"));
                return true;
            }
            return false;
        }

        private string ActiveValues()
        {
            if (runtimePostProfile == null) return "kein Laufzeit-Profil";
            IEnumerable effects = Member(runtimePostProfile, "settings") as IEnumerable;
            if (effects == null) return "Effektliste fehlt";
            var values = new List<string>();
            foreach (object effect in effects)
            {
                if (effect == null) continue;
                string name = effect.GetType().Name;
                if (name == "Bloom" || name == "AmbientOcclusion" || name == "ColorGrading")
                {
                    string param = name == "ColorGrading" ? "contrast" : "intensity";
                    values.Add(name + "." + param + "=" + Member(Member(effect, param), "value") +
                        " (override=" + Member(Member(effect, param), "overrideState") + ")");
                }
            }
            return string.Join(" | ", values);
        }

        private void RestoreOriginalPostProcessing()
        {
            foreach (ParameterSnapshot snapshot in originalParameters)
            {
                if (snapshot.Parameter == null) continue;
                try
                {
                    Type t = snapshot.Parameter.GetType();
                    const BindingFlags f = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    FieldInfo v = t.GetField("value", f);
                    FieldInfo o = t.GetField("overrideState", f);
                    if (v != null) v.SetValue(snapshot.Parameter, snapshot.Value);
                    else t.GetProperty("value", f)?.SetValue(snapshot.Parameter, snapshot.Value, null);
                    if (o != null) o.SetValue(snapshot.Parameter, snapshot.OverrideState);
                    else t.GetProperty("overrideState", f)?.SetValue(snapshot.Parameter, snapshot.OverrideState, null);
                }
                catch (Exception ex) { Logger.LogWarning("[FC GRAPHICS] Parameter-Restore: " + ex.Message); }
            }
            originalParameters.Clear();
            runtimePostProfile = null;
            selectedVolume = null;
            processingApplied = false;
        }

        // -------------------------------------------------------------
        // MATERIALS 2.2: Keine Shader-/Renderer-Scans pro Frame.
        // Einmalige Erfassung der Szene, dann zyklisch nur Wetterstatus.
        // Alle Renderermaterial-Slots bleiben im Original-Modus wiederherstellbar.
        // -------------------------------------------------------------
        // GetFloat on Custom/ColoredVehicle / Custom/TrafficLights can produce
        // Unity errors even when HasProperty returns true. Validate shader property type.
        private static bool HasNumericShaderProperty(Material material, string property)
        {
            if (material == null || material.shader == null || !material.HasProperty(property)) return false;
            try
            {
                int count = material.shader.GetPropertyCount();
                for (int i = 0; i < count; i++)
                {
                    if (material.shader.GetPropertyName(i) != property) continue;
                    var kind = material.shader.GetPropertyType(i);
                    return kind == ShaderPropertyType.Float || kind == ShaderPropertyType.Range;
                }
            }
            catch { }
            // Uncertain shader metadata => do not read/write the parameter.
            return false;
        }

        private static bool IsPaintMaterial(Renderer renderer, Material material)
        {
            if (renderer == null || material == null || material.shader == null) return false;
            if (material.shader.name != "Standard" || !material.HasProperty("_Glossiness")) return false;
            // Nur eindeutig benannte Karosserie-Materialien. Lichter, Cockpit,
            // Beschriftungen, Radsysteme und allgemeine Stadtassets bleiben unangetastet.
            string name = material.name.Replace(" (Instance)", "").Trim().ToUpperInvariant();
            string[] valid = { "LF24", "HLF", "TLF", "TLF3000", "DLK", "ELW", "KEF", "WLF", "NEF", "RTW", "POL", "PKW" };
            bool nameMatches = false;
            foreach (string v in valid) if (name == v) { nameMatches = true; break; }
            if (!nameMatches) return false;
            string root = renderer.transform.root == null ? "" : renderer.transform.root.name.ToUpperInvariant();
            bool vehicle = false;
            foreach (string v in valid)
                if (root == v || root.StartsWith(v + "(", StringComparison.Ordinal) ||
                    root.StartsWith(v + " ", StringComparison.Ordinal)) { vehicle = true; break; }
            if (!vehicle) return false;
            string p = PathOf(renderer.transform).ToLowerInvariant();
            return !p.Contains("/wheel") && !p.Contains("/lights") &&
                   !p.Contains("/cockpit") && !p.Contains("/glass") &&
                   !p.Contains("/sprite") && !p.Contains("/interior");
        }

        private static bool IsRoadMaterial(Material material)
        {
            if (material == null || material.shader == null) return false;
            if (material.shader.name != "Custom/NewRoad") return false;
            string name = material.name.ToLowerInvariant();
            return name.StartsWith("asphalt_");
        }

        private void StartMaterialScan()
        {
            if (materialJob != null || materialScanCompleted) return;
            materialJob = StartCoroutine(ScanSceneMaterials());
        }

        private IEnumerator ScanSceneMaterials()
        {
            int foundPaint = 0;
            int foundRoad = 0;
            int inspected = 0;
            Renderer[] all = UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None);
            foreach (Renderer renderer in all)
            {
                if (renderer == null || !renderer.gameObject.scene.IsValid()) continue;
                Material[] slots;
                try { slots = renderer.sharedMaterials; }
                catch { continue; }
                bool hasRoad = false;
                foreach (Material m in slots)
                {
                    if (m == null) continue;
                    if (IsPaintMaterial(renderer, m))
                    {
                        if (!paintGlossOriginal.ContainsKey(m))
                        {
                            paintGlossOriginal[m] = m.GetFloat("_Glossiness");
                            if (HasNumericShaderProperty(m, "_Metallic")) paintMetalOriginal[m] = m.GetFloat("_Metallic");
                            foundPaint++;
                        }
                    }
                    if (IsRoadMaterial(m)) hasRoad = true;
                }
                if (hasRoad && !roadOriginalSlots.ContainsKey(renderer))
                {
                    roadOriginalSlots.Add(renderer, slots);
                    foundRoad++;
                }
                if (++inspected % MaterialScanBatch == 0) yield return null;
            }
            paintCount = foundPaint;
            roadRendererCount = foundRoad;
            materialScanCompleted = true;
            materialJob = null;
            EvaluateWeather();
            UpdateMaterialEffects(true);
            Logger.LogInfo("[FC GRAPHICS] Materialien erfasst: Lack=" + foundPaint +
                " | Strassen-Renderer=" + foundRoad + " | Wetter=" + weatherName + " (" + weatherSource + ")");
        }

        private void EvaluateWeather()
        {
            weatherKnown = false;
            weatherName = "unbekannt";
            weatherSource = "keine";
            // Erst echte Wetterinformationen des Spiels lesen, sofern eine dieser
            // Eigenschaften in der Laufzeitklasse vorhanden ist.
            Type environmentType = FindType("com.crenetic.Notruf2019.Game.EnviromentHandler");
            if (environmentType != null)
            {
                try
                {
                    foreach (UnityEngine.Object obj in Resources.FindObjectsOfTypeAll(environmentType))
                    {
                        Component c = obj as Component;
                        if (c == null || !c.gameObject.scene.IsValid()) continue;
                        foreach (string key in new [] { "CurrentWeather", "Weather", "WeatherType", "weather", "weatherType", "CurrentWeatherType" })
                        {
                            object v = Member(obj, key);
                            if (TryWeather(v, out string weather))
                            {
                                weatherName = weather;
                                weatherSource = "Spiel: EnviromentHandler." + key;
                                weatherKnown = true;
                                return;
                            }
                        }
                    }
                }
                catch (Exception ex) { Logger.LogWarning("[FC GRAPHICS] Wetter-Reflection: " + ex.Message); }
            }
            // Fallback: FireControl speichert die zuletzt aktiv gewaehlt Wetterart.
            // Nicht mit dem Wetter im Spiel gleichsetzen, wenn es anderweitig wechselt.
            try
            {
                string cfg = System.IO.Path.Combine(Paths.ConfigPath, "FireControl", "Einstellungen.json");
                if (!File.Exists(cfg)) return;
                string json = File.ReadAllText(cfg);
                var match = System.Text.RegularExpressions.Regex.Match(json,
                    @"""selectedWeather""\s*:\s*""([^""]+)""", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (match.Success && TryWeather(match.Groups[1].Value, out string weather))
                {
                    weatherName = weather;
                    weatherSource = "FireControl/Einstellungen.json (letzte manuelle Auswahl)";
                    weatherKnown = true;
                }
            }
            catch (Exception ex) { Logger.LogWarning("[FC GRAPHICS] Wetterkonfiguration: " + ex.Message); }
        }

        private static bool TryWeather(object raw, out string weather)
        {
            weather = null;
            if (raw == null) return false;
            string s = raw.ToString();
            if (string.IsNullOrWhiteSpace(s) || s.Length > 80) return false;
            string x = s.ToLowerInvariant();
            if (x.Contains("rain") || x.Contains("storm") || x.Contains("regen") || x.Contains("gewitter"))
            { weather = x.Contains("storm") || x.Contains("gewitter") ? "Storm" : "Rainy"; return true; }
            if (x.Contains("clear") || x.Contains("scattered") || x.Contains("overcast") ||
                x.Contains("sun") || x.Contains("cloud") || x.Contains("sonne") || x.Contains("bewoelk"))
            { weather = s; return true; }
            return false;
        }

        // 1) Day/night grade  2) eye adaptation  3) interior AO
        // 4) blue-light/bloom response  5) fog/haze  6) anisotropy
        // 7) rain/spray  8) camera droplets  9) enhanced material wetness
        private void UpdateEnvironmentGraphics()
        {
            if (SceneManager.GetActiveScene().name != "world_main") return;
            mainWeatherCamera = FindMainWeatherCamera();
            if (mainWeatherCamera == null) return;
            cameraUnderCover = IsCameraCovered(mainWeatherCamera);
            ReadEnvironmentClock();
            bool wetWeather = weatherKnown && (weatherName == "Rainy" || weatherName == "Storm");
            precipitation = wetWeather ? (weatherName == "Storm" ? 1f : 0.72f) : 0f;
            if (graphicsPreset == GraphicsPreset.Original)
            {
                // Restore original post-processing occurs in ApplySelectedGraphicsPreset.
                RestoreAdaptiveEnvironment();
                adaptiveInfo = "Original – kein adaptives Tuning";
                UpdateWeatherParticles();
                return;
            }
            if (!processingApplied) ApplySelectedGraphicsPreset();
            if (runtimePostProfile != null)
            {
                IEnumerable effects = Member(runtimePostProfile, "settings") as IEnumerable;
                if (effects != null) UpdateAdaptivePostProcessing(effects);
            }
            if (Time.unscaledTime > nextWindUpdate)
            {
                nextWindUpdate = Time.unscaledTime + 12f;
                localWind = new Vector3(UnityEngine.Random.Range(-2.5f, 2.5f), 0f, UnityEngine.Random.Range(-2.5f, 2.5f));
            }
            // Respect the game's dynamic weather and never permanently alter its skybox.
            if (wetWeather)
            {
                if (!fogCaptured) { originalFogDensity = RenderSettings.fogDensity; fogCaptured = true; }
                if (RenderSettings.fog)
                {
                    RenderSettings.fogDensity = Mathf.Max(originalFogDensity, weatherName == "Storm" ? 0.003f : 0.0018f);
                    fogModified = true;
                }
            }
            else if (fogModified)
            {
                RenderSettings.fogDensity = originalFogDensity;
                fogModified = false; fogCaptured = false;
            }
            // Do not modify textures or quality level; a modest anisotropic filtering upgrade.
            if (anisotropyCaptured && QualitySettings.anisotropicFiltering == AnisotropicFiltering.Disable)
                QualitySettings.anisotropicFiltering = AnisotropicFiltering.Enable;
            adaptiveInfo = "Stunde=" + (environmentHourKnown ? environmentHour.ToString() : "unbekannt") +
                " | bedeckt=" + cameraUnderCover + " | Wetter=" + weatherName +
                " | Intensitaet=" + precipitation.ToString("0.00") + " | Wind=" + localWind;
            UpdateWeatherParticles();
        }

        private Camera FindMainWeatherCamera()
        {
            Camera candidate = Camera.main;
            if (candidate != null && candidate.isActiveAndEnabled && candidate.targetTexture == null) return candidate;
            Camera[] cameras = UnityEngine.Object.FindObjectsByType<Camera>(FindObjectsSortMode.None);
            foreach (Camera cam in cameras)
                if (cam != null && cam.isActiveAndEnabled && cam.targetTexture == null &&
                    cam.GetComponent("GameCamera") != null) return cam;
            return candidate != null && candidate.isActiveAndEnabled ? candidate : null;
        }

        private void ReadEnvironmentClock()
        {
            environmentHourKnown = false;
            try
            {
                Type t = FindType("com.crenetic.Notruf2019.Game.EnviromentHandler");
                if (t == null) return;
                foreach (UnityEngine.Object obj in Resources.FindObjectsOfTypeAll(t))
                {
                    Component comp = obj as Component;
                    if (comp == null || !comp.gameObject.scene.IsValid()) continue;
                    object raw = Member(obj, "DateTime");
                    if (raw is DateTime dt) { environmentHour = dt.Hour; environmentHourKnown = true; return; }
                }
            }
            catch { }
        }

        private static bool IsCameraCovered(Camera cam)
        {
            if (cam == null) return true;
            // Detect roofs and shelters; skip triggers and transparent effects.
            Vector3 origin = cam.transform.position + Vector3.up * 0.2f;
            RaycastHit[] hits = Physics.RaycastAll(origin, Vector3.up, 16f, ~0, QueryTriggerInteraction.Ignore);
            foreach (RaycastHit hit in hits)
            {
                if (hit.collider == null) continue;
                string n = hit.collider.name.ToLowerInvariant();
                if (n.Contains("trigger") || n.Contains("sensor") || n.Contains("particle")) continue;
                return true;
            }
            return false;
        }

        private void UpdateAdaptivePostProcessing(IEnumerable effects)
        {
            if (graphicsPreset == GraphicsPreset.Original) return;
            bool cinema = graphicsPreset == GraphicsPreset.Cinematic;
            bool nighttime = environmentHourKnown && (environmentHour < 6 || environmentHour >= 20);
            bool evening = environmentHourKnown && ((environmentHour >= 6 && environmentHour <= 8) ||
                (environmentHour >= 17 && environmentHour <= 20));
            bool rain = weatherKnown && (weatherName == "Rainy" || weatherName == "Storm");
            foreach (object effect in effects)
            {
                if (effect == null) continue;
                switch (effect.GetType().Name)
                {
                    case "ColorGrading":
                        ApplyFloatParameter(effect, "temperature", nighttime ? -9f : (evening ? 7f : (rain ? -4f : 0f)));
                        ApplyFloatParameter(effect, "tint", rain ? -2f : 0f);
                        ApplyFloatParameter(effect, "contrast", (cinema ? 20f : 10f) + (cameraUnderCover ? 2f : 0f));
                        ApplyFloatParameter(effect, "saturation", nighttime ? (cinema ? -10f : -4f) : (cinema ? -6f : 2f));
                        ApplyFloatParameter(effect, "postExposure", nighttime ? (cameraUnderCover ? 0.18f : 0.10f) : (cinema ? 0.1f : 0.06f));
                        break;
                    case "AmbientOcclusion":
                        ApplyFloatParameter(effect, "intensity", (cinema ? 1.1f : 0.8f) + (cameraUnderCover ? 0.13f : 0f));
                        ApplyFloatParameter(effect, "radius", cameraUnderCover ? 0.35f : (cinema ? 0.35f : 0.28f));
                        break;
                    case "Bloom":
                        ApplyFloatParameter(effect, "intensity", (cinema ? 3.8f : 2.5f) + (nighttime ? 0.35f : 0f));
                        ApplyFloatParameter(effect, "threshold", nighttime ? (cinema ? 1.15f : 1.45f) : (cinema ? 1.35f : 1.8f));
                        break;
                    case "AutoExposure":
                        ApplyFloatParameter(effect, "keyValue", nighttime ? 1.12f : (cameraUnderCover ? 1.18f : 1.25f));
                        ApplyFloatParameter(effect, "speedUp", 1.4f);
                        ApplyFloatParameter(effect, "speedDown", 0.7f);
                        break;
                    case "ScreenSpaceReflections":
                        // SSR is built into the game; alter only a stable float setting.
                        ApplyFloatParameter(effect, "vignette", rain ? 0.30f : 0.45f);
                        break;
                }
            }
        }

        // Graphics 4.1 uses world-positioned procedural streak meshes, not the old
        // built-in stretched particle billboards (which looked like sparks in game).
        // Ground hits are sampled against actual world colliders by raycasts.
        private void UpdateWeatherParticles()
        {
            bool shouldRain = graphicsPreset != GraphicsPreset.Original &&
                SceneManager.GetActiveScene().name == "world_main" &&
                weatherKnown && (weatherName == "Rainy" || weatherName == "Storm");
            mainWeatherCamera = FindMainWeatherCamera();
            if (!shouldRain || mainWeatherCamera == null)
            {
                weatherParticlesActive = false;
                if (advancedRain != null) advancedRain.enabled = false;
                return;
            }
            if (advancedRain == null)
            {
                rainEmitterObject = new GameObject("FC Graphics 4.3 World Rain and Ground Impacts");
                UnityEngine.Object.DontDestroyOnLoad(rainEmitterObject);
                advancedRain = rainEmitterObject.AddComponent<FCGraphicsRainRenderer>();
            }
            cameraUnderCover = IsCameraCovered(mainWeatherCamera);
            advancedRain.enabled = true;
            advancedRain.Configure(mainWeatherCamera, localWind,
                weatherName == "Storm" ? 1.35f : 1f,
                cameraUnderCover, environmentHourKnown ? environmentHour : -1);
            weatherParticlesActive = true;
            rainDiagnostics = "4.3: engmaschige Regenabschirmung + Terrain/Strassen-Bodenaufprall";
        }

        private void DestroyWeatherParticles()
        {
            weatherParticlesActive = false;
            if (rainEmitterObject != null) Destroy(rainEmitterObject);
            if (rainDistanceObject != null) Destroy(rainDistanceObject);
            if (rainSplashObject != null) Destroy(rainSplashObject);
            if (rainParticleMaterial != null) Destroy(rainParticleMaterial);
            if (splashParticleMaterial != null) Destroy(splashParticleMaterial);
            if (rainParticleTexture != null) Destroy(rainParticleTexture);
            if (splashParticleTexture != null) Destroy(splashParticleTexture);
            advancedRain = null;
            splashParticles = null;
            rainEmitterObject = null; rainSplashObject = null; rainDistanceObject = null;
            rainParticleMaterial = null; splashParticleMaterial = null;
            rainParticleTexture = null; splashParticleTexture = null;
        }

        private void RestoreAdaptiveEnvironment()
        {
            if (fogCaptured && fogModified) RenderSettings.fogDensity = originalFogDensity;
            fogCaptured = false; fogModified = false;
            if (anisotropyCaptured) QualitySettings.anisotropicFiltering = originalAnisotropy;
        }

        private void UpdateMaterialEffects(bool forced)
        {
            if (!materialScanCompleted || materialJob != null) return;
            bool original = graphicsPreset == GraphicsPreset.Original;
            float glossBoost = graphicsPreset == GraphicsPreset.Cinematic ? 0.27f : 0.15f;
            foreach (var item in paintGlossOriginal)
            {
                if (item.Key == null) continue;
                try
                {
                    item.Key.SetFloat("_Glossiness", original ? item.Value : Mathf.Min(0.92f, item.Value + glossBoost));
                    if (paintMetalOriginal.TryGetValue(item.Key, out float metal))
                        item.Key.SetFloat("_Metallic", original ? metal : Mathf.Min(0.18f, metal + (graphicsPreset == GraphicsPreset.Cinematic ? 0.08f : 0.04f)));
                }
                catch { }
            }
            bool wantWet = !original && weatherKnown && (weatherName == "Rainy" || weatherName == "Storm");
            if (wantWet != roadIsWet && (wantWet || roadIsWet)) SetRoadWet(wantWet);
        }

        private void SetRoadWet(bool wet)
        {
            if (!wet)
            {
                foreach (var item in roadOriginalSlots)
                {
                    if (item.Key == null) continue;
                    try { item.Key.sharedMaterials = item.Value; } catch { }
                }
                foreach (Material copy in wetRoadCopies.Values) if (copy != null) Destroy(copy);
                wetRoadCopies.Clear();
                roadIsWet = false;
                roadCopyCount = 0;
                Logger.LogInfo("[FC GRAPHICS] Strassen trocken – Originalmaterialien wiederhergestellt.");
                return;
            }
            Shader standard = Shader.Find("Standard");
            if (standard == null)
            {
                Logger.LogWarning("[FC GRAPHICS] Standard-Shader fehlt – Regenstrasse unveraendert.");
                return;
            }
            int count = 0;
            foreach (var item in roadOriginalSlots)
            {
                Renderer renderer = item.Key;
                if (renderer == null) continue;
                Material[] slots = item.Value;
                var replacement = (Material[])slots.Clone();
                bool changed = false;
                for (int i = 0; i < replacement.Length; i++)
                {
                    Material original = slots[i];
                    if (!IsRoadMaterial(original)) continue;
                    if (!wetRoadCopies.TryGetValue(original, out Material copy))
                    {
                        if (roadUnsupported.Contains(original)) continue;
                        // Es muss eine Basistextur vorhanden sein; ohne _MainTex
                        // waere der Shaderwechsel zu riskant (weisse Strassen).
                        if (!original.HasProperty("_MainTex") || original.GetTexture("_MainTex") == null)
                        {
                            roadUnsupported.Add(original);
                            Logger.LogWarning("[FC GRAPHICS] Road-Shader ohne _MainTex: " + original.name);
                            continue;
                        }
                        copy = new Material(original);
                        copy.name = "FC_Wet_" + original.name;
                        copy.shader = standard;
                        copy.SetTexture("_MainTex", original.GetTexture("_MainTex"));
                        if (original.HasProperty("_Color"))
                        {
                            Color c = original.GetColor("_Color");
                            copy.SetColor("_Color", new Color(c.r * WetRoadDarkening,
                                c.g * WetRoadDarkening, c.b * WetRoadDarkening, c.a));
                        }
                        else copy.SetColor("_Color", new Color(WetRoadDarkening, WetRoadDarkening, WetRoadDarkening, 1f));
                        copy.SetFloat("_Glossiness", WetRoadGloss);
                        copy.SetFloat("_Metallic", 0.05f);
                        copy.renderQueue = 2000;
                        wetRoadCopies[original] = copy;
                    }
                    replacement[i] = copy;
                    changed = true;
                }
                if (!changed) continue;
                try { renderer.sharedMaterials = replacement; count++; } catch { }
            }
            roadIsWet = count > 0;
            roadCopyCount = wetRoadCopies.Count;
            Logger.LogInfo("[FC GRAPHICS] Regenstrasse: Renderer=" + count +
                " | Shader-Kopien=" + roadCopyCount + " | Profil=" + graphicsPreset);
        }

        private void StopMaterialJobAndRestore()
        {
            if (materialJob != null) { StopCoroutine(materialJob); materialJob = null; }
            foreach (var item in paintGlossOriginal)
                if (item.Key != null) try { item.Key.SetFloat("_Glossiness", item.Value); } catch { }
            foreach (var item in paintMetalOriginal)
                if (item.Key != null) try { item.Key.SetFloat("_Metallic", item.Value); } catch { }
            if (roadIsWet || wetRoadCopies.Count > 0) SetRoadWet(false);
            roadOriginalSlots.Clear();
            paintGlossOriginal.Clear();
            paintMetalOriginal.Clear();
            roadUnsupported.Clear();
            paintCount = roadRendererCount = roadCopyCount = 0;
            materialScanCompleted = roadIsWet = false;
        }

        private static string Safe(Func<object> getter)
        {
            try { return Convert.ToString(getter()) ?? "null"; }
            catch (Exception ex) { return "nicht verfuegbar: " + ex.GetType().Name; }
        }

        private static string PathOf(Transform t)
        {
            if (t == null) return "(null)";
            var parts = new List<string>();
            for (int depth = 0; t != null && depth < 10; t = t.parent, depth++) parts.Add(t.name);
            parts.Reverse();
            return string.Join("/", parts);
        }

        private static string TypeNames(Component[] components)
        {
            return string.Join(", ", components.Where(c => c != null).Select(c => c.GetType().Name).ToArray());
        }

        private static Type FindType(string fullName)
        {
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                try { Type t = a.GetType(fullName, false); if (t != null) return t; }
                catch { }
            }
            return null;
        }

        private static object Property(object source, string name)
        {
            if (source == null) return null;
            try
            {
                PropertyInfo p = source.GetType().GetProperty(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return p?.GetValue(source, null);
            }
            catch { return null; }
        }

        // PostProcessing Stack v2 exposes settings primarily as public fields,
        // not properties. Read both without ever creating or changing a profile.
        private static object Member(object source, string name)
        {
            if (source == null) return null;
            try
            {
                var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                Type type = source.GetType();
                PropertyInfo property = type.GetProperty(name, flags);
                if (property != null && property.GetIndexParameters().Length == 0)
                    return property.GetValue(source, null);
                FieldInfo field = type.GetField(name, flags);
                return field == null ? null : field.GetValue(source);
            }
            catch { return null; }
        }

        private static void AppendEffectDetails(StringBuilder output, object effect)
        {
            if (effect == null) return;
            Type t = effect.GetType();
            output.AppendLine("    Effekt: " + t.FullName);
            var flags = BindingFlags.Public | BindingFlags.Instance;
            int count = 0;
            foreach (FieldInfo f in t.GetFields(flags))
            {
                if (count >= 50) break;
                try
                {
                    object parameter = f.GetValue(effect);
                    if (parameter == null) continue;
                    string typeName = parameter.GetType().Name;
                    if (typeName.IndexOf("Parameter", StringComparison.OrdinalIgnoreCase) < 0 &&
                        typeName.IndexOf("Override", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    object value = Member(parameter, "value");
                    object state = Member(parameter, "overrideState");
                    string display = value == null ? "null" : value.ToString();
                    if (display != null && display.Length > 160) display = display.Substring(0, 160);
                    output.AppendLine("      " + f.Name + " = " + display + " | override=" + state);
                    count++;
                }
                catch { }
            }
            output.AppendLine("      active=" + Member(effect, "active") +
                " | enabled=" + Member(Member(effect, "enabled"), "value"));
        }

        private static void AppendPostProcessingProfile(StringBuilder output, object profile)
        {
            if (profile == null) return;
            output.AppendLine("    Profil: " + profile.GetType().Name + " " + profile);
            object collection = Member(profile, "settings") ?? Member(profile, "components");
            if (!(collection is IEnumerable sequence))
            {
                output.AppendLine("    Profil-Effektliste nicht auslesbar (field/property settings/components)");
                return;
            }
            int count = 0;
            foreach (object effect in sequence)
            {
                if (effect != null) AppendEffectDetails(output, effect);
                count++;
                if (count >= 100) break;
            }
            output.AppendLine("    Anzahl Effekte (geprueft): " + count);
        }

        private static string PipelineInfo()
        {
            try
            {
                Type settings = typeof(GraphicsSettings);
                PropertyInfo p = settings.GetProperty("currentRenderPipeline", BindingFlags.Public | BindingFlags.Static)
                    ?? settings.GetProperty("renderPipelineAsset", BindingFlags.Public | BindingFlags.Static);
                object pipeline = p?.GetValue(null, null);
                return pipeline == null ? "Built-in / keine SRP (oder nicht auslesbar)" :
                    pipeline.GetType().FullName + " | " + pipeline;
            }
            catch (Exception ex) { return "Unbekannt: " + ex.Message; }
        }

        private static string CountToText(Dictionary<string, int> d, int max)
        {
            return string.Join("\n", d.OrderByDescending(k => k.Value).Take(max)
                .Select(k => "  " + k.Value + "x " + k.Key).ToArray());
        }

        private static void Count(Dictionary<string, int> counts, string name)
        {
            if (string.IsNullOrEmpty(name)) name = "(unbekannt)";
            int n;
            counts.TryGetValue(name, out n);
            counts[name] = n + 1;
        }

        private IEnumerator Scan(string reason)
        {
            var sb = new StringBuilder(32768);
            string started = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            Logger.LogInfo("[FC GRAPHICS] Grafikdiagnose gestartet: " + reason);
            sb.AppendLine("FIRECONTROL – GRAFIKDIAGNOSE / OVERRIDE 3.1");
            sb.AppendLine("Zeit: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("Ausloeser: " + reason);
            sb.AppendLine("Laufzeit-Grafikprofil: " + graphicsPreset + " (Originalprofil wird separat gesichert)");
            sb.AppendLine();

            sb.AppendLine("=== SYSTEM, GPU UND RENDER-PIPELINE ===");
            sb.AppendLine("Unity: " + Application.unityVersion);
            sb.AppendLine("Aktive Szene: " + SceneManager.GetActiveScene().name);
            sb.AppendLine("GPU: " + SystemInfo.graphicsDeviceName);
            sb.AppendLine("GPU Vendor: " + SystemInfo.graphicsDeviceVendor);
            sb.AppendLine("Grafik-API: " + SystemInfo.graphicsDeviceType);
            sb.AppendLine("Shader Model: " + SystemInfo.graphicsShaderLevel);
            sb.AppendLine("GPU VRAM (MB): " + SystemInfo.graphicsMemorySize);
            sb.AppendLine("CPU: " + SystemInfo.processorType);
            sb.AppendLine("CPU Threads: " + SystemInfo.processorCount);
            sb.AppendLine("Aufloesung: " + Screen.width + "x" + Screen.height);
            sb.AppendLine("Pipeline: " + PipelineInfo());
            sb.AppendLine("RenderSettings: reflectionIntensity=" + RenderSettings.reflectionIntensity +
                " | ambientIntensity=" + RenderSettings.ambientIntensity +
                " | ambientMode=" + RenderSettings.ambientMode +
                " | defaultReflectionMode=" + RenderSettings.defaultReflectionMode);
            sb.AppendLine("QualitySettings: level=" + QualitySettings.GetQualityLevel() +
                " | antiAliasing=" + QualitySettings.antiAliasing +
                " | shadows=" + QualitySettings.shadows +
                " | shadowDistance=" + QualitySettings.shadowDistance +
                " | pixelLightCount=" + QualitySettings.pixelLightCount +
                " | anisotropicFiltering=" + QualitySettings.anisotropicFiltering);
            sb.AppendLine("HDR RenderTexture: " + SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.DefaultHDR));
            sb.AppendLine("ARGBHalf RenderTexture: " + SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf));
            sb.AppendLine("Depth RenderTexture: " + SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.Depth));
            sb.AppendLine("Compute Shader: " + SystemInfo.supportsComputeShaders);
            sb.AppendLine("Instancing: " + SystemInfo.supportsInstancing);
            sb.AppendLine();

            sb.AppendLine("=== KAMERAS ===");
            Camera[] cameras = Resources.FindObjectsOfTypeAll<Camera>();
            int activeCameras = 0;
            foreach (Camera cam in cameras)
            {
                if (cam == null || !cam.gameObject.scene.IsValid()) continue;
                if (cam.enabled && cam.gameObject.activeInHierarchy) activeCameras++;
                sb.AppendLine("Kamera: " + PathOf(cam.transform) +
                    " | aktiv=" + (cam.enabled && cam.gameObject.activeInHierarchy) +
                    " | HDR=" + cam.allowHDR + " | MSAA=" + cam.allowMSAA +
                    " | Depth=" + cam.depthTextureMode + " | FOV=" + cam.fieldOfView +
                    " | Clear=" + cam.clearFlags + " | targetTexture=" +
                    (cam.targetTexture == null ? "nein" : cam.targetTexture.width + "x" + cam.targetTexture.height));
                sb.AppendLine("  Komponenten: " + TypeNames(cam.GetComponents<Component>()));
            }
            sb.AppendLine("Kameras aktiv/gesamt (Szene): " + activeCameras + "/" +
                cameras.Count(c => c != null && c.gameObject.scene.IsValid()));
            sb.AppendLine();
            yield return null;

            sb.AppendLine("=== POST-PROCESSING / VOLUMES ===");
            sb.AppendLine("FC Graphics Laufzeit: Profil=" + graphicsPreset + " | angewendet=" + processingApplied + " | " + ActiveValues());
            sb.AppendLine("FC Graphics 3.1 Umgebung: " + adaptiveInfo);
            sb.AppendLine("FC Graphics 3.1 Regen: Wetterquelle=" + weatherSource + " | originaler Spielregen NICHT bestaetigt" +
                " | Partikel aktiv=" + weatherParticlesActive + " | Kamera unter Dach=" + cameraUnderCover +
                " | Spruehnebel=" + (splashParticles != null && splashParticles.isPlaying) +
                " | Wetter=" + weatherName + " | " + rainDiagnostics);
            string[] candidateNames = {
                "UnityEngine.Rendering.PostProcessing.PostProcessLayer",
                "UnityEngine.Rendering.PostProcessing.PostProcessVolume",
                "UnityEngine.Rendering.Volume",
                "UnityEngine.Rendering.Universal.UniversalAdditionalCameraData",
                "UnityEngine.Rendering.HighDefinition.HDAdditionalCameraData"
            };
            foreach (string name in candidateNames)
            {
                Type t = FindType(name);
                if (t == null) { sb.AppendLine(name + " | Klasse NICHT geladen"); continue; }
                sb.AppendLine(name + " | Klasse vorhanden, Assembly=" + t.Assembly.GetName().Name);
                if (!typeof(UnityEngine.Object).IsAssignableFrom(t)) continue;
                UnityEngine.Object[] objects;
                try { objects = Resources.FindObjectsOfTypeAll(t); }
                catch (Exception ex) { sb.AppendLine("  Scanfehler: " + ex.Message); continue; }
                sb.AppendLine("  Instanzen: " + objects.Length);
                foreach (UnityEngine.Object obj in objects.Take(16))
                {
                    Component c = obj as Component;
                    if (c != null && !c.gameObject.scene.IsValid()) continue;
                    sb.AppendLine("  " + (c == null ? obj.name : PathOf(c.transform)) + " | enabled=" +
                        (c is Behaviour b ? b.enabled.ToString() : "n/a"));
                    object profile = Member(obj, "sharedProfile") ?? Member(obj, "profile");
                    if (profile != null) AppendPostProcessingProfile(sb, profile);
                    else sb.AppendLine("    Kein Profil verknuepft");
                    if (name.EndsWith("PostProcessLayer", StringComparison.Ordinal))
                    {
                        sb.AppendLine("    Layer Mask: " + Member(obj, "volumeLayer") +
                            " | Antialiasing: " + Member(obj, "antialiasingMode") +
                            " | StopNaN: " + Member(obj, "stopNaNPropagation"));
                    }
                }
            }
            sb.AppendLine();
            yield return null;

            sb.AppendLine("=== FIRECONTROL MATERIALOVERRIDES 2.2 ===");
            sb.AppendLine("Profil: " + graphicsPreset + " | Materialscan fertig=" + materialScanCompleted +
                " | Scan laeuft=" + (materialJob != null));
            sb.AppendLine("Fahrzeuglack: bearbeitete Materialien=" + paintCount +
                " | gesicherte Glanzwerte=" + paintGlossOriginal.Count);
            sb.AppendLine("Regen: bekannt=" + weatherKnown + " | Wetter=" + weatherName +
                " | Quelle=" + weatherSource + " | nass=" + roadIsWet);
            sb.AppendLine("Strasse: Renderer=" + roadRendererCount + " | Materialkopien=" + roadCopyCount +
                " | unpassende Shader=" + roadUnsupported.Count);
            sb.AppendLine("HINWEIS: Dieser Abschnitt zeigt die angewendeten Materialeffekte; die Shaderliste unten erfasst sharedMaterials.");
            sb.AppendLine();
            sb.AppendLine("=== MATERIALIEN UND SHADER ===");
            Renderer[] renderers = UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None);
            var shaderCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var shaderExamples = new Dictionary<string, string>(StringComparer.Ordinal);
            var samples = new Dictionary<string, string>(StringComparer.Ordinal);
            var seenMaterials = new HashSet<int>();
            int materialSlots = 0;
            int uniqueMaterials = 0;
            int transparentSamples = 0;
            int emissionSamples = 0;
            int renderersProcessed = 0;
            foreach (Renderer renderer in renderers)
            {
                if (renderer == null || !renderer.gameObject.scene.IsValid()) continue;
                Material[] materials;
                try { materials = renderer.sharedMaterials; }
                catch { continue; }
                materialSlots += materials.Length;
                foreach (Material m in materials)
                {
                    if (m == null || !seenMaterials.Add(m.GetInstanceID())) continue;
                    uniqueMaterials++;
                    string shader = m.shader == null ? "(null)" : m.shader.name;
                    Count(shaderCounts, shader);
                    if (!shaderExamples.ContainsKey(shader)) shaderExamples[shader] = PathOf(renderer.transform) + " / " + m.name;
                    if (m.renderQueue >= 3000) transparentSamples++;
                    if (m.IsKeywordEnabled("_EMISSION")) emissionSamples++;
                    if (samples.Count < 30 && !samples.ContainsKey(m.name))
                    {
                        string sample = "shader=" + shader + ", queue=" + m.renderQueue;
                        foreach (string property in new [] { "_Metallic", "_Glossiness", "_Smoothness", "_BumpScale", "_ReflectionIntensity" })
                            if (HasNumericShaderProperty(m, property))
                                sample += " " + property + "=" + Safe(() => m.GetFloat(property));
                        samples[m.name] = sample;
                    }
                }
                renderersProcessed++;
                if (renderersProcessed % 140 == 0) yield return null;
            }
            sb.AppendLine("Renderer: " + renderersProcessed + " | Materialslots: " + materialSlots +
                " | einzigartige Materialien: " + uniqueMaterials +
                " | transparente Materialien (queue>=3000): " + transparentSamples +
                " | Emission-Keyword: " + emissionSamples);
            sb.AppendLine("Shader-Haeufigkeit (auf einzigartigen Materialien):");
            sb.AppendLine(CountToText(shaderCounts, 100));
            sb.AppendLine("Beispielobjekte je Shader:");
            foreach (var item in shaderCounts.OrderByDescending(k => k.Value).Take(35))
                sb.AppendLine("  " + item.Key + " => " + shaderExamples[item.Key]);
            sb.AppendLine("Materialbeispiele:");
            foreach (var item in samples) sb.AppendLine("  " + item.Key + " | " + item.Value);
            sb.AppendLine();
            yield return null;

            sb.AppendLine("=== LICHT, REFLECTION PROBES, UMGEBUNG ===");
            Light[] lights = UnityEngine.Object.FindObjectsByType<Light>(FindObjectsSortMode.None);
            var lightTypes = new Dictionary<string, int>();
            int shadowLights = 0;
            foreach (Light light in lights)
            {
                if (light == null) continue;
                Count(lightTypes, light.type + " | active=" + (light.enabled && light.gameObject.activeInHierarchy));
                if (light.enabled && light.shadows != LightShadows.None) shadowLights++;
            }
            sb.AppendLine("Lichter: " + lights.Length + " | Schattenwerfende aktiviert: " + shadowLights);
            sb.AppendLine(CountToText(lightTypes, 20));
            ReflectionProbe[] probes = UnityEngine.Object.FindObjectsByType<ReflectionProbe>(FindObjectsSortMode.None);
            sb.AppendLine("ReflectionProbes: " + probes.Length);
            foreach (ReflectionProbe probe in probes.Take(MaxExamples))
                sb.AppendLine("  " + PathOf(probe.transform) + " | Mode=" + probe.mode +
                    " | intensity=" + probe.intensity + " | boxProjection=" + probe.boxProjection);
            sb.AppendLine("Fog: " + RenderSettings.fog + " | mode=" + RenderSettings.fogMode +
                " | density=" + RenderSettings.fogDensity);
            sb.AppendLine("Skybox: " + (RenderSettings.skybox == null ? "(keine)" :
                RenderSettings.skybox.name + " / " + RenderSettings.skybox.shader?.name));
            sb.AppendLine();

            sb.AppendLine("=== EMPFEHLUNGSGRUNDLAGE ===");
            sb.AppendLine("Fahrzeuglack: Materialshader/-properties und ReflectionProbes auswerten.");
            sb.AppendLine("Nasser Asphalt: Shader-Unterstuetzung fuer Smoothness/Normal/Reflection pruefen.");
            sb.AppendLine("Blaulicht-Bloom: vorhandene PostProcessing-Klassen und HDR-Kameras pruefen.");
            sb.AppendLine("Ambient Occlusion: Pipeline, Depth-Buffer und Effekt-Verfuegbarkeit pruefen.");
            sb.AppendLine("Color Grading: bestehende Volume-/PostProcess-Profile vor Erweiterung pruefen.");
            sb.AppendLine("ACHTUNG: Ab v2.2 werden nur geeignete Materialkopien bzw. gesicherte Glanzwerte modifiziert. Original kann jederzeit wiederhergestellt werden.");

            try
            {
                string folder = System.IO.Path.Combine(Paths.ConfigPath, "FireControl", "GraphicsDiagnostics");
                Directory.CreateDirectory(folder);
                string path = System.IO.Path.Combine(folder, "GraphicsReport_" + started + ".txt");
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                Logger.LogInfo("[FC GRAPHICS] BERICHT FERTIG: " + path);
                Logger.LogInfo("[FC GRAPHICS] Pipeline=" + PipelineInfo() + ", Shader=" + shaderCounts.Count +
                    ", Material=" + uniqueMaterials + ", Kamera=" + activeCameras);
            }
            catch (Exception ex)
            {
                Logger.LogError("[FC GRAPHICS] Bericht konnte nicht gespeichert werden: " + ex);
            }
            running = null;
        }
    }
}
