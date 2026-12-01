// 360 room tours for interior designers.
// Setup: create an empty GameObject in the scene, add this component, press Play.
// Everything (home screen, projects, sphere, menus, doors, export/import) is built in code at runtime.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Events;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;

namespace Viewer360
{
    // =========================================================================
    // Saved data (JSON). Doors point at rooms by id, never by reference.
    // =========================================================================

    [Serializable]
    public class DoorData
    {
        public string targetRoomId;
        public float x, y, z; // direction from the sphere center

        public Vector3 Direction
        {
            get { return new Vector3(x, y, z); }
            set { x = value.x; y = value.y; z = value.z; }
        }
    }

    [Serializable]
    public class RoomData
    {
        public string id;
        public string name;
        public string imageFile;
        public string thumbFile;
        public List<DoorData> doors = new List<DoorData>();
    }

    [Serializable]
    public class ProjectData
    {
        public string format;
        public int version;
        public string id;
        public string name;
        public string thumbFile;
        public long createdTicks;
        public long modifiedTicks;
        public List<RoomData> rooms = new List<RoomData>();
    }

    // =========================================================================
    // Project storage: one folder per project in persistentDataPath/Projects.
    // Export = zip of that folder. The format id inside is brand-neutral, so
    // renaming the app or the file extension later never breaks old files.
    // =========================================================================

    public static class ProjectStore
    {
        public const string FormatId = "360-tour-project";
        public const int FormatVersion = 1;
        const string JsonName = "project.json";

        public static string RootDir { get { return Path.Combine(Application.persistentDataPath, "Projects"); } }
        public static string DirOf(ProjectData p) { return Path.Combine(RootDir, p.id); }

        public static string FileOf(ProjectData p, string file)
        {
            return string.IsNullOrEmpty(file) ? null : Path.Combine(DirOf(p), file);
        }

        public static string NewId() { return Guid.NewGuid().ToString("N"); }

        public static ProjectData Create(string name)
        {
            var p = new ProjectData
            {
                format = FormatId,
                version = FormatVersion,
                id = NewId(),
                name = name,
                createdTicks = DateTime.UtcNow.Ticks,
            };
            Directory.CreateDirectory(DirOf(p));
            Save(p);
            return p;
        }

        // Write to a temp file first so a crash never leaves a half-written project.json.
        public static void Save(ProjectData p)
        {
            p.modifiedTicks = DateTime.UtcNow.Ticks;
            string dir = DirOf(p);
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, JsonName);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonUtility.ToJson(p, true));
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        public static List<ProjectData> LoadAll()
        {
            var list = new List<ProjectData>();
            if (!Directory.Exists(RootDir)) return list;

            foreach (string dir in Directory.GetDirectories(RootDir))
            {
                string path = Path.Combine(dir, JsonName);
                if (!File.Exists(path))
                {
                    string tmp = path + ".tmp"; // recover from a crash between delete and move
                    if (!File.Exists(tmp)) continue;
                    path = tmp;
                }
                try
                {
                    var p = JsonUtility.FromJson<ProjectData>(File.ReadAllText(path));
                    if (p == null || p.format != FormatId) continue;
                    p.id = Path.GetFileName(dir);
                    Sanitize(p);
                    list.Add(p);
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[ProjectStore] Skipping broken project in " + dir + ": " + e.Message);
                }
            }
            list.Sort((a, b) => b.modifiedTicks.CompareTo(a.modifiedTicks));
            return list;
        }

        public static void Delete(ProjectData p)
        {
            string dir = DirOf(p);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }

        public static string Export(ProjectData p, string extension)
        {
            Save(p);
            string dir = DirOf(p);
            string outPath = Path.Combine(Application.temporaryCachePath, SafeFileName(p.name) + "." + extension);
            if (File.Exists(outPath)) File.Delete(outPath);

            var files = new List<string>();
            AddIfExists(files, dir, p.thumbFile);
            foreach (RoomData r in p.rooms)
            {
                AddIfExists(files, dir, r.imageFile);
                AddIfExists(files, dir, r.thumbFile);
            }

            using (var fs = File.Create(outPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                ZipArchiveEntry jsonEntry = zip.CreateEntry(JsonName, System.IO.Compression.CompressionLevel.Optimal);
                using (var writer = new StreamWriter(jsonEntry.Open()))
                    writer.Write(JsonUtility.ToJson(p, true));

                foreach (string f in files)
                {
                    // Images are already compressed: store them as-is (faster, same size).
                    ZipArchiveEntry entry = zip.CreateEntry(f, System.IO.Compression.CompressionLevel.NoCompression);
                    using (Stream es = entry.Open())
                    using (FileStream src = File.OpenRead(Path.Combine(dir, f)))
                        src.CopyTo(es);
                }
            }
            return outPath;
        }

        // Checks the file's contents, not its extension: chat apps often rename files.
        public static ProjectData Import(string zipPath)
        {
            ProjectData p;
            string newDir;

            using (FileStream fs = File.OpenRead(zipPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
            {
                ZipArchiveEntry jsonEntry = zip.GetEntry(JsonName);
                if (jsonEntry == null) throw new InvalidDataException("This is not a project file.");
                using (var reader = new StreamReader(jsonEntry.Open()))
                    p = JsonUtility.FromJson<ProjectData>(reader.ReadToEnd());

                if (p == null || p.format != FormatId) throw new InvalidDataException("This is not a project file.");
                if (p.version > FormatVersion) throw new InvalidDataException("This file was made with a newer version of the app. Please update.");

                Sanitize(p);
                p.id = NewId();
                newDir = DirOf(p);
                Directory.CreateDirectory(newDir);

                // Only extract files the project actually references, flat into the new folder.
                var wanted = new HashSet<string>();
                if (!string.IsNullOrEmpty(p.thumbFile)) wanted.Add(p.thumbFile);
                foreach (RoomData r in p.rooms)
                {
                    if (!string.IsNullOrEmpty(r.imageFile)) wanted.Add(r.imageFile);
                    if (!string.IsNullOrEmpty(r.thumbFile)) wanted.Add(r.thumbFile);
                }

                try
                {
                    foreach (ZipArchiveEntry entry in zip.Entries)
                    {
                        string name = Path.GetFileName(entry.FullName);
                        if (string.IsNullOrEmpty(name) || !wanted.Contains(name)) continue;
                        using (Stream es = entry.Open())
                        using (FileStream dst = File.Create(Path.Combine(newDir, name)))
                            es.CopyTo(dst);
                    }
                }
                catch
                {
                    Directory.Delete(newDir, true);
                    throw;
                }
            }

            p.rooms.RemoveAll(r => string.IsNullOrEmpty(r.imageFile) || !File.Exists(Path.Combine(newDir, r.imageFile)));
            if (!string.IsNullOrEmpty(p.thumbFile) && !File.Exists(Path.Combine(newDir, p.thumbFile))) p.thumbFile = null;
            foreach (RoomData r in p.rooms)
                if (!string.IsNullOrEmpty(r.thumbFile) && !File.Exists(Path.Combine(newDir, r.thumbFile))) r.thumbFile = null;

            Save(p);
            return p;
        }

        static void AddIfExists(List<string> files, string dir, string file)
        {
            if (string.IsNullOrEmpty(file) || files.Contains(file)) return;
            if (File.Exists(Path.Combine(dir, file))) files.Add(file);
        }

        // Strip any folder parts so stored names can never point outside the project folder.
        static void Sanitize(ProjectData p)
        {
            if (string.IsNullOrEmpty(p.name)) p.name = "Untitled project";
            if (p.rooms == null) p.rooms = new List<RoomData>();
            p.thumbFile = OnlyFileName(p.thumbFile);
            foreach (RoomData r in p.rooms)
            {
                if (string.IsNullOrEmpty(r.id)) r.id = NewId();
                if (string.IsNullOrEmpty(r.name)) r.name = "Room";
                if (r.doors == null) r.doors = new List<DoorData>();
                r.imageFile = OnlyFileName(r.imageFile);
                r.thumbFile = OnlyFileName(r.thumbFile);
            }
        }

        static string OnlyFileName(string f) { return string.IsNullOrEmpty(f) ? f : Path.GetFileName(f); }

        static string SafeFileName(string name)
        {
            var chars = (name ?? "").Trim().ToCharArray();
            var invalid = Path.GetInvalidFileNameChars();
            for (int i = 0; i < chars.Length; i++)
                if (Array.IndexOf(invalid, chars[i]) >= 0) chars[i] = '_';
            string s = new string(chars).Trim();
            return s.Length == 0 ? "project" : s;
        }
    }

    // =========================================================================
    // The app
    // =========================================================================

    public class PanoramaViewer : MonoBehaviour
    {
        // Placeholders: change any time before release. Old files keep working
        // because import checks the content, not the extension.
        const string AppTitle = "Doorway";
        const string FileExtension = "door";

        class Room
        {
            public RoomData data;
            public Texture2D thumbnail;
        }

        enum Mode { Viewing, PlacingForwardDoor, PlacingReturnDoor }

        [Header("Rendering")]
        [Tooltip("Filled automatically with URP/Unlit. Keeping it referenced here makes sure it is included in builds.")]
        [SerializeField] Shader sphereShader;
        [SerializeField] float sphereRadius = 10f;
        [SerializeField] int maxTextureSize = 8192;

        [Header("Look")]
        [SerializeField] float minFov = 30f;
        [SerializeField] float maxFov = 90f;
        [SerializeField] float defaultFov = 70f;

        // ---- state ----
        ProjectData project;                 // null = home screen
        readonly List<Room> rooms = new List<Room>();
        Room currentRoom;
        Room pendingRoom;                    // new room waiting for its forward door
        Room returnTargetRoom;               // room the return door should lead to
        Mode mode = Mode.Viewing;
        bool transitioning;
        bool busy;                           // exporting / importing

        // ---- scene objects ----
        Camera cam;
        Material sphereMaterial;
        MeshRenderer sphereRenderer;
        Texture2D currentTexture;
        float yaw, pitch;

        // ---- input ----
        bool dragging;
        int dragFingerId = -1;
        Vector2 lastPointer;
        float lastPinchDistance;

        // ---- UI ----
        GraphicRaycaster raycaster;
        RectTransform canvasRoot;
        readonly List<RectTransform> safeAreas = new List<RectTransform>();
        Rect appliedSafeArea;

        GameObject viewerRoot;
        RectTransform doorLayer;
        GameObject menuButton;
        GameObject menuPanel;
        TextMeshProUGUI menuTitle;
        Button addButton;
        RectTransform roomListContent;
        GameObject reticle;
        GameObject placementBar;
        TextMeshProUGUI placementText;
        GameObject cancelButton;
        GameObject emptyState;

        GameObject homeScreen;
        RectTransform projectListContent;
        readonly List<Texture2D> homeThumbs = new List<Texture2D>();

        RectTransform dialogLayer;
        GameObject openDialog;
        Texture2D newProjectThumb;

        GameObject hintBox;
        TextMeshProUGUI hintText;
        float hintHideTime = -1f;
        Image fade;

        Sprite whiteSprite, roundedSprite, doorSprite;
        readonly List<Marker> markers = new List<Marker>();
        readonly List<RaycastResult> raycastResults = new List<RaycastResult>();

        class Marker
        {
            public DoorData door;
            public RectTransform rect;
            public Button button;
        }

        static readonly Color BackgroundColor = new Color(0.05f, 0.06f, 0.08f, 1f);
        static readonly Color PanelColor = new Color(0.08f, 0.09f, 0.11f, 0.95f);
        static readonly Color CardColor = new Color(0.15f, 0.16f, 0.19f, 1f);
        static readonly Color AccentColor = new Color(0.18f, 0.52f, 1f, 1f);
        static readonly Color NeutralColor = new Color(0.25f, 0.27f, 0.31f, 1f);
        static readonly Color DangerColor = new Color(0.75f, 0.24f, 0.24f, 1f);

#if UNITY_EDITOR
        void Reset() { AssignShader(); }
        void OnValidate() { AssignShader(); }
        void AssignShader()
        {
            if (sphereShader == null) sphereShader = Shader.Find("Universal Render Pipeline/Unlit");
        }
#endif

        // =====================================================================
        // Setup
        // =====================================================================

        void Awake()
        {
            CreateSprites();
            SetupCamera();
            CreateSphere();
            EnsureEventSystem();
            BuildUI();
            ShowHome();
        }

        void SetupCamera()
        {
            cam = Camera.main;
            if (cam == null)
            {
                var go = new GameObject("Main Camera") { tag = "MainCamera" };
                cam = go.AddComponent<Camera>();
            }
            cam.transform.SetParent(null);
            cam.transform.position = transform.position;
            cam.transform.rotation = Quaternion.identity;
            cam.nearClipPlane = 0.05f;
            cam.farClipPlane = sphereRadius * 4f;
            cam.fieldOfView = defaultFov;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = Color.black;

            // Post-processing (tonemapping, bloom...) would change the photo's colors.
            var urpData = cam.GetComponent<UniversalAdditionalCameraData>();
            if (urpData != null) urpData.renderPostProcessing = false;
        }

        void CreateSphere()
        {
            var shader = sphereShader != null ? sphereShader : Shader.Find("Universal Render Pipeline/Unlit");
            if (shader == null)
            {
                Debug.LogError("[PanoramaViewer] URP Unlit shader not found. Assign 'Sphere Shader' in the inspector.");
                shader = Shader.Find("Unlit/Texture");
            }
            sphereMaterial = new Material(shader);
            sphereMaterial.color = Color.white;

            var go = new GameObject("Panorama Sphere");
            go.transform.SetParent(transform, false);
            go.AddComponent<MeshFilter>().sharedMesh = BuildInwardSphere(sphereRadius, 64, 128);
            sphereRenderer = go.AddComponent<MeshRenderer>();
            sphereRenderer.sharedMaterial = sphereMaterial;
            sphereRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            sphereRenderer.receiveShadows = false;
            sphereRenderer.enabled = false;
        }

        // Sphere seen from the inside, with equirectangular UVs.
        // The image's horizontal center faces +Z, and the image is not mirrored.
        static Mesh BuildInwardSphere(float radius, int latSegments, int lonSegments)
        {
            int cols = lonSegments + 1; // duplicate column at u = 1 so there is no seam
            var verts = new Vector3[(latSegments + 1) * cols];
            var uvs = new Vector2[verts.Length];
            for (int i = 0; i <= latSegments; i++)
            {
                float theta = Mathf.PI * i / latSegments; // 0 at top
                for (int j = 0; j <= lonSegments; j++)
                {
                    float phi = -Mathf.PI + 2f * Mathf.PI * j / lonSegments; // 0 = forward (+Z), +90deg = right (+X)
                    verts[i * cols + j] = radius * new Vector3(
                        Mathf.Sin(theta) * Mathf.Sin(phi),
                        Mathf.Cos(theta),
                        Mathf.Sin(theta) * Mathf.Cos(phi));
                    uvs[i * cols + j] = new Vector2((float)j / lonSegments, 1f - (float)i / latSegments);
                }
            }

            // Decide winding once from an equator quad: Unity front faces have
            // cross(b - a, c - a) pointing at the viewer, and the viewer is at the center.
            int ei = latSegments / 2;
            Vector3 A = verts[ei * cols], B = verts[ei * cols + 1], C = verts[(ei + 1) * cols];
            bool flip = Vector3.Dot(Vector3.Cross(B - A, C - A), (A + B + C) / 3f) > 0f;

            var tris = new List<int>(latSegments * lonSegments * 6);
            for (int i = 0; i < latSegments; i++)
            {
                for (int j = 0; j < lonSegments; j++)
                {
                    int a = i * cols + j, b = a + 1, c = a + cols, d = c + 1;
                    if (!flip) { tris.Add(a); tris.Add(b); tris.Add(c); tris.Add(b); tris.Add(d); tris.Add(c); }
                    else { tris.Add(a); tris.Add(c); tris.Add(b); tris.Add(b); tris.Add(c); tris.Add(d); }
                }
            }

            var mesh = new Mesh { name = "Inward Sphere" };
            mesh.vertices = verts;
            mesh.uv = uvs;
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        static void EnsureEventSystem()
        {
            if (EventSystem.current != null || FindAnyObjectByType<EventSystem>() != null) return;
            var go = new GameObject("EventSystem");
            go.AddComponent<EventSystem>();
            go.AddComponent<StandaloneInputModule>();
        }

        // =====================================================================
        // Update loop
        // =====================================================================

        void Update()
        {
            UpdateSafeArea();

            if (Input.GetKeyDown(KeyCode.Escape)) OnBackPressed(); // Android back button

            if (project != null && openDialog == null && !transitioning && !busy) HandleInput();
            else dragging = false;
            cam.transform.rotation = Quaternion.Euler(pitch, yaw, 0f);

            if (hintHideTime > 0f && Time.unscaledTime > hintHideTime)
            {
                hintHideTime = -1f;
                hintBox.SetActive(false);
            }
        }

        void LateUpdate()
        {
            foreach (Marker m in markers)
            {
                Vector3 world = transform.position + m.door.Direction.normalized * sphereRadius * 0.9f;
                Vector3 screen = cam.WorldToScreenPoint(world);
                bool visible = screen.z > 0f;
                if (m.rect.gameObject.activeSelf != visible) m.rect.gameObject.SetActive(visible);
                if (!visible) continue;
                Vector2 local;
                RectTransformUtility.ScreenPointToLocalPointInRectangle(doorLayer, screen, null, out local);
                m.rect.anchoredPosition = local;
                m.button.interactable = mode == Mode.Viewing && !transitioning;
            }
        }

        void OnApplicationPause(bool paused)
        {
            if (paused) SaveProject(); // Android may kill the app without calling quit
        }

        void OnApplicationQuit()
        {
            SaveProject();
        }

        void OnBackPressed()
        {
            if (busy || transitioning) return;
            if (openDialog != null) { CloseDialog(); return; }
            if (project == null) return;
            if (menuPanel.activeSelf) { SetMenuOpen(false); return; }
            if (mode == Mode.PlacingForwardDoor) { OnCancelPlacementPressed(); return; }
            ShowHome();
        }

        void HandleInput()
        {
            if (Input.touchCount > 0) HandleTouches();
            else if (!Application.isMobilePlatform) HandleMouse();
            else { dragging = false; dragFingerId = -1; }
        }

        void HandleMouse()
        {
            Vector2 pos = Input.mousePosition;
            if (Input.GetMouseButtonDown(0))
            {
                dragging = !IsOverOwnUI(pos);
                lastPointer = pos;
            }
            else if (Input.GetMouseButton(0) && dragging)
            {
                Look(pos - lastPointer);
                lastPointer = pos;
            }
            else if (Input.GetMouseButtonUp(0))
            {
                dragging = false;
            }

            float scroll = Input.mouseScrollDelta.y;
            if (Mathf.Abs(scroll) > 0.01f && !IsOverOwnUI(pos)) Zoom(-scroll * 3f);
        }

        void HandleTouches()
        {
            if (Input.touchCount == 1)
            {
                Touch t = Input.GetTouch(0);
                if (t.phase == TouchPhase.Began || t.fingerId != dragFingerId)
                {
                    dragFingerId = t.fingerId;
                    dragging = !IsOverOwnUI(t.position);
                    lastPointer = t.position;
                }
                else if (t.phase == TouchPhase.Moved && dragging)
                {
                    Look(t.position - lastPointer);
                    lastPointer = t.position;
                }
                else if (t.phase == TouchPhase.Ended || t.phase == TouchPhase.Canceled)
                {
                    dragging = false;
                    dragFingerId = -1;
                }
                lastPinchDistance = 0f;
            }
            else
            {
                // Two fingers: pinch to zoom.
                dragging = false;
                dragFingerId = -1;
                Touch a = Input.GetTouch(0), b = Input.GetTouch(1);
                float dist = Vector2.Distance(a.position, b.position);
                bool overUI = IsOverOwnUI(a.position) || IsOverOwnUI(b.position);
                if (lastPinchDistance > 0f && !overUI)
                    Zoom((lastPinchDistance - dist) * cam.fieldOfView / Screen.height);
                lastPinchDistance = dist;
            }
        }

        // Drag moves the photo with the finger: one screen height = one field of view.
        void Look(Vector2 deltaPixels)
        {
            float degPerPixel = cam.fieldOfView / Screen.height;
            yaw -= deltaPixels.x * degPerPixel;
            pitch += deltaPixels.y * degPerPixel;
            pitch = Mathf.Clamp(pitch, -89f, 89f);
        }

        void Zoom(float deltaFov)
        {
            cam.fieldOfView = Mathf.Clamp(cam.fieldOfView + deltaFov, minFov, maxFov);
        }

        // Only our own canvas counts as UI, so other canvases in the scene can't block dragging.
        bool IsOverOwnUI(Vector2 screenPos)
        {
            if (EventSystem.current == null) return false;
            var data = new PointerEventData(EventSystem.current) { position = screenPos };
            raycastResults.Clear();
            raycaster.Raycast(data, raycastResults);
            return raycastResults.Count > 0;
        }

        // =====================================================================
        // Home screen & projects
        // =====================================================================

        void ShowHome()
        {
            CloseProject();
            homeScreen.SetActive(true);
            viewerRoot.SetActive(false);
            RefreshProjectList();
        }

        void RefreshProjectList()
        {
            for (int i = projectListContent.childCount - 1; i >= 0; i--)
                Destroy(projectListContent.GetChild(i).gameObject);
            foreach (Texture2D t in homeThumbs) if (t != null) Destroy(t);
            homeThumbs.Clear();

            List<ProjectData> projects = ProjectStore.LoadAll();
            if (projects.Count == 0)
            {
                var empty = NewText(projectListContent, "No projects yet.\nTap <b>+ New project</b> to start, or <b>Import</b> a project file.", 38, TextAlignmentOptions.Center);
                empty.color = new Color(1, 1, 1, 0.6f);
                empty.gameObject.AddComponent<LayoutElement>().preferredHeight = 300;
                return;
            }

            foreach (ProjectData p in projects)
            {
                ProjectData captured = p;
                var card = NewRect(p.name, projectListContent);
                card.gameObject.AddComponent<LayoutElement>().preferredHeight = 240;
                var bg = card.gameObject.AddComponent<Image>();
                bg.sprite = roundedSprite;
                bg.type = Image.Type.Sliced;
                bg.color = CardColor;
                var btn = card.gameObject.AddComponent<Button>();
                btn.targetGraphic = bg;
                btn.onClick.AddListener(() => OpenProject(captured));

                // Thumbnail (project thumbnail, else the first room's)
                var thumbRt = NewRect("Thumbnail", card);
                thumbRt.anchorMin = thumbRt.anchorMax = thumbRt.pivot = new Vector2(0, 0.5f);
                thumbRt.sizeDelta = new Vector2(336, 189);
                thumbRt.anchoredPosition = new Vector2(25, 0);
                string thumbPath = ProjectStore.FileOf(p, p.thumbFile);
                if (thumbPath == null && p.rooms.Count > 0) thumbPath = ProjectStore.FileOf(p, p.rooms[0].thumbFile);
                Texture2D tex = thumbPath != null ? LoadTexture(thumbPath, 1024) : null;
                if (tex != null)
                {
                    homeThumbs.Add(tex);
                    var raw = thumbRt.gameObject.AddComponent<RawImage>();
                    raw.texture = tex;
                    raw.raycastTarget = false;
                }
                else
                {
                    var ph = thumbRt.gameObject.AddComponent<Image>();
                    ph.color = new Color(0, 0, 0, 0.35f);
                    ph.raycastTarget = false;
                    var icon = NewRect("Icon", thumbRt).gameObject.AddComponent<Image>();
                    icon.sprite = doorSprite;
                    icon.raycastTarget = false;
                    icon.rectTransform.sizeDelta = new Vector2(120, 120);
                }

                var name = NewText(card, p.name, 44, TextAlignmentOptions.BottomLeft);
                name.fontStyle = FontStyles.Bold;
                name.raycastTarget = false;
                var nrt = name.rectTransform;
                nrt.anchorMin = new Vector2(0, 0.5f);
                nrt.anchorMax = new Vector2(1, 1);
                nrt.offsetMin = new Vector2(390, 5);
                nrt.offsetMax = new Vector2(-150, -25);

                string when = new DateTime(Math.Max(p.modifiedTicks, p.createdTicks), DateTimeKind.Utc).ToLocalTime().ToString("d MMM yyyy");
                var info = NewText(card, p.rooms.Count + (p.rooms.Count == 1 ? " room" : " rooms") + "  ·  " + when, 30, TextAlignmentOptions.TopLeft);
                info.color = new Color(1, 1, 1, 0.6f);
                info.raycastTarget = false;
                var irt = info.rectTransform;
                irt.anchorMin = new Vector2(0, 0);
                irt.anchorMax = new Vector2(1, 0.5f);
                irt.offsetMin = new Vector2(390, 25);
                irt.offsetMax = new Vector2(-150, -5);

                var more = MakeButton(card, "...", new Color(0, 0, 0, 0.35f), () => ShowProjectActions(captured));
                var mrt = (RectTransform)more.transform;
                mrt.anchorMin = mrt.anchorMax = mrt.pivot = new Vector2(1, 0.5f);
                mrt.sizeDelta = new Vector2(110, 110);
                mrt.anchoredPosition = new Vector2(-20, 0);
            }
        }

        void ShowProjectActions(ProjectData p)
        {
            ShowActionSheet(p.name,
                new SheetAction("Rename", NeutralColor, () =>
                    ShowTextDialog("Project name", p.name, "Type a name", newName =>
                    {
                        p.name = newName;
                        TrySave(p);
                        RefreshProjectList();
                    })),
                new SheetAction("Change thumbnail", NeutralColor, () => PickImage(path =>
                {
                    if (SaveProjectThumbnail(p, path)) { TrySave(p); RefreshProjectList(); }
                    else ShowHint("Could not open that image. Try a JPG or PNG.", 4f);
                })),
                new SheetAction("Export", AccentColor, () => StartCoroutine(ExportRoutine(p))),
                new SheetAction("Delete", DangerColor, () =>
                    ShowConfirm("Delete project?", "\"" + p.name + "\" and all its rooms will be removed from this phone. This cannot be undone.", "Delete", () =>
                    {
                        try { ProjectStore.Delete(p); } catch (Exception e) { Debug.LogException(e); }
                        RefreshProjectList();
                    })));
        }

        void ShowNewProjectDialog()
        {
            if (newProjectThumb != null) { Destroy(newProjectThumb); newProjectThumb = null; }

            RectTransform box = BeginDialog("New project", 860);
            TMP_InputField input = MakeInputField(box, "Project name", "", new Vector2(40, -250), new Vector2(-40, -130));

            var label = NewText(box, "Thumbnail (optional)", 32, TextAlignmentOptions.MidlineLeft);
            label.color = new Color(1, 1, 1, 0.7f);
            var lrt = label.rectTransform;
            lrt.anchorMin = new Vector2(0, 1);
            lrt.anchorMax = new Vector2(1, 1);
            lrt.offsetMin = new Vector2(40, -330);
            lrt.offsetMax = new Vector2(-40, -270);

            var previewRt = NewRect("Preview", box);
            previewRt.anchorMin = previewRt.anchorMax = previewRt.pivot = new Vector2(0, 1);
            previewRt.sizeDelta = new Vector2(384, 216);
            previewRt.anchoredPosition = new Vector2(40, -345);
            var preview = previewRt.gameObject.AddComponent<RawImage>();
            preview.color = new Color(0, 0, 0, 0.35f);

            var choose = MakeButton(box, "Choose image", NeutralColor, null);
            var crt = (RectTransform)choose.transform;
            crt.anchorMin = crt.anchorMax = crt.pivot = new Vector2(1, 1);
            crt.sizeDelta = new Vector2(360, 110);
            crt.anchoredPosition = new Vector2(-40, -398);
            choose.onClick.AddListener(() => PickImage(path =>
            {
                if (preview == null) return; // dialog was closed while picking
                Texture2D src = LoadTexture(path, 2048);
                if (src == null) { ShowHint("Could not open that image. Try a JPG or PNG.", 4f); return; }
                if (newProjectThumb != null) Destroy(newProjectThumb);
                newProjectThumb = ResizeCrop(src, 640, 360, false);
                Destroy(src);
                preview.texture = newProjectThumb;
                preview.color = Color.white;
            }));

            AddDialogButtons(box, "Cancel", "Create", () =>
            {
                string name = input.text.Trim();
                if (name.Length == 0) name = "Untitled project";
                try
                {
                    ProjectData p = ProjectStore.Create(name);
                    if (newProjectThumb != null)
                    {
                        File.WriteAllBytes(ProjectStore.FileOf(p, "thumb.jpg"), newProjectThumb.EncodeToJPG(85));
                        p.thumbFile = "thumb.jpg";
                        ProjectStore.Save(p);
                    }
                    CloseDialog();
                    OpenProject(p);
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                    ShowHint("Could not create the project.", 4f);
                }
            });
            EndDialog();
            input.Select();
            input.ActivateInputField();
        }

        bool SaveProjectThumbnail(ProjectData p, string imagePath)
        {
            Texture2D src = LoadTexture(imagePath, 2048);
            if (src == null) return false;
            Texture2D thumb = ResizeCrop(src, 640, 360, false);
            Destroy(src);
            try
            {
                File.WriteAllBytes(ProjectStore.FileOf(p, "thumb.jpg"), thumb.EncodeToJPG(85));
                p.thumbFile = "thumb.jpg";
                return true;
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                return false;
            }
            finally
            {
                Destroy(thumb);
            }
        }

        void OnImportPressed()
        {
            if (busy || NativeFilePicker.IsFilePickerBusy()) return;
            // Any file type: chat apps often rename project files, so the content is checked instead.
            string fileType = Application.platform == RuntimePlatform.IPhonePlayer ? "public.data" : "*/*";
            NativeFilePicker.PickFile(path =>
            {
                if (string.IsNullOrEmpty(path)) return;
                StartCoroutine(ImportRoutine(path));
            }, fileType);
        }

        IEnumerator ImportRoutine(string path)
        {
            busy = true;
            ShowHint("Importing...", -1f);
            yield return null;
            yield return null; // let the hint draw before the heavy work

            string message;
            try
            {
                ProjectData p = ProjectStore.Import(path);
                message = "Imported \"" + p.name + "\".";
            }
            catch (InvalidDataException e)
            {
                message = e.Message;
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                message = "Could not import that file.";
            }
            busy = false;
            RefreshProjectList();
            ShowHint(message, 4f);
        }

        IEnumerator ExportRoutine(ProjectData p)
        {
            if (busy) yield break;
            if (!NativeFilePicker.CanExportFiles())
            {
                ShowHint("Export is not supported on this device.", 4f);
                yield break;
            }

            busy = true;
            ShowHint("Preparing export...", -1f);
            yield return null;
            yield return null;

            string outPath = null;
            try
            {
                outPath = ProjectStore.Export(p, FileExtension);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }

            if (outPath == null)
            {
                busy = false;
                ShowHint("Export failed.", 4f);
                yield break;
            }

            hintBox.SetActive(false);
            NativeFilePicker.ExportFile(outPath, success =>
            {
                busy = false;
                try { File.Delete(outPath); } catch { /* temp file, ignore */ }
                ShowHint(success ? "Project exported." : "Export cancelled.", 3f);
            });
        }

        // =====================================================================
        // Opening / closing a project
        // =====================================================================

        void OpenProject(ProjectData p)
        {
            CloseProject();
            project = p;
            foreach (RoomData rd in p.rooms)
            {
                var room = new Room { data = rd };
                string thumbPath = ProjectStore.FileOf(p, rd.thumbFile);
                if (thumbPath != null) room.thumbnail = LoadTexture(thumbPath, 1024);
                rooms.Add(room);
            }

            homeScreen.SetActive(false);
            viewerRoot.SetActive(true);
            menuTitle.text = p.name;
            mode = Mode.Viewing;
            yaw = pitch = 0f;
            RefreshRoomList();
            RefreshUI();

            if (rooms.Count > 0) StartCoroutine(EnterRoom(rooms[0], null));
        }

        void CloseProject()
        {
            if (project == null) return;

            if (pendingRoom != null) { DeleteRoomFiles(pendingRoom); pendingRoom = null; }
            returnTargetRoom = null;
            mode = Mode.Viewing;
            SaveProject();

            ClearMarkers();
            foreach (Room r in rooms) if (r.thumbnail != null) Destroy(r.thumbnail);
            rooms.Clear();
            currentRoom = null;
            if (currentTexture != null) { Destroy(currentTexture); currentTexture = null; }
            sphereMaterial.mainTexture = null;
            sphereRenderer.enabled = false;
            menuPanel.SetActive(false);
            hintBox.SetActive(false);
            project = null;
        }

        void SaveProject()
        {
            if (project != null) TrySave(project);
        }

        void TrySave(ProjectData p)
        {
            try { ProjectStore.Save(p); }
            catch (Exception e)
            {
                Debug.LogException(e);
                ShowHint("Could not save. Is the phone storage full?", 4f);
            }
        }

        Room FindRoom(string id)
        {
            foreach (Room r in rooms) if (r.data.id == id) return r;
            return null;
        }

        // =====================================================================
        // Room flow
        // =====================================================================

        void OnAddRoomPressed()
        {
            if (mode != Mode.Viewing || transitioning || busy) return;
            SetMenuOpen(false);

            PickImage(path =>
            {
                Room room = CreateRoomFromFile(path);
                if (room == null) { ShowHint("Could not open that image. Try a JPG or PNG.", 4f); return; }

                if (currentRoom == null)
                {
                    // First room: just show it.
                    AddRoom(room);
                    StartCoroutine(EnterRoom(room, null));
                }
                else
                {
                    // Next rooms: first place the door in the current room.
                    pendingRoom = room;
                    mode = Mode.PlacingForwardDoor;
                    placementText.text = "Drag to move the photo until the door icon sits on the door to <b>" + room.data.name + "</b>, then tap Place door.";
                    hintBox.SetActive(false);
                    RefreshUI();
                }
            });
        }

        void AddRoom(Room room)
        {
            rooms.Add(room);
            project.rooms.Add(room.data);

            // No project thumbnail yet: use the first room's photo.
            if (string.IsNullOrEmpty(project.thumbFile))
            {
                string imgPath = ProjectStore.FileOf(project, room.data.imageFile);
                SaveProjectThumbnail(project, imgPath);
            }
            SaveProject();
        }

        void OnPlaceDoorPressed()
        {
            Vector3 dir = cam.transform.forward.normalized;

            if (mode == Mode.PlacingForwardDoor && pendingRoom != null)
            {
                Room newRoom = pendingRoom;
                pendingRoom = null;
                currentRoom.data.doors.Add(new DoorData { targetRoomId = newRoom.data.id, Direction = dir });
                AddRoom(newRoom); // also saves
                mode = Mode.Viewing;
                RebuildMarkers();
                RefreshRoomList();
                RefreshUI();
                ShowHint("Tap the door to go to <b>" + newRoom.data.name + "</b>.", -1f);
            }
            else if (mode == Mode.PlacingReturnDoor && returnTargetRoom != null)
            {
                currentRoom.data.doors.Add(new DoorData { targetRoomId = returnTargetRoom.data.id, Direction = dir });
                returnTargetRoom = null;
                mode = Mode.Viewing;
                SaveProject();
                RebuildMarkers();
                RefreshUI();
                ShowHint("Door saved. Drag to look around.", 3f);
            }
        }

        void OnCancelPlacementPressed()
        {
            if (mode != Mode.PlacingForwardDoor) return;
            DeleteRoomFiles(pendingRoom);
            pendingRoom = null;
            mode = Mode.Viewing;
            RefreshUI();
        }

        void GoThroughDoor(DoorData door)
        {
            if (mode != Mode.Viewing || transitioning) return;
            Room target = FindRoom(door.targetRoomId);
            if (target != null) StartCoroutine(EnterRoom(target, currentRoom));
        }

        void JumpToRoom(Room room)
        {
            SetMenuOpen(false);
            if (room == currentRoom || transitioning) return;
            StartCoroutine(EnterRoom(room, null));
        }

        IEnumerator EnterRoom(Room room, Room cameFrom)
        {
            transitioning = true;
            dragging = false;
            fade.raycastTarget = true;
            yield return Fade(0f, 1f, 0.25f);

            if (project == null) { yield return Fade(1f, 0f, 0.1f); fade.raycastTarget = false; transitioning = false; yield break; }

            string path = ProjectStore.FileOf(project, room.data.imageFile);
            Texture2D tex = path != null ? LoadTexture(path, Mathf.Min(maxTextureSize, SystemInfo.maxTextureSize)) : null;
            if (tex == null)
            {
                ShowHint("Could not load " + room.data.name + ".", 4f);
            }
            else
            {
                if (currentTexture != null) Destroy(currentTexture);
                currentTexture = tex;
                sphereMaterial.mainTexture = tex;
                if (sphereMaterial.HasProperty("_BaseMap")) sphereMaterial.SetTexture("_BaseMap", tex);
                sphereRenderer.enabled = true;
                currentRoom = room;
            }

            pitch = 0f;
            if (cameFrom == null) yaw = 0f; // jumping from the list starts facing forward
            cam.fieldOfView = defaultFov;
            hintBox.SetActive(false);

            // Came through a door and the new room has no way back yet: place the return door now.
            if (cameFrom != null && currentRoom == room && !room.data.doors.Exists(d => d.targetRoomId == cameFrom.data.id))
            {
                returnTargetRoom = cameFrom;
                mode = Mode.PlacingReturnDoor;
                placementText.text = "Now place the door back to <b>" + cameFrom.data.name + "</b>: drag until the door icon sits on it, then tap Place door.";
            }

            RebuildMarkers();
            RefreshRoomList();
            RefreshUI();

            yield return Fade(1f, 0f, 0.25f);
            fade.raycastTarget = false;
            transitioning = false;
        }

        IEnumerator Fade(float from, float to, float duration)
        {
            for (float t = 0f; t < duration; t += Time.unscaledDeltaTime)
            {
                fade.color = new Color(0f, 0f, 0f, Mathf.Lerp(from, to, t / duration));
                yield return null;
            }
            fade.color = new Color(0f, 0f, 0f, to);
        }

        // =====================================================================
        // Images
        // =====================================================================

        // Android: image/* includes the gallery. iPhone: this plugin opens the Files app.
        void PickImage(Action<string> onPicked)
        {
            if (NativeFilePicker.IsFilePickerBusy()) return;
            string fileType = Application.platform == RuntimePlatform.IPhonePlayer ? "public.image" : "image/*";
            NativeFilePicker.PickFile(path =>
            {
                if (!string.IsNullOrEmpty(path)) onPicked(path);
            }, fileType);
        }

        // Copies the picked image into the project folder and makes a small thumbnail.
        Room CreateRoomFromFile(string pickedPath)
        {
            string imagePath = null;
            try
            {
                string id = ProjectStore.NewId();
                string ext = Path.GetExtension(pickedPath);
                if (string.IsNullOrEmpty(ext)) ext = ".jpg";
                var data = new RoomData
                {
                    id = id,
                    name = "Room " + (rooms.Count + 1),
                    imageFile = id + ext.ToLowerInvariant(),
                    thumbFile = id + "_thumb.jpg",
                };

                imagePath = ProjectStore.FileOf(project, data.imageFile);
                File.Copy(pickedPath, imagePath, true);

                Texture2D full = LoadTexture(imagePath, 2048);
                if (full == null) { File.Delete(imagePath); return null; }
                Texture2D thumb = ResizeCrop(full, 320, 160, false);
                Destroy(full);
                File.WriteAllBytes(ProjectStore.FileOf(project, data.thumbFile), thumb.EncodeToJPG(85));

                return new Room { data = data, thumbnail = thumb };
            }
            catch (Exception e)
            {
                Debug.LogError("[PanoramaViewer] Failed to import image: " + e);
                try { if (imagePath != null && File.Exists(imagePath)) File.Delete(imagePath); } catch { /* ignore */ }
                return null;
            }
        }

        void DeleteRoomFiles(Room room)
        {
            if (room == null || project == null) return;
            if (room.thumbnail != null) Destroy(room.thumbnail);
            try
            {
                string img = ProjectStore.FileOf(project, room.data.imageFile);
                string th = ProjectStore.FileOf(project, room.data.thumbFile);
                if (img != null && File.Exists(img)) File.Delete(img);
                if (th != null && File.Exists(th)) File.Delete(th);
            }
            catch { /* ignore */ }
        }

        static Texture2D LoadTexture(string path, int maxSize)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            byte[] bytes = File.ReadAllBytes(path);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true);
            if (!tex.LoadImage(bytes))
            {
                Destroy(tex);
                return null;
            }

            if (tex.width > maxSize || tex.height > maxSize)
            {
                float scale = Mathf.Min((float)maxSize / tex.width, (float)maxSize / tex.height);
                Texture2D small = ResizeCrop(tex, Mathf.RoundToInt(tex.width * scale), Mathf.RoundToInt(tex.height * scale), true);
                Destroy(tex);
                tex = small;
            }

            tex.wrapModeU = TextureWrapMode.Repeat;
            tex.wrapModeV = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Trilinear;
            tex.anisoLevel = 4;
            return tex;
        }

        // Scales the source to width x height, cropping the center if the aspect ratios differ.
        static Texture2D ResizeCrop(Texture2D source, int width, int height, bool mipmaps)
        {
            float srcAspect = (float)source.width / source.height;
            float dstAspect = (float)width / height;
            Vector2 scale = Vector2.one, offset = Vector2.zero;
            if (srcAspect > dstAspect) { scale.x = dstAspect / srcAspect; offset.x = (1f - scale.x) / 2f; }
            else if (srcAspect < dstAspect) { scale.y = srcAspect / dstAspect; offset.y = (1f - scale.y) / 2f; }

            var rt = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            rt.filterMode = FilterMode.Bilinear;
            var previous = RenderTexture.active;
            Graphics.Blit(source, rt, scale, offset);
            RenderTexture.active = rt;
            var result = new Texture2D(width, height, TextureFormat.RGBA32, mipmaps);
            result.ReadPixels(new Rect(0, 0, width, height), 0, 0);
            result.Apply(mipmaps);
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(rt);
            return result;
        }

        // =====================================================================
        // Viewer UI updates
        // =====================================================================

        void RefreshUI()
        {
            bool placing = mode != Mode.Viewing;
            menuButton.SetActive(!placing);
            if (placing) SetMenuOpen(false);
            reticle.SetActive(placing);
            placementBar.SetActive(placing);
            cancelButton.SetActive(mode == Mode.PlacingForwardDoor);
            emptyState.SetActive(project != null && rooms.Count == 0 && pendingRoom == null);
        }

        void SetMenuOpen(bool open)
        {
            menuPanel.SetActive(open);
            if (open) RefreshRoomList();
        }

        void ShowHint(string message, float seconds)
        {
            hintText.text = message;
            hintBox.SetActive(true);
            hintHideTime = seconds > 0f ? Time.unscaledTime + seconds : -1f;
        }

        void ClearMarkers()
        {
            foreach (Marker m in markers) Destroy(m.rect.gameObject);
            markers.Clear();
        }

        void RebuildMarkers()
        {
            ClearMarkers();
            if (currentRoom == null) return;

            foreach (DoorData door in currentRoom.data.doors)
            {
                Room target = FindRoom(door.targetRoomId);
                if (target == null) continue;

                var rt = NewRect("Door to " + target.data.name, doorLayer);
                rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
                rt.sizeDelta = new Vector2(150, 150);
                var img = rt.gameObject.AddComponent<Image>();
                img.sprite = doorSprite;
                var button = rt.gameObject.AddComponent<Button>();
                button.targetGraphic = img;
                DoorData captured = door;
                button.onClick.AddListener(() => GoThroughDoor(captured));

                var label = NewText(rt, target.data.name, 30, TextAlignmentOptions.Center);
                label.raycastTarget = false;
                var lrt = label.rectTransform;
                lrt.anchorMin = new Vector2(0.5f, 0f);
                lrt.anchorMax = new Vector2(0.5f, 0f);
                lrt.pivot = new Vector2(0.5f, 1f);
                lrt.sizeDelta = new Vector2(320, 50);
                lrt.anchoredPosition = new Vector2(0, -4);
                label.fontStyle = FontStyles.Bold;
                label.outlineWidth = 0.2f;
                label.outlineColor = Color.black;

                markers.Add(new Marker { door = door, rect = rt, button = button });
            }
        }

        void RefreshRoomList()
        {
            if (roomListContent == null) return;
            for (int i = roomListContent.childCount - 1; i >= 0; i--)
                Destroy(roomListContent.GetChild(i).gameObject);

            addButton.interactable = mode == Mode.Viewing;
            if (project != null) menuTitle.text = project.name;

            if (rooms.Count == 0)
            {
                var empty = NewText(roomListContent, "No rooms yet. Tap Add room to import a 360° photo.", 32, TextAlignmentOptions.Center);
                empty.color = new Color(1, 1, 1, 0.6f);
                empty.gameObject.AddComponent<LayoutElement>().preferredHeight = 140;
                return;
            }

            foreach (Room room in rooms)
            {
                Room captured = room;
                var row = NewRect(room.data.name, roomListContent);
                row.gameObject.AddComponent<LayoutElement>().preferredHeight = 150;
                var bg = row.gameObject.AddComponent<Image>();
                bg.sprite = roundedSprite;
                bg.type = Image.Type.Sliced;
                bg.color = room == currentRoom ? AccentColor : NeutralColor;
                var btn = row.gameObject.AddComponent<Button>();
                btn.targetGraphic = bg;
                btn.onClick.AddListener(() => JumpToRoom(captured));

                var thumb = NewRect("Thumbnail", row).gameObject.AddComponent<RawImage>();
                thumb.texture = room.thumbnail;
                thumb.raycastTarget = false;
                var trt = thumb.rectTransform;
                trt.anchorMin = new Vector2(0, 0.5f);
                trt.anchorMax = new Vector2(0, 0.5f);
                trt.pivot = new Vector2(0, 0.5f);
                trt.sizeDelta = new Vector2(240, 120);
                trt.anchoredPosition = new Vector2(15, 0);

                var label = NewText(row, room.data.name, 38, TextAlignmentOptions.MidlineLeft);
                label.raycastTarget = false;
                var lrt = label.rectTransform;
                lrt.anchorMin = new Vector2(0, 0);
                lrt.anchorMax = new Vector2(1, 1);
                lrt.offsetMin = new Vector2(275, 0);
                lrt.offsetMax = new Vector2(-150, 0);

                var edit = MakeButton(row, "Edit", new Color(0, 0, 0, 0.35f), () =>
                    ShowTextDialog("Room name", captured.data.name, "Type a name", newName =>
                    {
                        captured.data.name = newName;
                        SaveProject();
                        RefreshRoomList();
                        RebuildMarkers(); // door labels show room names
                    }));
                edit.GetComponentInChildren<TextMeshProUGUI>().fontSize = 32;
                var ert = (RectTransform)edit.transform;
                ert.anchorMin = ert.anchorMax = new Vector2(1, 0.5f);
                ert.pivot = new Vector2(1, 0.5f);
                ert.sizeDelta = new Vector2(120, 90);
                ert.anchoredPosition = new Vector2(-15, 0);
            }
        }

        // =====================================================================
        // Dialogs (built on demand, one at a time)
        // =====================================================================

        struct SheetAction
        {
            public string label;
            public Color color;
            public Action action;
            public SheetAction(string label, Color color, Action action)
            {
                this.label = label;
                this.color = color;
                this.action = action;
            }
        }

        // Creates the dim background + box. Built inactive so input fields initialise after setup.
        RectTransform BeginDialog(string title, float height)
        {
            CloseDialog();
            var dim = NewRect("Dialog", dialogLayer);
            Stretch(dim);
            dim.gameObject.SetActive(false);
            var dimImg = dim.gameObject.AddComponent<Image>();
            dimImg.color = new Color(0, 0, 0, 0.6f); // also blocks taps and drags behind the dialog
            openDialog = dim.gameObject;

            var box = NewRect("Box", dim);
            box.anchorMin = box.anchorMax = new Vector2(0.5f, 0.6f);
            box.sizeDelta = new Vector2(900, height);
            var boxImg = box.gameObject.AddComponent<Image>();
            boxImg.sprite = roundedSprite;
            boxImg.type = Image.Type.Sliced;
            boxImg.color = PanelColor;

            var t = NewText(box, title, 44, TextAlignmentOptions.MidlineLeft);
            t.fontStyle = FontStyles.Bold;
            var trt = t.rectTransform;
            trt.anchorMin = new Vector2(0, 1);
            trt.anchorMax = new Vector2(1, 1);
            trt.offsetMin = new Vector2(40, -110);
            trt.offsetMax = new Vector2(-40, -30);
            return box;
        }

        void EndDialog()
        {
            if (openDialog != null) openDialog.SetActive(true);
        }

        void CloseDialog()
        {
            if (openDialog != null) Destroy(openDialog);
            openDialog = null;
        }

        void AddDialogButtons(RectTransform box, string cancelLabel, string okLabel, Action onOk, Color? okColor = null)
        {
            var cancel = MakeButton(box, cancelLabel, NeutralColor, CloseDialog);
            var cancelRt = (RectTransform)cancel.transform;
            cancelRt.anchorMin = new Vector2(0, 0);
            cancelRt.anchorMax = new Vector2(0.5f, 0);
            cancelRt.pivot = new Vector2(0.5f, 0);
            cancelRt.offsetMin = new Vector2(40, 40);
            cancelRt.offsetMax = new Vector2(-10, 160);

            var ok = MakeButton(box, okLabel, okColor ?? AccentColor, () => onOk());
            var okRt = (RectTransform)ok.transform;
            okRt.anchorMin = new Vector2(0.5f, 0);
            okRt.anchorMax = new Vector2(1, 0);
            okRt.pivot = new Vector2(0.5f, 0);
            okRt.offsetMin = new Vector2(10, 40);
            okRt.offsetMax = new Vector2(-40, 160);
        }

        void ShowTextDialog(string title, string initial, string placeholder, Action<string> onSave)
        {
            RectTransform box = BeginDialog(title, 470);
            TMP_InputField input = MakeInputField(box, placeholder, initial, new Vector2(40, -250), new Vector2(-40, -130));
            Action save = () =>
            {
                string value = input.text.Trim();
                CloseDialog();
                if (value.Length > 0) onSave(value);
            };
            input.onSubmit.AddListener(_ => { if (openDialog != null) save(); });
            AddDialogButtons(box, "Cancel", "Save", save);
            EndDialog();
            input.Select();
            input.ActivateInputField();
        }

        void ShowConfirm(string title, string message, string confirmLabel, Action onConfirm)
        {
            RectTransform box = BeginDialog(title, 520);
            var msg = NewText(box, message, 34, TextAlignmentOptions.TopLeft);
            msg.color = new Color(1, 1, 1, 0.8f);
            var mrt = msg.rectTransform;
            mrt.anchorMin = new Vector2(0, 0);
            mrt.anchorMax = new Vector2(1, 1);
            mrt.offsetMin = new Vector2(40, 190);
            mrt.offsetMax = new Vector2(-40, -130);
            AddDialogButtons(box, "Cancel", confirmLabel, () => { CloseDialog(); onConfirm(); }, DangerColor);
            EndDialog();
        }

        void ShowActionSheet(string title, params SheetAction[] actions)
        {
            float rowH = 130f, gap = 20f;
            float height = 150f + actions.Length * (rowH + gap) + rowH + 40f;
            RectTransform box = BeginDialog(title, height);
            box.anchorMin = box.anchorMax = new Vector2(0.5f, 0.5f);

            float y = -140f;
            for (int i = 0; i <= actions.Length; i++)
            {
                bool isCancel = i == actions.Length;
                SheetAction a = isCancel ? new SheetAction("Cancel", new Color(1, 1, 1, 0.08f), null) : actions[i];
                Action act = a.action;
                var b = MakeButton(box, a.label, a.color, () =>
                {
                    CloseDialog();
                    if (act != null) act();
                });
                var brt = (RectTransform)b.transform;
                brt.anchorMin = new Vector2(0, 1);
                brt.anchorMax = new Vector2(1, 1);
                brt.pivot = new Vector2(0.5f, 1);
                brt.offsetMin = new Vector2(40, y - rowH);
                brt.offsetMax = new Vector2(-40, y);
                y -= rowH + gap;
            }
            EndDialog();
        }

        TMP_InputField MakeInputField(RectTransform parent, string placeholderText, string initial, Vector2 offsetMin, Vector2 offsetMax)
        {
            var inputRt = NewRect("Input", parent);
            inputRt.anchorMin = new Vector2(0, 1);
            inputRt.anchorMax = new Vector2(1, 1);
            inputRt.offsetMin = offsetMin;
            inputRt.offsetMax = offsetMax;
            var bg = inputRt.gameObject.AddComponent<Image>();
            bg.sprite = roundedSprite;
            bg.type = Image.Type.Sliced;
            bg.color = new Color(1, 1, 1, 0.12f);

            var area = NewRect("Text Area", inputRt);
            Stretch(area);
            area.offsetMin = new Vector2(25, 10);
            area.offsetMax = new Vector2(-25, -10);
            area.gameObject.AddComponent<RectMask2D>();

            var placeholder = NewText(area, placeholderText, 42, TextAlignmentOptions.MidlineLeft);
            placeholder.color = new Color(1, 1, 1, 0.4f);
            placeholder.textWrappingMode = TextWrappingModes.NoWrap;
            placeholder.raycastTarget = false;
            Stretch(placeholder.rectTransform);

            var text = NewText(area, "", 42, TextAlignmentOptions.MidlineLeft);
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.overflowMode = TextOverflowModes.Overflow;
            Stretch(text.rectTransform);

            var input = inputRt.gameObject.AddComponent<TMP_InputField>();
            input.textViewport = area;
            input.textComponent = text;
            input.placeholder = placeholder;
            input.targetGraphic = bg;
            input.fontAsset = text.font;
            input.pointSize = 42;
            input.characterLimit = 40;
            input.lineType = TMP_InputField.LineType.SingleLine;
            input.caretWidth = 3;
            input.customCaretColor = true;
            input.caretColor = Color.white;
            input.selectionColor = new Color(AccentColor.r, AccentColor.g, AccentColor.b, 0.5f);
            input.text = initial ?? "";
            return input;
        }

        // =====================================================================
        // UI construction
        // =====================================================================

        void BuildUI()
        {
            var canvasGo = new GameObject("App UI");
            canvasGo.transform.SetParent(transform, false);
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 100;
            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1080, 1920);
            scaler.matchWidthOrHeight = 0.5f;
            raycaster = canvasGo.AddComponent<GraphicRaycaster>();
            canvasRoot = (RectTransform)canvasGo.transform;

            BuildViewerUI();
            BuildHomeUI();

            dialogLayer = NewRect("Dialogs", canvasRoot);
            Stretch(dialogLayer);

            // Hint toast above everything except the fade.
            var overlaySafe = NewSafeArea("Overlay Safe Area", canvasRoot);
            var hint = NewRect("Hint", overlaySafe);
            hint.anchorMin = hint.anchorMax = hint.pivot = new Vector2(0.5f, 1);
            hint.sizeDelta = new Vector2(680, 140);
            hint.anchoredPosition = new Vector2(-60, -30);
            var hintImg = hint.gameObject.AddComponent<Image>();
            hintImg.sprite = roundedSprite;
            hintImg.type = Image.Type.Sliced;
            hintImg.color = PanelColor;
            hintImg.raycastTarget = false;
            hintText = NewText(hint, "", 32, TextAlignmentOptions.Center);
            hintText.raycastTarget = false;
            Stretch(hintText.rectTransform, 20);
            hintBox = hint.gameObject;
            hintBox.SetActive(false);

            var fadeRt = NewRect("Fade", canvasRoot);
            Stretch(fadeRt);
            fade = fadeRt.gameObject.AddComponent<Image>();
            fade.color = new Color(0, 0, 0, 0);
            fade.raycastTarget = false;
        }

        void BuildHomeUI()
        {
            var home = NewRect("Home Screen", canvasRoot);
            Stretch(home);
            var bg = home.gameObject.AddComponent<Image>();
            bg.color = BackgroundColor; // raycast target: blocks dragging behind it
            homeScreen = home.gameObject;

            var safe = NewSafeArea("Home Safe Area", home);

            var title = NewText(safe, AppTitle, 90, TextAlignmentOptions.MidlineLeft);
            title.fontStyle = FontStyles.Bold;
            var trt = title.rectTransform;
            trt.anchorMin = new Vector2(0, 1);
            trt.anchorMax = new Vector2(1, 1);
            trt.offsetMin = new Vector2(50, -190);
            trt.offsetMax = new Vector2(-50, -60);

            var sub = NewText(safe, "360° room tours", 36, TextAlignmentOptions.MidlineLeft);
            sub.color = new Color(1, 1, 1, 0.6f);
            var srt = sub.rectTransform;
            srt.anchorMin = new Vector2(0, 1);
            srt.anchorMax = new Vector2(1, 1);
            srt.offsetMin = new Vector2(50, -250);
            srt.offsetMax = new Vector2(-50, -190);

            var add = MakeButton(safe, "+  New project", AccentColor, ShowNewProjectDialog);
            var art = (RectTransform)add.transform;
            art.anchorMin = new Vector2(0, 1);
            art.anchorMax = new Vector2(0.62f, 1);
            art.offsetMin = new Vector2(50, -420);
            art.offsetMax = new Vector2(-10, -290);

            var import = MakeButton(safe, "Import", NeutralColor, OnImportPressed);
            var irt = (RectTransform)import.transform;
            irt.anchorMin = new Vector2(0.62f, 1);
            irt.anchorMax = new Vector2(1, 1);
            irt.offsetMin = new Vector2(10, -420);
            irt.offsetMax = new Vector2(-50, -290);

            projectListContent = MakeScrollList(safe, new Vector2(50, 40), new Vector2(-50, -460), 24);
        }

        void BuildViewerUI()
        {
            var root = NewRect("Viewer", canvasRoot);
            Stretch(root);
            viewerRoot = root.gameObject;

            // Door markers live on a full-screen layer under everything else.
            doorLayer = NewRect("Doors", root);
            Stretch(doorLayer);

            var safe = NewSafeArea("Viewer Safe Area", root);

            // --- Menu button (top right) ---
            var menuRt = NewRect("Menu Button", safe);
            menuRt.anchorMin = menuRt.anchorMax = menuRt.pivot = new Vector2(1, 1);
            menuRt.sizeDelta = new Vector2(120, 120);
            menuRt.anchoredPosition = new Vector2(-30, -30);
            var menuImg = menuRt.gameObject.AddComponent<Image>();
            menuImg.sprite = roundedSprite;
            menuImg.type = Image.Type.Sliced;
            menuImg.color = PanelColor;
            var menuBtn = menuRt.gameObject.AddComponent<Button>();
            menuBtn.targetGraphic = menuImg;
            menuBtn.onClick.AddListener(() => SetMenuOpen(!menuPanel.activeSelf));
            for (int i = 0; i < 3; i++)
            {
                var bar = NewRect("Bar", menuRt);
                bar.anchorMin = bar.anchorMax = new Vector2(0.5f, 0.5f);
                bar.sizeDelta = new Vector2(60, 9);
                bar.anchoredPosition = new Vector2(0, (1 - i) * 20);
                var barImg = bar.gameObject.AddComponent<Image>();
                barImg.sprite = whiteSprite;
                barImg.raycastTarget = false;
            }
            menuButton = menuRt.gameObject;

            // --- Menu panel ---
            var panel = NewRect("Menu Panel", safe);
            panel.anchorMin = new Vector2(1, 0);
            panel.anchorMax = new Vector2(1, 1);
            panel.pivot = new Vector2(1, 1);
            panel.offsetMin = new Vector2(-700, 40);
            panel.offsetMax = new Vector2(-30, -170);
            var panelImg = panel.gameObject.AddComponent<Image>();
            panelImg.sprite = roundedSprite;
            panelImg.type = Image.Type.Sliced;
            panelImg.color = PanelColor;
            menuPanel = panel.gameObject;

            menuTitle = NewText(panel, "", 44, TextAlignmentOptions.MidlineLeft);
            menuTitle.fontStyle = FontStyles.Bold;
            var titleRt = menuTitle.rectTransform;
            titleRt.anchorMin = new Vector2(0, 1);
            titleRt.anchorMax = new Vector2(1, 1);
            titleRt.offsetMin = new Vector2(30, -100);
            titleRt.offsetMax = new Vector2(-30, -20);

            var homeBtn = MakeButton(panel, "Home", NeutralColor, () => { SetMenuOpen(false); ShowHome(); });
            var hrt = (RectTransform)homeBtn.transform;
            hrt.anchorMin = new Vector2(0, 1);
            hrt.anchorMax = new Vector2(0.5f, 1);
            hrt.offsetMin = new Vector2(25, -210);
            hrt.offsetMax = new Vector2(-8, -110);

            var exportBtn = MakeButton(panel, "Export", NeutralColor, () =>
            {
                SetMenuOpen(false);
                if (project != null && mode == Mode.Viewing) StartCoroutine(ExportRoutine(project));
            });
            var ert = (RectTransform)exportBtn.transform;
            ert.anchorMin = new Vector2(0.5f, 1);
            ert.anchorMax = new Vector2(1, 1);
            ert.offsetMin = new Vector2(8, -210);
            ert.offsetMax = new Vector2(-25, -110);

            addButton = MakeButton(panel, "+  Add room", AccentColor, OnAddRoomPressed);
            var addRt = (RectTransform)addButton.transform;
            addRt.anchorMin = new Vector2(0, 1);
            addRt.anchorMax = new Vector2(1, 1);
            addRt.offsetMin = new Vector2(25, -340);
            addRt.offsetMax = new Vector2(-25, -226);

            roomListContent = MakeScrollList(panel, new Vector2(25, 25), new Vector2(-25, -365), 16);
            menuPanel.SetActive(false);

            // --- Reticle: door icon fixed at screen center while placing ---
            var ret = NewRect("Door Reticle", root);
            ret.anchorMin = ret.anchorMax = new Vector2(0.5f, 0.5f);
            ret.sizeDelta = new Vector2(190, 190);
            var retImg = ret.gameObject.AddComponent<Image>();
            retImg.sprite = doorSprite;
            retImg.raycastTarget = false;
            reticle = ret.gameObject;

            // --- Placement bar (bottom) ---
            var bar2 = NewRect("Placement Bar", safe);
            bar2.anchorMin = new Vector2(0, 0);
            bar2.anchorMax = new Vector2(1, 0);
            bar2.pivot = new Vector2(0.5f, 0);
            bar2.offsetMin = new Vector2(30, 40);
            bar2.offsetMax = new Vector2(-30, 380);
            var bar2Img = bar2.gameObject.AddComponent<Image>();
            bar2Img.sprite = roundedSprite;
            bar2Img.type = Image.Type.Sliced;
            bar2Img.color = PanelColor;
            placementBar = bar2.gameObject;

            placementText = NewText(bar2, "", 34, TextAlignmentOptions.Center);
            var ptRt = placementText.rectTransform;
            ptRt.anchorMin = new Vector2(0, 1);
            ptRt.anchorMax = new Vector2(1, 1);
            ptRt.offsetMin = new Vector2(30, -190);
            ptRt.offsetMax = new Vector2(-30, -20);

            var place = MakeButton(bar2, "Place door", AccentColor, OnPlaceDoorPressed);
            var placeRt = (RectTransform)place.transform;
            placeRt.anchorMin = new Vector2(0.5f, 0);
            placeRt.anchorMax = new Vector2(1, 0);
            placeRt.offsetMin = new Vector2(10, 30);
            placeRt.offsetMax = new Vector2(-30, 150);

            var cancel = MakeButton(bar2, "Cancel", DangerColor, OnCancelPlacementPressed);
            var cancelRt = (RectTransform)cancel.transform;
            cancelRt.anchorMin = new Vector2(0, 0);
            cancelRt.anchorMax = new Vector2(0.5f, 0);
            cancelRt.offsetMin = new Vector2(30, 30);
            cancelRt.offsetMax = new Vector2(-10, 150);
            cancelButton = cancel.gameObject;

            // --- Empty state ---
            var empty = NewText(safe, "Open the menu (top right) and tap <b>Add room</b> to import your first 360° photo.", 42, TextAlignmentOptions.Center);
            empty.raycastTarget = false;
            var emptyRt = empty.rectTransform;
            emptyRt.anchorMin = emptyRt.anchorMax = new Vector2(0.5f, 0.5f);
            emptyRt.sizeDelta = new Vector2(800, 300);
            emptyState = empty.gameObject;
        }

        // Vertical scrolling list. Returns the content rect to add rows to.
        RectTransform MakeScrollList(RectTransform parent, Vector2 offsetMin, Vector2 offsetMax, float spacing)
        {
            var scrollRt = NewRect("List", parent);
            scrollRt.anchorMin = new Vector2(0, 0);
            scrollRt.anchorMax = new Vector2(1, 1);
            scrollRt.offsetMin = offsetMin;
            scrollRt.offsetMax = offsetMax;
            var scrollImg = scrollRt.gameObject.AddComponent<Image>();
            scrollImg.color = new Color(0, 0, 0, 0.001f); // catches drags so the list scrolls
            var scroll = scrollRt.gameObject.AddComponent<ScrollRect>();
            scroll.horizontal = false;
            scroll.movementType = ScrollRect.MovementType.Clamped;

            var viewport = NewRect("Viewport", scrollRt);
            Stretch(viewport);
            viewport.gameObject.AddComponent<RectMask2D>();

            var content = NewRect("Content", viewport);
            content.anchorMin = new Vector2(0, 1);
            content.anchorMax = new Vector2(1, 1);
            content.pivot = new Vector2(0.5f, 1);
            content.sizeDelta = Vector2.zero;
            var vlg = content.gameObject.AddComponent<VerticalLayoutGroup>();
            vlg.spacing = spacing;
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;
            content.gameObject.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            scroll.viewport = viewport;
            scroll.content = content;
            return content;
        }

        RectTransform NewSafeArea(string name, RectTransform parent)
        {
            var rt = NewRect(name, parent);
            Stretch(rt);
            safeAreas.Add(rt);
            appliedSafeArea = new Rect(); // force re-apply
            return rt;
        }

        void UpdateSafeArea()
        {
            Rect area = Screen.safeArea;
            if (area == appliedSafeArea || Screen.width == 0 || Screen.height == 0) return;
            appliedSafeArea = area;
            var min = new Vector2(area.xMin / Screen.width, area.yMin / Screen.height);
            var max = new Vector2(area.xMax / Screen.width, area.yMax / Screen.height);
            foreach (RectTransform rt in safeAreas)
            {
                rt.anchorMin = min;
                rt.anchorMax = max;
                rt.offsetMin = rt.offsetMax = Vector2.zero;
            }
        }

        // ---- UI helpers ----

        static RectTransform NewRect(string name, Transform parent)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.layer = 5; // UI
            go.transform.SetParent(parent, false);
            return (RectTransform)go.transform;
        }

        static void Stretch(RectTransform rt, float padding = 0f)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(padding, padding);
            rt.offsetMax = new Vector2(-padding, -padding);
        }

        static TextMeshProUGUI NewText(Transform parent, string text, float size, TextAlignmentOptions align)
        {
            var tmp = NewRect("Text", parent).gameObject.AddComponent<TextMeshProUGUI>();
            tmp.text = text;
            tmp.fontSize = size;
            tmp.alignment = align;
            tmp.color = Color.white;
            tmp.textWrappingMode = TextWrappingModes.Normal;
            tmp.overflowMode = TextOverflowModes.Ellipsis;
            return tmp;
        }

        Button MakeButton(Transform parent, string label, Color color, UnityAction onClick)
        {
            var rt = NewRect("Button " + label, parent);
            var img = rt.gameObject.AddComponent<Image>();
            img.sprite = roundedSprite;
            img.type = Image.Type.Sliced;
            img.color = color;
            var btn = rt.gameObject.AddComponent<Button>();
            btn.targetGraphic = img;
            if (onClick != null) btn.onClick.AddListener(onClick);
            var text = NewText(rt, label, 40, TextAlignmentOptions.Center);
            text.fontStyle = FontStyles.Bold;
            text.raycastTarget = false;
            Stretch(text.rectTransform);
            return btn;
        }

        // ---- Generated sprites (no image assets needed) ----

        void CreateSprites()
        {
            var white = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            var px = new Color32[16];
            for (int i = 0; i < px.Length; i++) px[i] = new Color32(255, 255, 255, 255);
            white.SetPixels32(px);
            white.Apply();
            whiteSprite = Sprite.Create(white, new Rect(0, 0, 4, 4), new Vector2(0.5f, 0.5f));

            // Rounded rectangle, 9-sliced.
            const int R = 64, radius = 24;
            var rounded = new Texture2D(R, R, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            for (int y = 0; y < R; y++)
            for (int x = 0; x < R; x++)
            {
                float cx = Mathf.Clamp(x + 0.5f, radius, R - radius);
                float cy = Mathf.Clamp(y + 0.5f, radius, R - radius);
                float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), new Vector2(cx, cy));
                float a = Mathf.Clamp01(radius - d + 0.5f);
                rounded.SetPixel(x, y, new Color(1, 1, 1, a));
            }
            rounded.Apply();
            roundedSprite = Sprite.Create(rounded, new Rect(0, 0, R, R), new Vector2(0.5f, 0.5f), 100f, 0,
                SpriteMeshType.FullRect, new Vector4(radius, radius, radius, radius));

            // Door icon: dark circle, white door frame, blue door panel, knob.
            const int S = 256;
            var door = new Texture2D(S, S, TextureFormat.RGBA32, true) { wrapMode = TextureWrapMode.Clamp };
            var c = new Vector2(S / 2f, S / 2f);
            var ring = Color.white;
            var bgCol = new Color(0.06f, 0.07f, 0.09f, 0.75f);
            for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                var p = new Vector2(x + 0.5f, y + 0.5f);
                float dist = Vector2.Distance(p, c);
                Color col = Color.clear;
                if (dist < 124f) col = dist > 114f ? ring : bgCol;
                if (x >= 82 && x < 174 && y >= 50 && y < 206) col = ring;            // frame
                if (x >= 94 && x < 162 && y >= 50 && y < 194) col = AccentColor;     // panel
                if (Vector2.Distance(p, new Vector2(148, 122)) < 8f) col = ring;     // knob
                if (dist >= 124f) col = new Color(1f, 1f, 1f, Mathf.Clamp01(125f - dist)); // soft edge
                door.SetPixel(x, y, col);
            }
            door.Apply(true);
            doorSprite = Sprite.Create(door, new Rect(0, 0, S, S), new Vector2(0.5f, 0.5f));
        }

        void OnDestroy()
        {
            if (currentTexture != null) Destroy(currentTexture);
            foreach (Room r in rooms) if (r.thumbnail != null) Destroy(r.thumbnail);
            foreach (Texture2D t in homeThumbs) if (t != null) Destroy(t);
            if (newProjectThumb != null) Destroy(newProjectThumb);
            if (sphereMaterial != null) Destroy(sphereMaterial);
        }
    }
}
