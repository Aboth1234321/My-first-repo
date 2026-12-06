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
    [Serializable]
    public class DoorData
    {
        public const string Door = "door";
        public const string Stairs = "stairs";

        public string targetRoomId;
        public string kind = Door;
        public float x, y, z;
        public bool unplaced;

        public bool laidOut;
        public float bx, by;

        public bool IsStairs { get { return kind == Stairs; } }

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
        public string floorId;
        public string imageFile;
        public string nightImageFile;
        public string thumbFile;
        public string thumbSourceFile;
        public float cropZoom, cropX, cropY;
        public List<DoorData> doors = new List<DoorData>();

        public bool laidOut;
        public float bx, by;
        public float size;
        public string color;
    }

    [Serializable]
    public class FloorData
    {
        public string id;
        public string name;
    }

    [Serializable]
    public class ProjectData
    {
        public string format;
        public int version;
        public string id;
        public string name;
        public string thumbFile;
        public bool locked;
        public long createdTicks;
        public long modifiedTicks;
        public List<FloorData> floors = new List<FloorData>();
        public List<RoomData> rooms = new List<RoomData>();
    }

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
            Sanitize(p);
            Directory.CreateDirectory(DirOf(p));
            Save(p);
            return p;
        }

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
                    string tmp = path + ".tmp";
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

        public static void CleanUnreferenced(ProjectData p)
        {
            string dir = DirOf(p);
            if (!Directory.Exists(dir)) return;
            var keep = ReferencedFiles(p);
            keep.Add(JsonName);
            keep.Add(JsonName + ".tmp");
            foreach (string file in Directory.GetFiles(dir))
            {
                if (keep.Contains(Path.GetFileName(file))) continue;
                try { File.Delete(file); } catch {  }
            }
        }

        public static string Export(ProjectData p, string extension)
        {
            string dir = DirOf(p);
            string outPath = Path.Combine(Application.temporaryCachePath, SafeFileName(p.name) + "." + extension);
            if (File.Exists(outPath)) File.Delete(outPath);

            var files = new List<string>();
            foreach (string f in ReferencedFiles(p))
                if (File.Exists(Path.Combine(dir, f))) files.Add(f);

            using (var fs = File.Create(outPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                ZipArchiveEntry jsonEntry = zip.CreateEntry(JsonName, System.IO.Compression.CompressionLevel.Optimal);
                using (var writer = new StreamWriter(jsonEntry.Open()))
                    writer.Write(JsonUtility.ToJson(p, true));

                foreach (string f in files)
                {
                    ZipArchiveEntry entry = zip.CreateEntry(f, System.IO.Compression.CompressionLevel.NoCompression);
                    using (Stream es = entry.Open())
                    using (FileStream src = File.OpenRead(Path.Combine(dir, f)))
                        src.CopyTo(es);
                }
            }
            return outPath;
        }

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
                p.locked = true;
                p.id = NewId();
                newDir = DirOf(p);
                Directory.CreateDirectory(newDir);

                HashSet<string> wanted = ReferencedFiles(p);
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

        static HashSet<string> ReferencedFiles(ProjectData p)
        {
            var set = new HashSet<string>();
            if (!string.IsNullOrEmpty(p.thumbFile)) set.Add(p.thumbFile);
            foreach (RoomData r in p.rooms)
            {
                if (!string.IsNullOrEmpty(r.imageFile)) set.Add(r.imageFile);
                if (!string.IsNullOrEmpty(r.nightImageFile)) set.Add(r.nightImageFile);
                if (!string.IsNullOrEmpty(r.thumbFile)) set.Add(r.thumbFile);
                if (!string.IsNullOrEmpty(r.thumbSourceFile)) set.Add(r.thumbSourceFile);
            }
            return set;
        }

        static void Sanitize(ProjectData p)
        {
            if (string.IsNullOrEmpty(p.name)) p.name = "Untitled project";
            if (p.rooms == null) p.rooms = new List<RoomData>();
            if (p.floors == null) p.floors = new List<FloorData>();
            p.floors.RemoveAll(f => f == null || string.IsNullOrEmpty(f.id));
            if (p.floors.Count == 0) p.floors.Add(new FloorData { id = NewId(), name = "Ground floor" });
            foreach (FloorData f in p.floors) if (string.IsNullOrEmpty(f.name)) f.name = "Floor";
            p.thumbFile = OnlyFileName(p.thumbFile);
            foreach (RoomData r in p.rooms)
            {
                if (string.IsNullOrEmpty(r.id)) r.id = NewId();
                if (string.IsNullOrEmpty(r.name)) r.name = "Room";
                if (r.doors == null) r.doors = new List<DoorData>();
                foreach (DoorData d in r.doors)
                    if (d.kind != DoorData.Stairs) d.kind = DoorData.Door;
                if (!p.floors.Exists(f => f.id == r.floorId)) r.floorId = p.floors[0].id;

                r.imageFile = OnlyFileName(r.imageFile);
                r.nightImageFile = OnlyFileName(r.nightImageFile);
                r.thumbFile = OnlyFileName(r.thumbFile);
                r.thumbSourceFile = OnlyFileName(r.thumbSourceFile);
            }
        }

        static string OnlyFileName(string f) { return string.IsNullOrEmpty(f) ? f : Path.GetFileName(f); }

        public static string SafeFileName(string name)
        {
            var chars = (name ?? "").Trim().ToCharArray();
            var invalid = Path.GetInvalidFileNameChars();
            for (int i = 0; i < chars.Length; i++)
                if (Array.IndexOf(invalid, chars[i]) >= 0) chars[i] = '_';
            string s = new string(chars).Trim();
            return s.Length == 0 ? "project" : s;
        }
    }

    public class PanoramaViewer : MonoBehaviour
    {
        const string AppTitle = "PANORAMA GATEWAY";
        const string FileExtension = "pano";

        const string PrefSensitivity = "viewer.sensitivity";
        const string PrefCreatorMode = "viewer.creatorMode";
        const string PrefArabic = "viewer.arabic";
        const string PrefTutorial = "viewer.tutorial.";

        class Room
        {
            public RoomData data;
            public Texture2D thumbnail;
        }

        class Marker
        {
            public DoorData door;
            public RectTransform rect;
            public Button button;
            public CanvasGroup group;
        }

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

        enum Mode { Viewing, PlacingForwardDoor, PlacingReturnDoor }

        [Header("Rendering")]
        [Tooltip("Filled automatically with URP/Unlit. Keeping it referenced here makes sure it is included in builds.")]
        [SerializeField] Shader sphereShader;
        [SerializeField] float sphereRadius = 10f;
        [SerializeField] int maxTextureSize = 8192;
        [Tooltip("Phones and tablets: biggest 360 photo size. Smaller saves memory and battery.")]
        [SerializeField] int mobileMaxTextureSize = 4096;

        [Header("Performance")]
        [Tooltip("Highest frames per second.")]
        [SerializeField, Range(30, 120)] int maxFps = 60;
        [Tooltip("Frames per second when nothing is moving. Saves battery.")]
        [SerializeField, Range(5, 60)] int idleFps = 20;
        [Tooltip("Seconds without touches or movement before slowing down.")]
        [SerializeField] float idleAfterSeconds = 1.5f;

        [Header("Community (leave empty to hide)")]
        [SerializeField] string communityEmail = "";
        [SerializeField] string discordLink = "";
        [SerializeField] string instagramLink = "";
        [Tooltip("Your website's home page.")]
        [SerializeField] string websiteLink = "";
        [Tooltip("Your website's FAQ page. Shown as a FAQ text link at the bottom.")]
        [SerializeField] string faqLink = "";
        [Tooltip("Shown under the Discord button.")]
        [SerializeField] string discordName = "";
        [Tooltip("Shown under the Instagram button.")]
        [SerializeField] string instagramName = "";
        [Tooltip("Shown under the website button.")]
        [SerializeField] string websiteName = "";

        [Header("Home background")]
        [Tooltip("How visible the background icons are (0 = hidden, 1 = full).")]
        [SerializeField, Range(0f, 1f)] float backgroundOpacity = 1f;

        [Header("PC")]
        [Tooltip("PC only: size of buttons and text (1 = same as phones).")]
        [SerializeField, Range(0.5f, 1f)] float pcUiScale = 0.75f;

        [Header("Look")]
        [SerializeField] float minFov = 30f;
        [SerializeField] float maxFov = 90f;
        [SerializeField] float defaultFov = 70f;

        [Header("Doors")]
        [Tooltip("Size of the door / stairs icons in the 360 view.")]
        [SerializeField] float doorIconSize = 124f;
        [Tooltip("Phone: seconds the door icons stay fully visible after you stop moving, before they turn transparent.")]
        [SerializeField, Range(0f, 10f)] float doorShowSeconds = 1f;
        [Tooltip("Phone: how visible the icons are while the camera is still (0 = hidden, 1 = full).")]
        [SerializeField, Range(0f, 1f)] float doorStillAlpha = 0.15f;
        [Tooltip("How fast the icons fade out (per second).")]
        [SerializeField] float doorFadeOutSpeed = 1.5f;
        [Tooltip("How fast the icons fade in (per second).")]
        [SerializeField] float doorFadeInSpeed = 8f;
        [Tooltip("VR: seconds to look at a door before going through it.")]
        [SerializeField] float vrGazeSeconds = 1.5f;
        [Tooltip("PC and VR: how visible the door icons are (percent) when you are not pointing or looking at them.")]
        [SerializeField, Range(0f, 100f)] float doorIdleVisibility = 35f;

        [Header("VR")]
        [Tooltip("Testing only: shows the VR button in the Unity Editor. Real PCs and tablets never get VR.")]
        [SerializeField] bool vrTestInEditor = false;
        [Tooltip("Phones only: screens bigger than this (inches, diagonal) are tablets and get no VR.")]
        [SerializeField] float vrMaxScreenInches = 7f;
        [Tooltip("VR: how close to a door you must look before it shows (degrees).")]
        [SerializeField] float vrDoorShowAngle = 25f;

        static readonly Color BackgroundColor = Hex(0x0B1120);
        static readonly Color SurfaceColor = Hex(0x111827, 0.96f);
        static readonly Color CardColor = Hex(0x1E293B);
        static readonly Color NeutralColor = Hex(0x334155);
        static readonly Color SubtleColor = Hex(0x1E293B, 0.85f);
        static readonly Color AccentColor = Hex(0x3B82F6);
        static readonly Color GradientColor = Hex(0x0A0A0B);
        static readonly Color DangerColor = Hex(0xEF4444);
        static readonly Color TextColor = Hex(0xF1F5F9);
        static readonly Color MutedTextColor = Hex(0x94A3B8);

        static Color Hex(int rgb, float alpha = 1f)
        {
            return new Color(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, alpha);
        }

        ProjectData project;
        readonly List<Room> rooms = new List<Room>();
        Room currentRoom;
        Room pendingRoom;
        bool pendingIsExisting;
        Room returnTargetRoom;
        DoorData placingDoor;
        readonly HashSet<DoorData> skippedDoors = new HashSet<DoorData>();
        TextMeshProUGUI cancelButtonText;
        string pendingKind = DoorData.Door;
        Mode mode = Mode.Viewing;
        bool transitioning;
        bool busy;
        bool dirty;
        readonly List<string> sessionFiles = new List<string>();
        bool creatorMode = true;
        float sensitivity = 1f;

        bool CanEdit { get { return creatorMode && project != null && !project.locked && !vrMode; } }

        class VrDoor
        {
            public DoorData door;
            public SpriteRenderer sprite;
            public TextMeshPro label;
        }
        const string PrefVrSeparation = "viewer.vrSeparation";
        const string PrefVrFov = "viewer.vrFov";
        static readonly object LookDown = new object();
        bool vrMode;
        Camera rightEye, vrBackCam;
        GameObject vrHud, vrDoorRoot;
        Image vrRing;
        readonly List<VrDoor> vrDoors = new List<VrDoor>();
        float vrSeparation = 0.5f, vrFov = 85f;
        float vrYawOffset, roomStartYaw, vrUiTime;
        bool vrAlign, gazeDone;
        object gazeFocus;
        float gazeTime;
        CanvasGroup topGroup;
        GameObject vrButton;
        Image vrButtonIcon;
        Sprite vrIcon, screenIcon, ringSprite, undoIcon, redoIcon;
        GameObject sensitivityBlock, vrSeparationBlock, vrFovBlock, layoutTile, barLayoutIcon;

        Camera cam;
        Material sphereMaterial;
        MeshRenderer sphereRenderer;
        Texture2D currentTexture;
        float yaw, pitch;

        bool dragging;
        int dragFingerId = -1;
        Vector2 lastPointer;
        float lastPinchDistance;
        bool swipeActive;
        bool swipeHorizontal;
        bool pageAnimating;
        Vector2 swipeStart;
        float swipeStartTime;
        float pagerX;

        TMP_FontAsset regularFont, strongFont;

        CanvasScaler scaler;
        GraphicRaycaster raycaster, doorRaycaster;
        bool keepAwake;
        RawImage homePattern;
        float dialogLift;
        GameObject viewerUndoRow, tutorialButton;
        CanvasGroup viewerUndoGroup, viewerRedoGroup;
        Sprite bookIcon, communityIcon, emailIcon, discordIcon, instagramIcon;
        readonly List<Room> layoutPicked = new List<Room>();
        bool layoutBoxing, layoutWheelPan, layoutDoublePan;
        float layoutLastEmptyClick = -1f;
        Vector2 layoutLastEmptyPos;
        RectTransform layoutBoxRect;
        readonly Dictionary<GameObject, string> shortcutTags = new Dictionary<GameObject, string>();
        RectTransform shortcutTag;
        TextMeshProUGUI shortcutTagText;
        GameObject shortcutHover;
        float shortcutHoverStart;
        RectTransform communityPanel, communityButtonRt, communityGrid;
        GameObject communityBlocker;
        TextMeshProUGUI communityEmpty;
        GameObject communityFaq;
        bool communityOpen;
        float communityAnim;
        const float CommunityWidth = 500f;
        float lastActiveTime;
        Vector3 lastMousePos;
        readonly List<KeyValuePair<TMP_InputField, TextMeshProUGUI>> rtlInputs = new List<KeyValuePair<TMP_InputField, TextMeshProUGUI>>();
        RectTransform canvasRoot;
        readonly List<RectTransform> safeAreas = new List<RectTransform>();
        Rect appliedSafeArea;
        Vector2 laidOutSize;

        GameObject viewerRoot;
        RectTransform doorLayer;
        bool nightMode;
        RectTransform topBar;
        GameObject dayNightButton;
        Image sunImage, moonImage;
        CanvasGroup doorGroup;
        float lastLookTime, lastYaw, lastPitch, lastFov;
        GameObject menuButton;
        RectTransform menuPanelRect;
        GameObject menuPanel;
        CanvasGroup menuGroup;
        bool menuOpen;
        float menuOpenAnim;
        bool menuExpanded;
        float menuWidth = 700f;
        RectTransform expandIcon;
        ScrollRect roomListScroll;
        LayoutElement headerLayout;
        RectTransform headerFull;
        CanvasGroup headerFullGroup, headerBarGroup, headerFoldGroup;
        GameObject barExportIcon, barAddIcon;
        bool headerOpen = true;
        float headerAnim = 1f;
        float scrollYAtOpen;
        TextMeshProUGUI menuTitle;
        GameObject menuExportButton;
        GameObject addButton;
        Slider sensitivitySlider;
        RectTransform roomListContent;
        GameObject reticle;
        RectTransform placementBarRect;
        GameObject placementBar;
        TextMeshProUGUI placementText;
        TextMeshProUGUI placeButtonText;
        GameObject cancelButton;
        TextMeshProUGUI emptyStateText;

        GameObject homeScreen;
        class HomePageUI
        {
            public bool creator;
            public RectTransform root, content;
            public ScrollRect scroll;
            public VerticalLayoutGroup layout;
            public GridLayoutGroup grid;
            public TextMeshProUGUI emptyText;
            public RectTransform actions;
            public GridLayoutGroup importGrid;
            public GameObject mineLabel, importLabel;
        }
        readonly HomePageUI[] homePages = new HomePageUI[2];
        RectTransform pagerViewport;
        RectTransform pager;
        RectTransform modeIndicator;
        TextMeshProUGUI clientLabel, creatorLabel;
        Image clientIcon, creatorIcon;
        float modeAnim = 1f;
        readonly List<Texture2D> homeThumbs = new List<Texture2D>();

        RectTransform dialogLayer;
        RectTransform homeSwitch, homeLang;
        GameObject openDialog;
        RectTransform openDialogBox;
        Texture2D newProjectThumb;

        Texture2D cropTex;
        RawImage cropImage;
        RectTransform cropStage, cropSquare;
        RectTransform[] cropShades;
        float cropZoom = 1f;
        Vector2 cropOffset;
        float cropPinchDist;
        Vector2 cropLastPos;
        bool cropDragging;
        bool cropInitPending;
        Vector2 cropInitNorm;

        GameObject hintBox;
        TextMeshProUGUI hintText;
        float hintHideTime = -1f;
        Image fade;

        Sprite circleSprite, roundedSprite;
        Sprite doorIcon, stairsIcon, penIcon, dotsIcon, personIcon, creatorModeIcon, menuIcon, chevronIcon;
        Sprite homeIcon, exportIcon, plusIcon, layoutIcon;
        Sprite eyeIcon, imageIcon, sizeIcon, bucketIcon, connectIcon, disconnectIcon, binIcon, closeIcon;
        Sprite sunIcon, moonIcon;
        Image reticleImage;
        Texture2D gradientTexture;
        Texture2D radialTexture;
        const float RoundedSpriteRadius = 40f;
        const float CircleSpriteRadius = 64f;

        readonly List<Marker> markers = new List<Marker>();
        readonly List<RaycastResult> raycastResults = new List<RaycastResult>();

#if UNITY_EDITOR
        void Reset() { AssignShader(); }
        void OnValidate() { AssignShader(); }
        void AssignShader()
        {
            if (sphereShader == null) sphereShader = Shader.Find("Universal Render Pipeline/Unlit");
        }
#endif

        void Awake()
        {
            sensitivity = PlayerPrefs.GetFloat(PrefSensitivity, 1f);
            vrSeparation = PlayerPrefs.GetFloat(PrefVrSeparation, 0.5f);
            vrFov = PlayerPrefs.GetFloat(PrefVrFov, 85f);
            creatorMode = PlayerPrefs.GetInt(PrefCreatorMode, 1) == 1;
            arabic = PlayerPrefs.GetInt(PrefArabic, 0) == 1;
            modeAnim = creatorMode ? 1f : 0f;

            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = maxFps;
            lastActiveTime = Time.unscaledTime;

            LoadFonts();
            CreateArt();
            SetupCamera();
            CreateSphere();
            EnsureEventSystem();
            BuildUI();
            ShowHome();
        }

        void LoadFonts()
        {
            Font inter = null, interBold = null, other = null, otherBold = null;
            TMP_FontAsset arabic = null, arabicBold = null;
            foreach (Font f in Resources.LoadAll<Font>("Fonts"))
            {
                string n = f.name.ToLowerInvariant();
                bool bold = n.Contains("bold");
                if (n.StartsWith("inter")) { if (bold) interBold = f; else inter = f; continue; }
                if (bold) { if (otherBold == null) otherBold = f; }
                else if (other == null) other = f;
                if (bold ? arabicBold != null : arabic != null) continue;
                TMP_FontAsset asset = MakeFontAsset(f, null);
                if (asset != null && asset.HasCharacter('\uFED1', false, true))
                {
                    if (bold) arabicBold = asset; else arabic = asset;
                }
            }
            if (arabic == null) arabic = arabicBold;
            if (arabicBold == null) arabicBold = arabic;
            if (arabic == null)
                Debug.LogWarning("[PanoramaViewer] No Arabic font with joined letters in Assets/Resources/Fonts. Add Vazirmatn-Regular.ttf and Vazirmatn-Bold.ttf.");

            regularFont = MakeFontAsset(inter ?? other, arabic);
            strongFont = MakeFontAsset(interBold ?? otherBold, arabicBold);
            if (regularFont == null) regularFont = strongFont ?? arabic;
            if (strongFont == null) strongFont = regularFont;
            if (regularFont == null)
                Debug.Log("[PanoramaViewer] No font in Assets/Resources/Fonts. Using the default TextMeshPro font.");
        }

        static TMP_FontAsset MakeFontAsset(Font font, TMP_FontAsset extraFallback)
        {
            if (font == null) return null;
            TMP_FontAsset asset = TMP_FontAsset.CreateFontAsset(font);
            if (asset == null) return null;
            if (asset.fallbackFontAssetTable == null) asset.fallbackFontAssetTable = new List<TMP_FontAsset>();
            if (extraFallback != null) asset.fallbackFontAssetTable.Add(extraFallback);
            if (TMP_Settings.defaultFontAsset != null) asset.fallbackFontAssetTable.Add(TMP_Settings.defaultFontAsset);
            return asset;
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

            var urpData = cam.GetComponent<UniversalAdditionalCameraData>();
            cam.allowHDR = false;
            cam.allowMSAA = false;
            if (urpData != null)
            {
                urpData.renderPostProcessing = false;
                urpData.renderShadows = false;
                urpData.antialiasing = AntialiasingMode.None;
                urpData.requiresDepthTexture = false;
                urpData.requiresColorTexture = false;
            }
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

        static Mesh BuildInwardSphere(float radius, int latSegments, int lonSegments)
        {
            int cols = lonSegments + 1;
            var verts = new Vector3[(latSegments + 1) * cols];
            var uvs = new Vector2[verts.Length];
            for (int i = 0; i <= latSegments; i++)
            {
                float theta = Mathf.PI * i / latSegments;
                for (int j = 0; j <= lonSegments; j++)
                {
                    float phi = -Mathf.PI + 2f * Mathf.PI * j / lonSegments;
                    verts[i * cols + j] = radius * new Vector3(
                        Mathf.Sin(theta) * Mathf.Sin(phi),
                        Mathf.Cos(theta),
                        Mathf.Sin(theta) * Mathf.Cos(phi));
                    uvs[i * cols + j] = new Vector2((float)j / lonSegments, 1f - (float)i / latSegments);
                }
            }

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

        void Update()
        {
            bool landscape = Screen.width > Screen.height;
            Vector2 reference = landscape ? new Vector2(1920, 1080) : new Vector2(1080, 1920);
            if (IsPC) reference /= Mathf.Clamp(pcUiScale, 0.5f, 1f);
            if (scaler.referenceResolution != reference) scaler.referenceResolution = reference;
            keepAwake = false;

            UpdateSafeArea();

            if (Input.GetKeyDown(KeyCode.Escape)) OnBackPressed();
            HandleKeys();

            if (cropTex != null) HandleCropInput();

            if (layoutOpen)
            {
                if (openDialog == null && !transitioning) HandleLayoutInput();
                else layoutPressing = false;
                UpdateLayoutView();
            }

            bool blocked = openDialog != null || transitioning || busy || layoutOpen || (vrMode && GyroOn);
            if (project != null && !blocked) HandleInput();
            else dragging = false;
            if (project == null && !blocked && !pageAnimating && !communityOpen) HandleHomeSwipe();
            else if (swipeActive) EndPageDrag(false);

            if (vrMode) UpdateVr();
            else
            {
                cam.transform.rotation = Quaternion.Euler(pitch, yaw, 0f);
                FadeDoorIcons();
            }

            if (!swipeHorizontal && !pageAnimating)
            {
                float target = creatorMode ? 1f : 0f;
                if (!Mathf.Approximately(modeAnim, target))
                {
                    keepAwake = true;
                    modeAnim = Mathf.MoveTowards(modeAnim, target, Time.unscaledDeltaTime * 6f);
                    ApplyModeVisuals();
                }
            }

            AnimateMenu();
            AnimateCommunity();
            if (homePattern != null && !Mathf.Approximately(homePattern.color.a, backgroundOpacity))
                homePattern.color = new Color(1f, 1f, 1f, backgroundOpacity);

            if (viewerUndoRow != null)
            {
                bool showUndo = !IsPC && CanEdit && mode == Mode.Viewing && !layoutOpen && currentRoom != null;
                if (viewerUndoRow.activeSelf != showUndo) viewerUndoRow.SetActive(showUndo);
            }

            if (hintHideTime > 0f && Time.unscaledTime > hintHideTime)
            {
                hintHideTime = -1f;
                hintBox.SetActive(false);
            }
        }

        void UpdateShortcutTag()
        {
            GameObject over = null;
            if (IsPC && Input.touchCount == 0 && EventSystem.current != null && openDialog == null && !Input.GetMouseButton(0))
            {
                var data = new PointerEventData(EventSystem.current) { position = Input.mousePosition };
                raycastResults.Clear();
                raycaster.Raycast(data, raycastResults);
                if (raycastResults.Count > 0)
                {
                    Transform t = raycastResults[0].gameObject.transform;
                    for (int i = 0; i < 4 && t != null && over == null; i++, t = t.parent)
                        if (shortcutTags.ContainsKey(t.gameObject)) over = t.gameObject;
                }
            }
            if (over != shortcutHover) { shortcutHover = over; shortcutHoverStart = Time.unscaledTime; }
            bool show = over != null && Time.unscaledTime - shortcutHoverStart > 0.35f;
            if (!show)
            {
                if (shortcutTag != null && shortcutTag.gameObject.activeSelf) shortcutTag.gameObject.SetActive(false);
                if (over != null) keepAwake = true;
                return;
            }
            if (shortcutTag == null)
            {
                shortcutTag = NewRect("Shortcut", canvasRoot);
                shortcutTag.anchorMin = shortcutTag.anchorMax = new Vector2(0.5f, 0.5f);
                var bg = shortcutTag.gameObject.AddComponent<Image>();
                Pill(bg, 44f);
                bg.color = Hex(0x0F172A, 0.95f);
                bg.raycastTarget = false;
                shortcutTagText = NewText(shortcutTag, "", 24, TextAlignmentOptions.Center, true, true);
                shortcutTagText.textWrappingMode = TextWrappingModes.NoWrap;
                shortcutTagText.raycastTarget = false;
                Stretch(shortcutTagText.rectTransform);
            }
            if (shortcutTag.gameObject.activeSelf) return;
            string keys = shortcutTags[over];
            shortcutTagText.text = keys;
            shortcutTag.sizeDelta = new Vector2(Mathf.Ceil(shortcutTagText.GetPreferredValues(keys).x) + 32f, 44f);

            var corners = new Vector3[4];
            ((RectTransform)over.transform).GetWorldCorners(corners);
            Vector2 bottom, top;
            RectTransformUtility.ScreenPointToLocalPointInRectangle(canvasRoot, (corners[0] + corners[3]) * 0.5f, null, out bottom);
            RectTransformUtility.ScreenPointToLocalPointInRectangle(canvasRoot, (corners[1] + corners[2]) * 0.5f, null, out top);
            float half = canvasRoot.rect.height * 0.5f;
            bool above = top.y + 70f < half;
            shortcutTag.pivot = new Vector2(0.5f, above ? 0f : 1f);
            float x = Mathf.Clamp(top.x, -canvasRoot.rect.width * 0.5f + shortcutTag.sizeDelta.x * 0.5f + 10f,
                                         canvasRoot.rect.width * 0.5f - shortcutTag.sizeDelta.x * 0.5f - 10f);
            shortcutTag.anchoredPosition = new Vector2(x, above ? top.y + 10f : bottom.y - 10f);
            shortcutTag.SetAsLastSibling();
            shortcutTag.gameObject.SetActive(true);
        }

        void UpdateFrameRate()
        {
            Vector3 mouse = Input.mousePosition;
            bool input = Input.anyKey || Input.touchCount > 0 || Input.mouseScrollDelta.sqrMagnitude > 0f ||
                         (IsPC && (mouse - lastMousePos).sqrMagnitude > 0.5f);
            lastMousePos = mouse;
            bool moving = keepAwake || transitioning || busy || pageAnimating || swipeActive || dragging || vrMode || GyroOn ||
                          Typing() || (layoutOpen && (bobbing.Count > 0 || layoutPanAnimating || layoutPressing));
            if (input || moving) lastActiveTime = Time.unscaledTime;
            int want = Time.unscaledTime - lastActiveTime < idleAfterSeconds ? maxFps : Mathf.Min(idleFps, maxFps);
            if (Application.targetFrameRate != want) Application.targetFrameRate = want;
        }

        void FadeDoorIcons()
        {
            bool looking = dragging || !Mathf.Approximately(yaw, lastYaw) || !Mathf.Approximately(pitch, lastPitch) ||
                           !Mathf.Approximately(cam.fieldOfView, lastFov);
            lastYaw = yaw;
            lastPitch = pitch;
            lastFov = cam.fieldOfView;
            if (looking || mode != Mode.Viewing) lastLookTime = Time.unscaledTime;
            if (IsPC) { doorGroup.alpha = 1f; return; }
            float target = Time.unscaledTime - lastLookTime < doorShowSeconds ? 1f : doorStillAlpha;
            if (Mathf.Approximately(doorGroup.alpha, target)) return;
            keepAwake = true;
            float speed = target > doorGroup.alpha ? doorFadeInSpeed : doorFadeOutSpeed;
            doorGroup.alpha = Mathf.MoveTowards(doorGroup.alpha, target, Time.unscaledDeltaTime * speed);
        }

        void LateUpdate()
        {
            Vector2 size = canvasRoot.rect.size;
            if (size != laidOutSize) Relayout();

            if (cropTex != null) LayoutCrop();
            if (tipRoot != null && openDialog == tipRoot.gameObject) PositionTip();

            if (openDialogBox != null)
            {
                Vector2 box = openDialogBox.sizeDelta;
                float s = Mathf.Min(1f, (size.y - 60f) / box.y, (size.x - 40f) / box.x);
                openDialogBox.localScale = new Vector3(s, s, 1f);

                float lift = 0f;
                TMP_InputField focused = FocusedInput();
                if (!IsPC && focused != null && focused.transform.IsChildOf(openDialogBox) && Screen.height > 0)
                {
                    float perPixel = size.y / Screen.height;
                    float inputY = (focused.transform.position.y - Screen.height * 0.5f) * perPixel - dialogLift;
                    lift = Mathf.Max(0f, size.y * 0.5f - size.y * 0.22f - inputY);
                }
                if (Mathf.Abs(dialogLift - lift) > 0.5f)
                {
                    keepAwake = true;
                    dialogLift = Mathf.Lerp(dialogLift, lift, 1f - Mathf.Exp(-Time.unscaledDeltaTime * 14f));
                }
                else dialogLift = lift;
                var liftPos = new Vector2(0f, dialogLift);
                if (openDialogBox.anchoredPosition != liftPos) openDialogBox.anchoredPosition = liftPos;
            }

            if (!vrMode) foreach (Marker m in markers)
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
                float want = 1f;
                if (IsPC && mode == Mode.Viewing)
                {
                    float px = doorIconSize * 0.7f * Screen.width / Mathf.Max(1f, canvasRoot.rect.width);
                    want = Vector2.Distance(Input.mousePosition, screen) < px ? 1f : doorIdleVisibility / 100f;
                }
                if (Mathf.Approximately(m.group.alpha, want)) continue;
                keepAwake = true;
                float sp = want > m.group.alpha ? doorFadeInSpeed : doorFadeOutSpeed * 2f;
                m.group.alpha = Mathf.MoveTowards(m.group.alpha, want, Time.unscaledDeltaTime * sp);
            }

            UpdateRtlInputs();
            UpdateShortcutTag();
            UpdateFrameRate();
        }

        TMP_InputField FocusedInput()
        {
            var go = EventSystem.current != null ? EventSystem.current.currentSelectedGameObject : null;
            var field = go != null ? go.GetComponent<TMP_InputField>() : null;
            return field != null && field.isFocused ? field : null;
        }

        bool Typing()
        {
            var go = EventSystem.current != null ? EventSystem.current.currentSelectedGameObject : null;
            var field = go != null ? go.GetComponent<TMP_InputField>() : null;
            return field != null && field.isFocused;
        }

        static bool Key(KeyCode k) { return Input.GetKeyDown(k); }

        void HandleKeys()
        {
            if (!IsPC || Typing() || openDialog != null || transitioning || busy) return;
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl) ||
                        Input.GetKey(KeyCode.LeftCommand) || Input.GetKey(KeyCode.RightCommand);
            bool plus = Key(KeyCode.Equals) || Key(KeyCode.Plus) || Key(KeyCode.KeypadPlus);
            bool minus = Key(KeyCode.Minus) || Key(KeyCode.KeypadMinus);
            bool del = Key(KeyCode.Delete) || Key(KeyCode.Backspace);

            if (project == null)
            {
                if (ctrl && Key(KeyCode.N)) ShowNewProjectDialog();
                else if (ctrl && Key(KeyCode.I)) { SwitchModeAnimated(false); OnImportPressed(); }
                else if (Key(KeyCode.RightArrow)) SwitchModeAnimated(true);
                else if (Key(KeyCode.LeftArrow)) SwitchModeAnimated(false);
                return;
            }

            if (ctrl && Key(KeyCode.S)) { SaveShortcut(); return; }
            if (ctrl && Key(KeyCode.Z)) { UndoRedo(shift); return; }

            if (layoutOpen)
            {
                Vector2 center = new Vector2(Screen.width, Screen.height) / 2f;
                if (shift && Key(KeyCode.A)) OnLayoutAddRoom();
                else if (shift && Key(KeyCode.S)) OnLayoutAddStairs();
                else if (del)
                {
                    if (layoutDeleteMode) ConfirmDeleteSelection();
                    else if (layoutPicked.Count > 1 && CanEdit) { foreach (Room r in layoutPicked) deleteRooms.Add(r); AfterDeleteToggle(); }
                    else if (layoutSelected != null) ActDelete();
                }
                else if (Key(KeyCode.F2)) ActRename();
                else if (Key(KeyCode.C)) LinkPicked(true);
                else if (Key(KeyCode.D)) LinkPicked(false);
                else if (Key(KeyCode.V) || Key(KeyCode.Return)) ActView();
                else if (Key(KeyCode.L)) RequestCloseLayout();
                else if (plus) ZoomLayout(1.15f, center);
                else if (minus) ZoomLayout(1f / 1.15f, center);
                return;
            }

            if (mode != Mode.Viewing)
            {
                if (Key(KeyCode.Return) || Key(KeyCode.KeypadEnter) || Key(KeyCode.Space)) OnPlaceDoorPressed();
            }
            else if (shift && Key(KeyCode.A)) OnAddRoomPressed();
            else if (Key(KeyCode.L)) OpenLayout();
            else if (Key(KeyCode.M)) SetMenuOpen(!menuOpen);
            else if (Key(KeyCode.F2) && CanEdit && currentRoom != null) EditRoomName(currentRoom);
            else if (plus) cam.fieldOfView = Mathf.Clamp(cam.fieldOfView - 5f, minFov, maxFov);
            else if (minus) cam.fieldOfView = Mathf.Clamp(cam.fieldOfView + 5f, minFov, maxFov);

            float h = (Input.GetKey(KeyCode.RightArrow) ? 1f : 0f) - (Input.GetKey(KeyCode.LeftArrow) ? 1f : 0f);
            float v = (Input.GetKey(KeyCode.UpArrow) ? 1f : 0f) - (Input.GetKey(KeyCode.DownArrow) ? 1f : 0f);
            if ((h != 0f || v != 0f) && !layoutOpen)
            {
                yaw += h * 90f * Time.unscaledDeltaTime;
                pitch = Mathf.Clamp(pitch - v * 60f * Time.unscaledDeltaTime, -89f, 89f);
            }
        }

        void SaveShortcut()
        {
            if (!CanEdit) return;
            if (layoutOpen && rooms.Exists(r => !HasPhoto(r))) { ShowHint("Add a 360° photo to every room first.", 3f); return; }
            if (SaveNow()) ShowHint("Saved.", 2f);
        }

        void OnBackPressed()
        {
            if (busy || transitioning) return;
            if (openDialog != null)
            {
                CloseDialog();
                if (mode == Mode.Viewing) DiscardPendingRoom();
                return;
            }
            if (project == null)
            {
                if (communityOpen) { SetCommunityOpen(false); return; }
                if (IsPC) ShowConfirm("Exit app?", "Do you want to close " + AppTitle + "?", "Exit", DangerColor, QuitApp);
                return;
            }
            if (layoutOpen)
            {
                if (layoutDeleteMode || layoutLinkMode != null || layoutPicked.Count > 0) CancelLayoutMode();
                else RequestCloseLayout();
                return;
            }
            if (menuOpen) { SetMenuOpen(false); return; }
            if (vrMode) { SetVr(false); return; }
            if (mode == Mode.PlacingForwardDoor) { OnCancelPlacementPressed(); return; }
            RequestGoHome();
        }

        static void QuitApp()
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit();
#endif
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

        void HandleHomeSwipe()
        {
            bool down = false, held = false, up = false;
            Vector2 pos = Vector2.zero;
            if (Input.touchCount == 1)
            {
                Touch t = Input.GetTouch(0);
                pos = t.position;
                down = t.phase == TouchPhase.Began;
                up = t.phase == TouchPhase.Ended || t.phase == TouchPhase.Canceled;
                held = !down && !up;
            }
            else if (Input.touchCount == 0 && !Application.isMobilePlatform)
            {
                pos = Input.mousePosition;
                down = Input.GetMouseButtonDown(0);
                up = Input.GetMouseButtonUp(0);
                held = Input.GetMouseButton(0) && !down;
            }
            else
            {
                if (swipeActive) EndPageDrag(false);
                return;
            }

            if (down)
            {
                swipeActive = true;
                swipeHorizontal = false;
                swipeStart = pos;
                swipeStartTime = Time.unscaledTime;
                return;
            }
            if (!swipeActive) return;

            Vector2 d = pos - swipeStart;
            if (held && !swipeHorizontal)
            {
                float lockDistance = Screen.dpi > 0 ? Screen.dpi * 0.12f : 20f;
                if (d.magnitude > lockDistance)
                {
                    if (Mathf.Abs(d.x) > Mathf.Abs(d.y))
                    {
                        swipeHorizontal = true;
                        foreach (HomePageUI page in homePages) page.scroll.vertical = false;
                    }
                    else
                    {
                        swipeActive = false;
                        return;
                    }
                }
            }

            if (swipeHorizontal)
            {
                float scale = canvasRoot.localScale.x > 0f ? canvasRoot.localScale.x : 1f;
                float width = PageWidth();
                float x = PageBase(creatorMode) + d.x / scale;
                if (x > 0f) x *= 0.25f;
                if (x < -width) x = -width + (x + width) * 0.25f;
                SetPagerX(x);
            }

            if (up) EndPageDrag(true);
        }

        void EndPageDrag(bool released)
        {
            bool wasHorizontal = swipeHorizontal;
            swipeActive = false;
            swipeHorizontal = false;
            foreach (HomePageUI page in homePages) page.scroll.vertical = true;
            if (!wasHorizontal) return;

            float width = PageWidth();
            float moved = pagerX - PageBase(creatorMode);
            float elapsed = Mathf.Max(0.01f, Time.unscaledTime - swipeStartTime);
            bool towardOther = creatorMode ? moved > 0f : moved < 0f;
            bool flick = Mathf.Abs(moved) / elapsed > width * 1.5f;
            bool commit = released && towardOther && (Mathf.Abs(moved) > width * 0.25f || flick);
            StartCoroutine(SlidePage(commit ? !creatorMode : creatorMode));
        }

        float PageWidth()
        {
            float w = pagerViewport != null ? pagerViewport.rect.width : 0f;
            return w > 1f ? w : 1080f;
        }

        float PageBase(bool creator) { return creator ? -PageWidth() : 0f; }

        void SetPagerX(float x)
        {
            pagerX = x;
            pager.anchoredPosition = new Vector2(x, 0f);
            modeAnim = Mathf.Clamp01(-x / PageWidth());
            ApplyModeVisuals();
        }

        void LayoutPages()
        {
            float width = PageWidth();
            for (int i = 0; i < homePages.Length; i++)
            {
                RectTransform rt = homePages[i].root;
                rt.offsetMin = new Vector2(width * i, 0f);
                rt.offsetMax = new Vector2(width * i, 0f);
            }
            if (!swipeHorizontal && !pageAnimating) SetPagerX(PageBase(creatorMode));
        }

        IEnumerator SlidePage(bool toCreator)
        {
            pageAnimating = true;
            SetCreatorMode(toCreator);
            float from = pagerX, to = PageBase(toCreator);
            const float duration = 0.22f;
            for (float t = 0f; t < duration; t += Time.unscaledDeltaTime)
            {
                float e = 1f - Mathf.Pow(1f - t / duration, 3f);
                SetPagerX(Mathf.Lerp(from, to, e));
                yield return null;
            }
            SetPagerX(to);
            pageAnimating = false;
        }

        void Look(Vector2 deltaPixels)
        {
            float degPerPixel = cam.fieldOfView / Screen.height * sensitivity;
            yaw -= deltaPixels.x * degPerPixel;
            pitch += deltaPixels.y * degPerPixel;
            pitch = Mathf.Clamp(pitch, -89f, 89f);
        }

        void Zoom(float deltaFov)
        {
            cam.fieldOfView = Mathf.Clamp(cam.fieldOfView + deltaFov, minFov, maxFov);
        }

        bool IsOverOwnUI(Vector2 screenPos)
        {
            if (EventSystem.current == null) return false;
            var data = new PointerEventData(EventSystem.current) { position = screenPos };
            raycastResults.Clear();
            raycaster.Raycast(data, raycastResults);
            if (raycastResults.Count == 0 && doorRaycaster != null && doorRaycaster.isActiveAndEnabled)
                doorRaycaster.Raycast(data, raycastResults);
            return raycastResults.Count > 0;
        }

        void SetCreatorMode(bool creator)
        {
            if (creatorMode == creator) return;
            creatorMode = creator;
            PlayerPrefs.SetInt(PrefCreatorMode, creator ? 1 : 0);
            PlayerPrefs.Save();
        }

        void SwitchModeAnimated(bool creator)
        {
            if (creator == creatorMode || pageAnimating || swipeHorizontal) return;
            swipeActive = false;
            StartCoroutine(SlidePage(creator));
        }

        void ApplyModeVisuals()
        {
            float t = modeAnim;
            modeIndicator.anchorMin = new Vector2(0.5f * t, 0f);
            modeIndicator.anchorMax = new Vector2(0.5f + 0.5f * t, 1f);
            Color on = Color.white, off = MutedTextColor;
            clientLabel.color = clientIcon.color = Color.Lerp(on, off, t);
            creatorLabel.color = creatorIcon.color = Color.Lerp(off, on, t);
        }

        void ShowHome()
        {
            CloseProject();
            CloseCommunityNow();
            homeScreen.SetActive(true);
            viewerRoot.SetActive(false);
            LayoutPages();
            RefreshProjectList();
        }

        void RefreshProjectList()
        {
            foreach (HomePageUI page in homePages)
                foreach (GridLayoutGroup g in new[] { page.grid, page.importGrid })
                    if (g != null)
                        for (int i = g.transform.childCount - 1; i >= 0; i--)
                            Destroy(g.transform.GetChild(i).gameObject);
            foreach (Texture2D t in homeThumbs) if (t != null) Destroy(t);
            homeThumbs.Clear();

            List<ProjectData> projects = ProjectStore.LoadAll();
            int mine = projects.FindAll(p => !p.locked).Count, imported = projects.Count - mine;
            foreach (HomePageUI page in homePages)
            {
                bool empty = page.creator ? mine == 0 : projects.Count == 0;
                page.emptyText.gameObject.SetActive(empty);
                SetText(page.emptyText, page.creator
                    ? "No projects yet.\nTap <b>New project</b> to start."
                    : "No projects yet.\nTap <b>Import</b> to open a project file you received.");
                if (page.creator) continue;
                page.mineLabel.SetActive(mine > 0);
                page.grid.gameObject.SetActive(mine > 0);
                page.importLabel.SetActive(imported > 0);
                page.importGrid.gameObject.SetActive(imported > 0);
            }

            foreach (ProjectData p in projects)
            {
                string thumbPath = ProjectStore.FileOf(p, p.thumbFile);
                if (thumbPath == null && p.rooms.Count > 0) thumbPath = ProjectStore.FileOf(p, p.rooms[0].thumbFile);
                Texture2D tex = thumbPath != null ? LoadTexture(thumbPath, 1024) : null;
                if (tex != null) homeThumbs.Add(tex);
                foreach (HomePageUI page in homePages)
                {
                    if (page.creator && p.locked) continue;
                    BuildProjectCard(page, p, tex, (p.locked && page.importGrid != null ? page.importGrid : page.grid).transform);
                }
            }
        }

        static readonly string[] ArabicMonths =
        {
            "يناير", "فبراير", "مارس", "أبريل", "مايو", "يونيو",
            "يوليو", "أغسطس", "سبتمبر", "أكتوبر", "نوفمبر", "ديسمبر",
        };

        string FormatDate(DateTime d)
        {
            if (!arabic) return d.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
            return ArabicDigits(d.Day.ToString()) + " " + ArabicMonths[d.Month - 1] + " " + ArabicDigits(d.Year.ToString());
        }

        static string ArabicDigits(string text)
        {
            var chars = text.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
                if (chars[i] >= '0' && chars[i] <= '9') chars[i] = (char)('\u0660' + (chars[i] - '0'));
            return new string(chars);
        }

        void BuildProjectCard(HomePageUI page, ProjectData p, Texture2D tex, Transform parent)
        {
            ProjectData captured = p;
            bool editable = page.creator && !p.locked;

            var card = NewRect(p.name, parent);
            var bg = card.gameObject.AddComponent<Image>();
            Round(bg, 36f);
            bg.color = CardColor;
            card.gameObject.AddComponent<Mask>().showMaskGraphic = true;
            var btn = card.gameObject.AddComponent<Button>();
            btn.targetGraphic = bg;
            btn.onClick.AddListener(() => OpenProject(captured));

            var thumbRt = NewRect("Thumbnail", card);
            Stretch(thumbRt);
            if (tex != null)
            {
                var raw = thumbRt.gameObject.AddComponent<RawImage>();
                raw.texture = tex;
                raw.uvRect = SquareCrop(tex);
                raw.raycastTarget = false;
            }
            else
            {
                var icon = NewRect("Icon", thumbRt);
                icon.anchorMin = icon.anchorMax = new Vector2(0.5f, 0.68f);
                icon.sizeDelta = new Vector2(120, 120);
                var img = icon.gameObject.AddComponent<Image>();
                img.sprite = doorIcon;
                img.color = new Color(1, 1, 1, 0.35f);
                img.raycastTarget = false;
            }

            var grad = NewRect("Gradient", card).gameObject.AddComponent<RawImage>();
            grad.texture = gradientTexture;
            grad.color = GradientColor;
            grad.raycastTarget = false;
            var grt = grad.rectTransform;
            grt.anchorMin = Vector2.zero;
            grt.anchorMax = new Vector2(1f, 0.55f);
            grt.offsetMin = grt.offsetMax = Vector2.zero;

            string when = FormatDate(new DateTime(Math.Max(p.modifiedTicks, p.createdTicks), DateTimeKind.Utc).ToLocalTime());
            CardLine(card, p.name, 34, true, Color.white, 112f, 52f);
            CardLine(card, T(p.rooms.Count == 1 ? "{0} room" : "{0} rooms", p.rooms.Count), 26, false, new Color(1, 1, 1, 0.85f), 72f, 38f);
            CardLine(card, when, 24, false, new Color(1, 1, 1, 0.6f), 32f, 38f);

            if (p.locked)
            {
                var badge = NewRect("View only", card);
                badge.anchorMin = badge.anchorMax = badge.pivot = new Vector2(0, 1);
                badge.sizeDelta = new Vector2(170, 52);
                badge.anchoredPosition = new Vector2(20, -20);
                var badgeImg = badge.gameObject.AddComponent<Image>();
                Pill(badgeImg, 52f);
                badgeImg.color = new Color(0, 0, 0, 0.55f);
                badgeImg.raycastTarget = false;
                var badgeText = NewText(badge, "View only", 24, TextAlignmentOptions.Center, true);
                badgeText.raycastTarget = false;
                Stretch(badgeText.rectTransform);
            }

            var settings = MakeIconButton(card, dotsIcon, 88f, () => ShowProjectActions(captured, editable));
            var srt = (RectTransform)settings.transform;
            srt.anchorMin = srt.anchorMax = srt.pivot = new Vector2(1, 0);
            srt.anchoredPosition = new Vector2(-20, 22);
        }

        void CardLine(RectTransform card, string text, float size, bool strong, Color color, float bottom, float height)
        {
            var t = NewText(card, text, size, TextAlignmentOptions.BottomLeft, strong);
            t.textWrappingMode = TextWrappingModes.NoWrap;
            t.color = color;
            t.raycastTarget = false;
            var rt = t.rectTransform;
            rt.anchorMin = new Vector2(0, 0);
            rt.anchorMax = new Vector2(1, 0);
            rt.pivot = new Vector2(0, 0);
            rt.offsetMin = new Vector2(28, bottom);
            rt.offsetMax = new Vector2(-120, bottom + height);
        }

        static Rect SquareCrop(Texture tex)
        {
            float a = (float)tex.width / tex.height;
            if (a > 1f) return new Rect((1f - 1f / a) / 2f, 0f, 1f / a, 1f);
            if (a < 1f) return new Rect(0f, (1f - a) / 2f, 1f, a);
            return new Rect(0, 0, 1, 1);
        }

        void ShowProjectActions(ProjectData p, bool editable)
        {
            var actions = new List<SheetAction>();
            if (editable)
            {
                actions.Add(new SheetAction("Rename", NeutralColor, () =>
                    ShowTextDialog("Project name", p.name, "Type a name", newName =>
                    {
                        p.name = newName;
                        TrySave(p);
                        RefreshProjectList();
                    })));
                actions.Add(new SheetAction("Change thumbnail", NeutralColor, () => PickImage(path =>
                {
                    if (WriteProjectThumbnail(p, path) != null) { TrySave(p); RefreshProjectList(); }
                    else ShowHint("Could not open that image. Try a JPG or PNG.", 4f);
                })));
            }
            actions.Add(new SheetAction("Export", AccentColor, () => ChooseExport(p)));
            actions.Add(new SheetAction("Delete", DangerColor, () =>
                ShowConfirm("Delete project?", "\"" + p.name + "\" and all its rooms will be removed from this device. This cannot be undone.", "Delete", DangerColor, () =>
                {
                    try { ProjectStore.Delete(p); } catch (Exception e) { Debug.LogException(e); }
                    RefreshProjectList();
                })));
            ShowActionSheet(p.name, actions.ToArray());
        }

        void ShowNewProjectDialog()
        {
            if (!creatorMode) return;
            if (newProjectThumb != null) { Destroy(newProjectThumb); newProjectThumb = null; }

            RectTransform box = BeginDialog("New project", 900, 900);
            TMP_InputField input = MakeInputField(box, "Project name", "", new Vector2(40, -250), new Vector2(-40, -130));

            var label = NewText(box, "Thumbnail (optional)", 32, TextAlignmentOptions.MidlineLeft);
            label.color = MutedTextColor;
            var lrt = label.rectTransform;
            lrt.anchorMin = new Vector2(0, 1);
            lrt.anchorMax = new Vector2(1, 1);
            lrt.offsetMin = new Vector2(40, -330);
            lrt.offsetMax = new Vector2(-40, -270);

            var previewFrame = NewRect("Preview", box);
            previewFrame.anchorMin = previewFrame.anchorMax = previewFrame.pivot = new Vector2(0, 1);
            previewFrame.sizeDelta = new Vector2(330, 330);
            previewFrame.anchoredPosition = new Vector2(40, -350);
            var frameImg = previewFrame.gameObject.AddComponent<Image>();
            Round(frameImg, 28f);
            frameImg.color = CardColor;
            previewFrame.gameObject.AddComponent<Mask>().showMaskGraphic = true;
            var preview = NewRect("Image", previewFrame).gameObject.AddComponent<RawImage>();
            Stretch(preview.rectTransform);
            preview.color = new Color(1, 1, 1, 0);
            preview.raycastTarget = false;

            var choose = MakePillButton(box, "Choose image", NeutralColor, 112f, null);
            var crt = (RectTransform)choose.transform;
            crt.anchorMin = crt.anchorMax = crt.pivot = new Vector2(1, 1);
            crt.sizeDelta = new Vector2(400, 112);
            crt.anchoredPosition = new Vector2(-40, -459);
            choose.onClick.AddListener(() => PickImage(path =>
            {
                if (preview == null) return;
                Texture2D src = LoadTexture(path, 2048);
                if (src == null) { ShowHint("Could not open that image. Try a JPG or PNG.", 4f); return; }
                if (newProjectThumb != null) Destroy(newProjectThumb);
                newProjectThumb = ResizeCrop(src, 768, 768, false);
                Destroy(src);
                preview.texture = newProjectThumb;
                preview.color = Color.white;
            }));

            AddButtonRow(box,
                new SheetAction("Cancel", NeutralColor, CloseDialog),
                new SheetAction("Create", AccentColor, () =>
                {
                    string name = input.text.Trim();
                    if (name.Length == 0) name = "Untitled project";
                    try
                    {
                        ProjectData p = ProjectStore.Create(name);
                        if (newProjectThumb != null)
                        {
                            File.WriteAllBytes(ProjectStore.FileOf(p, "thumb.jpg"), newProjectThumb.EncodeToJPG(88));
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
                }));
            EndDialog();
            input.Select();
            input.ActivateInputField();
            input.ActivateInputField();
        }

        string WriteProjectThumbnail(ProjectData p, string imagePath)
        {
            Texture2D src = LoadTexture(imagePath, 2048);
            if (src == null) return null;
            Texture2D thumb = ResizeCrop(src, 768, 768, false);
            Destroy(src);
            try
            {
                File.WriteAllBytes(ProjectStore.FileOf(p, "thumb.jpg"), thumb.EncodeToJPG(88));
                p.thumbFile = "thumb.jpg";
                return p.thumbFile;
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                return null;
            }
            finally
            {
                Destroy(thumb);
            }
        }

        void OnImportPressed()
        {
            if (busy) return;
            if (IsPC)
            {
                string file = PcOpenFile("Import a project", new SFB.ExtensionFilter("PANORAMA GATEWAY project", "pano", "door"),
                                         new SFB.ExtensionFilter("All files", "*"));
                if (file != null) StartCoroutine(ImportRoutine(file));
                return;
            }
            if (NativeFilePicker.IsFilePickerBusy()) return;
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
            yield return null;

            string message;
            try
            {
                ProjectData p = ProjectStore.Import(path);
                message = "Imported \"" + p.name + "\" (view only).";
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
            if (creatorMode) SwitchModeAnimated(false);
            ShowHint(message, 4f);
        }

        IEnumerator ExportRoutine(ProjectData p)
        {
            if (busy) yield break;
            if (!IsPC && !NativeFilePicker.CanExportFiles())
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
            SaveOrShare(outPath, FileExtension, success =>
            {
                busy = false;
                ShowHint(success ? "Project exported." : "Export cancelled.", 3f);
            });
        }

        void ChooseExport(ProjectData p)
        {
            ShowActionSheet("Export",
                new SheetAction("Project file (.pano)", AccentColor, () => { CloseDialog(); StartCoroutine(ExportRoutine(p)); }),
                new SheetAction("Web page (.html)", NeutralColor, () =>
                    ShowActionSheet("Web page quality",
                        new SheetAction("Max (original photos)", NeutralColor, () => { CloseDialog(); StartCoroutine(HtmlExportRoutine(p, 0)); }),
                        new SheetAction("High (4096 px)", AccentColor, () => { CloseDialog(); StartCoroutine(HtmlExportRoutine(p, 4096)); }),
                        new SheetAction("Light (2048 px, small file)", NeutralColor, () => { CloseDialog(); StartCoroutine(HtmlExportRoutine(p, 2048)); }))));
        }

        const string HtmlHead = @"<!DOCTYPE html>
<html lang='__LANG__'><head><meta charset='utf-8'>
<meta name='viewport' content='width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no'>
<title>__TITLE__</title>
<style>
html,body{margin:0;height:100%;overflow:hidden;background:#000;font-family:system-ui,-apple-system,'Segoe UI',Roboto,Arial,sans-serif;color:#F1F5F9;touch-action:none;user-select:none;-webkit-user-select:none}
canvas{position:fixed;left:0;top:0;width:100%;height:100%;display:block;cursor:grab}
#doors{position:fixed;left:0;top:0;right:0;bottom:0;pointer-events:none;overflow:hidden}
.door{position:absolute;width:60px;height:60px;margin:-30px 0 0 -30px;pointer-events:auto;cursor:pointer;transition:transform .15s}
.door:hover{transform:scale(1.12)}
.door svg{width:60px;height:60px;filter:drop-shadow(0 2px 4px rgba(0,0,0,.6))}
.door span{position:absolute;top:62px;left:50%;transform:translateX(-50%);white-space:nowrap;background:rgba(10,18,33,.72);padding:5px 12px;border-radius:99px;font-size:13px;font-weight:600}
#top{position:fixed;top:16px;right:16px;display:flex;gap:10px;z-index:3}
.btn{width:52px;height:52px;border-radius:50%;background:rgba(17,24,39,.96);border:0;color:#F1F5F9;display:flex;align-items:center;justify-content:center;cursor:pointer;font-size:22px;padding:0}
#menu{position:fixed;top:80px;right:16px;width:320px;max-width:calc(100vw - 32px);max-height:calc(100vh - 100px);overflow:auto;background:rgba(17,24,39,.96);border-radius:22px;padding:14px;box-sizing:border-box;display:none;z-index:3}
#menu.open{display:block}
#menu h2{margin:4px 6px 10px;font-size:18px;text-align:center}
#menu h3{margin:14px 8px 6px;font-size:12px;letter-spacing:2px;color:#94A3B8;text-transform:uppercase}
.room{display:block;width:100%;text-align:start;background:#1E293B;border:0;color:#F1F5F9;padding:12px 14px;border-radius:14px;margin:6px 0;font-size:15px;cursor:pointer;font-family:inherit}
.room.cur{background:#3B82F6}
#fade{position:fixed;left:0;top:0;right:0;bottom:0;background:#000;opacity:1;transition:opacity .25s;pointer-events:none;z-index:2}
</style></head><body>
<canvas id='c'></canvas><div id='doors'></div><div id='fade'></div>
<div id='top'><button class='btn' id='nb'></button><button class='btn' id='mb'>&#9776;</button></div>
<div id='menu'></div>
<script>
var IMG=[
";
        const string HtmlTail = @"
(function(){
var cv=document.getElementById('c'),gl=cv.getContext('webgl')||cv.getContext('experimental-webgl');
var doorsEl=document.getElementById('doors'),fadeEl=document.getElementById('fade'),menu=document.getElementById('menu'),nb=document.getElementById('nb');
var yaw=0,pitch=0,fov=70,night=false,cur=null,busy=false,markers=[],tex=null,cache={};
var R=Math.PI/180;
function sh(type,src){var s=gl.createShader(type);gl.shaderSource(s,src);gl.compileShader(s);return s;}
var pr=gl.createProgram();
gl.attachShader(pr,sh(gl.VERTEX_SHADER,'attribute vec2 p;varying vec2 v;void main(){v=p;gl_Position=vec4(p,0.0,1.0);}'));
gl.attachShader(pr,sh(gl.FRAGMENT_SHADER,'#ifdef GL_FRAGMENT_PRECISION_HIGH\nprecision highp float;\n#else\nprecision mediump float;\n#endif\n'+
'varying vec2 v;uniform sampler2D t;uniform float yw,pt,th,asp;'+
'void main(){vec3 d=normalize(vec3(v.x*th*asp,v.y*th,1.0));'+
'float y1=d.y*cos(pt)-d.z*sin(pt);float z1=d.y*sin(pt)+d.z*cos(pt);'+
'float x2=d.x*cos(yw)+z1*sin(yw);float z2=-d.x*sin(yw)+z1*cos(yw);'+
'float u=atan(x2,z2)/6.2831853+0.5;float w=acos(clamp(y1,-1.0,1.0))/3.1415927;'+
'gl_FragColor=texture2D(t,vec2(u,w));}'));
gl.linkProgram(pr);gl.useProgram(pr);
var buf=gl.createBuffer();gl.bindBuffer(gl.ARRAY_BUFFER,buf);
gl.bufferData(gl.ARRAY_BUFFER,new Float32Array([-1,-1,1,-1,-1,1,-1,1,1,-1,1,1]),gl.STATIC_DRAW);
var loc=gl.getAttribLocation(pr,'p');gl.enableVertexAttribArray(loc);gl.vertexAttribPointer(loc,2,gl.FLOAT,false,0,0);
var uY=gl.getUniformLocation(pr,'yw'),uP=gl.getUniformLocation(pr,'pt'),uT=gl.getUniformLocation(pr,'th'),uA=gl.getUniformLocation(pr,'asp');
var maxTex=gl.getParameter(gl.MAX_TEXTURE_SIZE);
function room(id){for(var i=0;i<P.rooms.length;i++)if(P.rooms[i].id===id)return P.rooms[i];return null;}
function imgOf(r){return night&&r.night>=0?r.night:r.img;}
function upload(img){
 var src=img;
 if(img.width>maxTex||img.height>maxTex){var k=Math.min(maxTex/img.width,maxTex/img.height);var c2=document.createElement('canvas');c2.width=Math.floor(img.width*k);c2.height=Math.floor(img.height*k);c2.getContext('2d').drawImage(img,0,0,c2.width,c2.height);src=c2;}
 if(!tex)tex=gl.createTexture();
 gl.bindTexture(gl.TEXTURE_2D,tex);
 gl.texImage2D(gl.TEXTURE_2D,0,gl.RGB,gl.RGB,gl.UNSIGNED_BYTE,src);
 gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MIN_FILTER,gl.LINEAR);gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_MAG_FILTER,gl.LINEAR);
 gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_S,gl.CLAMP_TO_EDGE);gl.texParameteri(gl.TEXTURE_2D,gl.TEXTURE_WRAP_T,gl.CLAMP_TO_EDGE);
}
function load(i,done){if(cache[i]){done(cache[i]);return;}var im=new Image();im.onload=function(){cache={};cache[i]=im;done(im);};im.src=IMG[i];}
var ICON_DOOR=""<svg viewBox='0 0 64 64'><circle cx='32' cy='32' r='30' fill='rgba(17,24,39,.85)'/><rect x='22' y='14' width='20' height='36' rx='2' fill='none' stroke='#fff' stroke-width='3.5'/><circle cx='37' cy='33' r='2.4' fill='#fff'/></svg>"";
var ICON_STAIRS=""<svg viewBox='0 0 64 64'><circle cx='32' cy='32' r='30' fill='rgba(17,24,39,.85)'/><path d='M14 46h10v-8h10v-8h10v-8h8' fill='none' stroke='#fff' stroke-width='3.5' stroke-linejoin='round' stroke-linecap='round'/></svg>"";
function buildDoors(){
 doorsEl.innerHTML='';markers=[];
 cur.doors.forEach(function(d){var t=room(d.t);if(!t)return;
  var el=document.createElement('div');el.className='door';el.innerHTML=d.s?ICON_STAIRS:ICON_DOOR;
  var sp=document.createElement('span');sp.textContent=t.name;el.appendChild(sp);
  el.onclick=function(e){e.stopPropagation();go(t.id,true);};
  doorsEl.appendChild(el);markers.push({el:el,x:d.x,y:d.y,z:d.z});});
}
function buildMenu(){
 menu.innerHTML='';var h=document.createElement('h2');h.textContent=P.title;menu.appendChild(h);
 P.floors.forEach(function(f){var list=P.rooms.filter(function(r){return r.floor===f.id;});if(!list.length)return;
  var h3=document.createElement('h3');h3.textContent=f.name;menu.appendChild(h3);
  list.forEach(function(r){var b=document.createElement('button');b.className='room'+(r===cur?' cur':'');b.textContent=r.name;
   b.onclick=function(){menu.classList.remove('open');go(r.id,false);};menu.appendChild(b);});});
}
function go(id,keep){
 var r=room(id);if(!r||busy||(r===cur&&keep))return;busy=true;fadeEl.style.opacity=1;
 setTimeout(function(){load(imgOf(r),function(im){upload(im);cur=r;if(!keep)yaw=0;pitch=0;fov=70;buildDoors();buildMenu();fadeEl.style.opacity=0;busy=false;});},250);
}
function setNight(n){night=n;nb.innerHTML=night?'&#9790;':'&#9728;';nb.title=night?P.labels.night:P.labels.day;if(cur){var c=cur;busy=true;load(imgOf(c),function(im){upload(im);busy=false;});}}
if(P.rooms.some(function(r){return r.night>=0;}))setNight(false);else nb.style.display='none';
document.getElementById('mb').onclick=function(){menu.classList.toggle('open');};
var ptrs={},lastDist=0;
function look(dx,dy){var k=fov/Math.max(1,innerHeight);yaw-=dx*k;pitch=Math.max(-89,Math.min(89,pitch-dy*k));}
cv.addEventListener('pointerdown',function(e){ptrs[e.pointerId]={x:e.clientX,y:e.clientY};cv.setPointerCapture(e.pointerId);menu.classList.remove('open');lastDist=0;});
cv.addEventListener('pointermove',function(e){var p=ptrs[e.pointerId];if(!p)return;var ids=Object.keys(ptrs);
 if(ids.length===1){look(e.clientX-p.x,e.clientY-p.y);}
 p.x=e.clientX;p.y=e.clientY;
 if(ids.length===2){var a=ptrs[ids[0]],b=ptrs[ids[1]];var d=Math.hypot(a.x-b.x,a.y-b.y);if(lastDist>0)fov=Math.max(30,Math.min(90,fov*lastDist/d));lastDist=d;}});
function up(e){delete ptrs[e.pointerId];lastDist=0;}
cv.addEventListener('pointerup',up);cv.addEventListener('pointercancel',up);
cv.addEventListener('wheel',function(e){e.preventDefault();fov=Math.max(30,Math.min(90,fov+e.deltaY*0.05));},{passive:false});
function frame(){
 var dpr=Math.min(2,window.devicePixelRatio||1),W=innerWidth,H=innerHeight;
 if(cv.width!==Math.floor(W*dpr)||cv.height!==Math.floor(H*dpr)){cv.width=Math.floor(W*dpr);cv.height=Math.floor(H*dpr);}
 gl.viewport(0,0,cv.width,cv.height);
 var th=Math.tan(fov*R/2),asp=W/H,yw=yaw*R,pt=pitch*R;
 if(tex){gl.uniform1f(uY,yw);gl.uniform1f(uP,pt);gl.uniform1f(uT,th);gl.uniform1f(uA,asp);gl.drawArrays(gl.TRIANGLES,0,6);}
 var cy=Math.cos(yw),sy=Math.sin(yw),cp=Math.cos(pt),sp=Math.sin(pt);
 markers.forEach(function(m){var x1=m.x*cy-m.z*sy,z1=m.x*sy+m.z*cy,y2=m.y*cp+z1*sp,z2=-m.y*sp+z1*cp;
  if(z2<0.05){m.el.style.display='none';return;}m.el.style.display='block';
  m.el.style.left=((x1/(z2*th*asp)+1)/2*W)+'px';m.el.style.top=((1-y2/(z2*th))/2*H)+'px';});
 requestAnimationFrame(frame);
}
if(!gl){document.body.innerHTML='<p style=padding:20px>WebGL is not available in this browser.</p>';return;}
requestAnimationFrame(frame);
go(P.start,false);
})();
</script></body></html>
";

        static string Js(string text)
        {
            var sb = new System.Text.StringBuilder("'");
            foreach (char c in text ?? "")
            {
                if (c == '\\' || c == '\'') sb.Append('\\').Append(c);
                else if (c == '<') sb.Append("\\x3c");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') { }
                else sb.Append(c);
            }
            return sb.Append('\'').ToString();
        }

        static string HtmlEscape(string text)
        {
            return (text ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        }

        static string Num(float v) { return v.ToString("0.#####", System.Globalization.CultureInfo.InvariantCulture); }

        IEnumerator HtmlExportRoutine(ProjectData p, int maxWidth)
        {
            if (busy) yield break;
            if (!IsPC && !NativeFilePicker.CanExportFiles())
            {
                ShowHint("Export is not supported on this device.", 4f);
                yield break;
            }
            busy = true;
            ShowHint("Preparing web page...", -1f);
            yield return null;
            yield return null;

            string outPath = Path.Combine(Application.temporaryCachePath, ProjectStore.SafeFileName(p.name) + ".html");
            bool ok = false;
            StreamWriter w = null;
            try
            {
                if (File.Exists(outPath)) File.Delete(outPath);
                w = new StreamWriter(outPath, false, new System.Text.UTF8Encoding(false));
                w.Write(HtmlHead.Replace("__TITLE__", HtmlEscape(p.name)).Replace("__LANG__", arabic ? "ar" : "en"));
            }
            catch (Exception e) { Debug.LogException(e); }

            var index = new Dictionary<string, int>();
            var roomJson = new List<string>();
            string start = null;
            if (w != null)
            {
                foreach (RoomData r in p.rooms)
                {
                    int img = -1, nightImg = -1;
                    foreach (bool isNight in new[] { false, true })
                    {
                        string path = ProjectStore.FileOf(p, isNight ? r.nightImageFile : r.imageFile);
                        if (path == null || !File.Exists(path)) continue;
                        int at;
                        if (!index.TryGetValue(path, out at))
                        {
                            string url = null;
                            try { url = PhotoDataUrl(path, maxWidth); }
                            catch (Exception e) { Debug.LogException(e); }
                            yield return null;
                            if (url == null) continue;
                            at = index.Count;
                            index[path] = at;
                            try { w.Write(Js(url) + ",\n"); }
                            catch (Exception e) { Debug.LogException(e); }
                        }
                        if (isNight) nightImg = at; else img = at;
                    }
                    if (img < 0) continue;
                    if (start == null) start = r.id;
                    var doors = new List<string>();
                    foreach (DoorData d in r.doors)
                    {
                        if (d.unplaced) continue;
                        Vector3 dir = d.Direction.normalized;
                        doors.Add("{t:" + Js(d.targetRoomId) + ",s:" + (d.IsStairs ? "1" : "0") +
                                  ",x:" + Num(dir.x) + ",y:" + Num(dir.y) + ",z:" + Num(dir.z) + "}");
                    }
                    roomJson.Add("{id:" + Js(r.id) + ",name:" + Js(r.name) + ",floor:" + Js(r.floorId) +
                                 ",img:" + img + ",night:" + nightImg + ",doors:[" + string.Join(",", doors.ToArray()) + "]}");
                }

                try
                {
                    var floors = new List<string>();
                    foreach (FloorData f in p.floors) floors.Add("{id:" + Js(f.id) + ",name:" + Js(f.name) + "}");
                    w.Write("];\nvar P={title:" + Js(p.name) + ",start:" + Js(start) +
                            ",labels:{rooms:" + Js(T("Rooms")) + ",day:" + Js(T("Day")) + ",night:" + Js(T("Night")) + "}" +
                            ",floors:[" + string.Join(",", floors.ToArray()) + "],rooms:[" + string.Join(",", roomJson.ToArray()) + "]};\n");
                    w.Write(HtmlTail);
                    ok = start != null;
                }
                catch (Exception e) { Debug.LogException(e); }
                try { w.Close(); } catch { }
            }

            if (!ok)
            {
                busy = false;
                try { File.Delete(outPath); } catch { }
                ShowHint("Export failed.", 4f);
                yield break;
            }

            hintBox.SetActive(false);
            SaveOrShare(outPath, "html", success =>
            {
                busy = false;
                ShowHint(success ? "Web page exported." : "Export cancelled.", 3f);
            });
        }

        static string PhotoDataUrl(string path, int maxWidth)
        {
            byte[] bytes;
            string mime = "image/jpeg";
            if (maxWidth <= 0)
            {
                bytes = File.ReadAllBytes(path);
                if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) mime = "image/png";
            }
            else
            {
                Texture2D tex = LoadTexture(path, maxWidth);
                if (tex == null) return null;
                bytes = tex.EncodeToJPG(maxWidth >= 4096 ? 90 : 82);
                Destroy(tex);
            }
            return "data:" + mime + ";base64," + Convert.ToBase64String(bytes);
        }

        void OpenProject(ProjectData p)
        {
            CloseProject();
            project = p;
            dirty = false;
            sessionFiles.Clear();
            ProjectStore.CleanUnreferenced(p);

            foreach (RoomData rd in p.rooms)
            {
                var room = new Room { data = rd };
                string thumbPath = ProjectStore.FileOf(p, rd.thumbFile);
                if (thumbPath != null) room.thumbnail = LoadTexture(thumbPath, 1024);
                rooms.Add(room);
            }

            homeScreen.SetActive(false);
            viewerRoot.SetActive(true);
            mode = Mode.Viewing;
            yaw = pitch = 0f;
            ResetUndo();
            RefreshMenu();
            RefreshUI();

            Room first = FirstRoomWithPhoto();
            if (first != null) StartCoroutine(EnterRoom(first, null, null));
        }

        void CloseProject()
        {
            if (project == null) return;

            SetVr(false);
            pendingRoom = null;
            pendingIsExisting = false;
            returnTargetRoom = null;
            placingDoor = null;
            skippedDoors.Clear();
            mode = Mode.Viewing;
            hideLayoutWhenBlack = false;
            nightMode = false;
            ResetLayoutModes();
            bubbles.Clear();
            HideLayoutNow();

            ClearMarkers();
            foreach (Room r in rooms) if (r.thumbnail != null) Destroy(r.thumbnail);
            rooms.Clear();
            currentRoom = null;
            if (currentTexture != null) { Destroy(currentTexture); currentTexture = null; }
            sphereMaterial.mainTexture = null;
            sphereRenderer.enabled = false;
            menuOpen = false;
            menuOpenAnim = 0f;
            menuPanel.SetActive(false);
            hintBox.SetActive(false);
            project = null;
            dirty = false;
            sessionFiles.Clear();
            ResetUndo();
        }

        void RequestGoHome()
        {
            if (project == null) return;
            if (mode == Mode.PlacingForwardDoor) OnCancelPlacementPressed();
            if (!dirty) { ShowHome(); return; }

            RectTransform box = BeginDialog("Save changes?", 900, 470);
            AddMessage(box, "You have unsaved changes in \"" + project.name + "\".");
            AddButtonRow(box,
                new SheetAction("Discard", DangerColor, () => { CloseDialog(); DiscardChanges(); ShowHome(); }),
                new SheetAction("Cancel", NeutralColor, CloseDialog),
                new SheetAction("Save", AccentColor, () => { CloseDialog(); if (SaveNow()) ShowHome(); }));
            EndDialog();
        }

        bool SaveNow()
        {
            if (project == null) return false;
            try
            {
                ProjectStore.Save(project);
                dirty = false;
                sessionFiles.Clear();
                return true;
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                ShowHint("Could not save. Is the device storage full?", 4f);
                return false;
            }
        }

        void DiscardChanges()
        {
            foreach (string f in sessionFiles)
            {
                try { if (File.Exists(f)) File.Delete(f); } catch {  }
            }
            sessionFiles.Clear();
            dirty = false;
        }

        readonly List<string> undoStack = new List<string>(), redoStack = new List<string>();
        string undoBase;
        bool restoringUndo;
        int lastDirtyFrame = -1;
        const int UndoLimit = 30;
        CanvasGroup undoGroup, redoGroup;

        void MarkDirty()
        {
            dirty = true;
            if (project == null || undoBase == null) return;
            string now = JsonUtility.ToJson(project);
            if (now == undoBase) return;
            if (restoringUndo) { undoBase = now; return; }
            if (Time.frameCount != lastDirtyFrame || undoStack.Count == 0)
            {
                undoStack.Add(undoBase);
                if (undoStack.Count > UndoLimit) undoStack.RemoveAt(0);
            }
            redoStack.Clear();
            undoBase = now;
            lastDirtyFrame = Time.frameCount;
            RefreshUndoButtons();
        }

        void ResetUndo()
        {
            undoStack.Clear();
            redoStack.Clear();
            undoBase = project != null ? JsonUtility.ToJson(project) : null;
            RefreshUndoButtons();
        }

        void RefreshUndoButtons()
        {
            if (undoGroup == null) return;
            undoGroup.alpha = undoStack.Count > 0 ? 1f : 0.4f;
            redoGroup.alpha = redoStack.Count > 0 ? 1f : 0.4f;
            if (viewerUndoGroup != null)
            {
                viewerUndoGroup.alpha = undoGroup.alpha;
                viewerRedoGroup.alpha = redoGroup.alpha;
            }
        }

        void UndoRedo(bool redo)
        {
            if (!CanEdit || mode != Mode.Viewing || transitioning || busy || openDialog != null || pendingRoom != null) return;
            var from = redo ? redoStack : undoStack;
            var to = redo ? undoStack : redoStack;
            if (from.Count == 0) { ShowHint(redo ? "Nothing to redo." : "Nothing to undo.", 1.5f); return; }
            string target = from[from.Count - 1];
            from.RemoveAt(from.Count - 1);
            to.Add(undoBase);
            undoBase = target;
            restoringUndo = true;
            try { RestoreSnapshot(target); }
            finally { restoringUndo = false; }
            dirty = true;
            RefreshUndoButtons();
            ShowHint(redo ? "Redo" : "Undo", 1f);
        }

        void RestoreSnapshot(string json)
        {
            string curId = currentRoom != null ? currentRoom.data.id : null;
            string curPhoto = currentRoom != null ? ActivePhotoFile(currentRoom) : null;
            var old = new Dictionary<string, Room>();
            foreach (Room r in rooms) old[r.data.id] = r;
            JsonUtility.FromJsonOverwrite(json, project);
            var reused = new HashSet<Texture2D>();
            rooms.Clear();
            foreach (RoomData rd in project.rooms)
            {
                var room = new Room { data = rd };
                Room was;
                if (old.TryGetValue(rd.id, out was) && was.data.thumbFile == rd.thumbFile && was.thumbnail != null)
                    room.thumbnail = was.thumbnail;
                else
                {
                    string thumbPath = ProjectStore.FileOf(project, rd.thumbFile);
                    if (thumbPath != null) room.thumbnail = LoadTexture(thumbPath, 1024);
                }
                if (room.thumbnail != null) reused.Add(room.thumbnail);
                rooms.Add(room);
            }
            foreach (Room r in old.Values) if (r.thumbnail != null && !reused.Contains(r.thumbnail)) Destroy(r.thumbnail);

            currentRoom = curId != null ? FindRoom(curId) : null;
            if (currentRoom != null && !HasPhoto(currentRoom)) currentRoom = null;
            if (currentRoom == null)
            {
                if (currentTexture != null) { Destroy(currentTexture); currentTexture = null; }
                sphereMaterial.mainTexture = null;
                sphereRenderer.enabled = false;
                Room first = FirstRoomWithPhoto();
                if (first != null && !layoutOpen) StartCoroutine(EnterRoom(first, null, null));
            }
            else if (ActivePhotoFile(currentRoom) != curPhoto)
            {
                Texture2D tex = LoadRoomPhoto(currentRoom);
                if (tex != null) ShowPhoto(tex);
            }

            if (!project.floors.Exists(f => f.id == layoutFloorId)) layoutFloorId = project.floors[0].id;
            ResetLayoutModes();
            RebuildMarkers();
            RefreshMenu();
            RefreshUI();
            if (layoutOpen) RebuildLayout();
        }

        void TrySave(ProjectData p)
        {
            try { ProjectStore.Save(p); }
            catch (Exception e)
            {
                Debug.LogException(e);
                ShowHint("Could not save. Is the device storage full?", 4f);
            }
        }

        void OnViewerExportPressed()
        {
            SetMenuOpen(false);
            if (project == null || mode != Mode.Viewing) return;
            if (!dirty) { ChooseExport(project); return; }
            ShowConfirm("Save and export?", "Your changes will be saved before exporting.", "Save & export", AccentColor, () =>
            {
                if (SaveNow()) ChooseExport(project);
            });
        }

        Room FindRoom(string id)
        {
            foreach (Room r in rooms) if (r.data.id == id) return r;
            return null;
        }

        void OnAddRoomPressed()
        {
            if (!CanEdit || mode != Mode.Viewing || transitioning || busy) return;
            SetMenuOpen(false);

            ShowAddRoom();
        }

        void DiscardPendingRoom()
        {
            if (pendingRoom == null) return;
            if (!pendingIsExisting) DeleteRoomFiles(pendingRoom);
            pendingRoom = null;
            pendingIsExisting = false;
            RefreshUI();
        }

        string FloorName(string floorId)
        {
            FloorData f = project.floors.Find(x => x.id == floorId);
            return f != null ? f.name : "";
        }

        void ShowExistingRoomPicker()
        {
            if (!CanEdit || currentRoom == null) return;
            var others = rooms.FindAll(r => r != currentRoom && r.data.floorId == currentRoom.data.floorId);
            if (others.Count == 0) { ShowAddRoom(); return; }
            ShowRoomPicker("Pick a room", others,
                r => currentRoom.data.doors.Exists(d => d.targetRoomId == r.data.id) ? "Already connected" : FloorName(r.data.floorId),
                r => ShowLinkKindDialog(r, DoorData.Door),
                new SheetAction("Back", NeutralColor, ShowAddRoom));
        }

        void ShowRoomPicker(string title, List<Room> list, Func<Room, string> subtitle, Action<Room> onPick, params SheetAction[] buttons)
        {
            const float rowH = 136f, gap = 16f;
            float listH = list.Count == 0 ? 0f : Mathf.Min(list.Count * (rowH + gap) - gap, 4.5f * (rowH + gap));
            RectTransform box = BeginDialog(title, 900, 130f + listH + 30f + 152f);

            var viewport = NewRect("Viewport", box);
            viewport.anchorMin = new Vector2(0, 1);
            viewport.anchorMax = new Vector2(1, 1);
            viewport.offsetMin = new Vector2(40, -125f - listH);
            viewport.offsetMax = new Vector2(-40, -125f);
            viewport.gameObject.AddComponent<RectMask2D>();
            viewport.gameObject.AddComponent<Image>().color = new Color(0, 0, 0, 0);

            var content = NewRect("Content", viewport);
            content.anchorMin = new Vector2(0, 1);
            content.anchorMax = new Vector2(1, 1);
            content.pivot = new Vector2(0.5f, 1);
            content.sizeDelta = Vector2.zero;
            var vlg = content.gameObject.AddComponent<VerticalLayoutGroup>();
            vlg.spacing = gap;
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;
            content.gameObject.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            var scroll = viewport.gameObject.AddComponent<ScrollRect>();
            scroll.viewport = viewport;
            scroll.content = content;
            scroll.horizontal = false;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            scroll.scrollSensitivity = 40f;

            foreach (Room r in list)
            {
                Room captured = r;
                var row = NewRect(r.data.name, content);
                row.gameObject.AddComponent<LayoutElement>().preferredHeight = rowH;
                var bg = row.gameObject.AddComponent<Image>();
                Round(bg, 28f);
                bg.color = CardColor;
                var btn = row.gameObject.AddComponent<Button>();
                btn.targetGraphic = bg;
                btn.onClick.AddListener(() => onPick(captured));

                var frame = NewRect("Thumbnail", row);
                frame.anchorMin = frame.anchorMax = frame.pivot = new Vector2(0, 0.5f);
                frame.sizeDelta = new Vector2(104, 104);
                frame.anchoredPosition = new Vector2(16, 0);
                var frameImg = frame.gameObject.AddComponent<Image>();
                Round(frameImg, 18f);
                frameImg.raycastTarget = false;
                frame.gameObject.AddComponent<Mask>().showMaskGraphic = false;
                var thumb = NewRect("Image", frame).gameObject.AddComponent<RawImage>();
                Stretch(thumb.rectTransform);
                thumb.texture = r.thumbnail;
                if (r.thumbnail != null) thumb.uvRect = SquareCrop(r.thumbnail);
                thumb.raycastTarget = false;

                var name = NewText(row, r.data.name, 34, TextAlignmentOptions.BottomLeft, true);
                name.textWrappingMode = TextWrappingModes.NoWrap;
                name.raycastTarget = false;
                var nrt = name.rectTransform;
                nrt.anchorMin = new Vector2(0, 0.5f);
                nrt.anchorMax = new Vector2(1, 1);
                nrt.offsetMin = new Vector2(144, 0);
                nrt.offsetMax = new Vector2(-20, -16);
                var sub = NewText(row, subtitle(r), 26, TextAlignmentOptions.TopLeft);
                sub.color = MutedTextColor;
                sub.textWrappingMode = TextWrappingModes.NoWrap;
                sub.raycastTarget = false;
                var srt = sub.rectTransform;
                srt.anchorMin = new Vector2(0, 0);
                srt.anchorMax = new Vector2(1, 0.5f);
                srt.offsetMin = new Vector2(144, 16);
                srt.offsetMax = new Vector2(-20, -6);
            }

            AddButtonRow(box, buttons);
            EndDialog();
        }

        void ShowLinkKindDialog(Room target, string kind)
        {
            bool isDoor = kind == DoorData.Door;

            RectTransform box = BeginDialog("Connect to " + target.data.name, 900, 130f + 56f + 104f + 36f + 152f + 40f);
            float y = -125f;
            AddSectionLabel(box, "Connect with", ref y);
            var kinds = NewRect("Kind", box);
            kinds.anchorMin = new Vector2(0, 1);
            kinds.anchorMax = new Vector2(1, 1);
            kinds.offsetMin = new Vector2(40, y - 104f);
            kinds.offsetMax = new Vector2(-40, y);
            var hlg = kinds.gameObject.AddComponent<HorizontalLayoutGroup>();
            hlg.spacing = 16f;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = true;
            hlg.childForceExpandHeight = true;
            MakeKindButton(kinds, "Door", doorIcon, isDoor, () => ShowLinkKindDialog(target, DoorData.Door));
            MakeKindButton(kinds, "Stairs", stairsIcon, !isDoor, () => ShowLinkKindDialog(target, DoorData.Stairs));

            AddButtonRow(box,
                new SheetAction("Back", NeutralColor, ShowExistingRoomPicker),
                new SheetAction("Continue", AccentColor, () =>
                {
                    CloseDialog();
                    pendingRoom = target;
                    pendingIsExisting = true;
                    pendingKind = kind;
                    BeginForwardPlacement(target);
                }));
            EndDialog();
        }

        string NextFloorName()
        {
            return "Floor " + project.floors.Count;
        }

        static void SetDisabled(Button button)
        {
            button.interactable = false;
            var colors = button.colors;
            colors.disabledColor = Color.white;
            button.colors = colors;
            ((Image)button.targetGraphic).color = Hex(0x1E293B, 0.6f);
            foreach (var t in button.GetComponentsInChildren<TextMeshProUGUI>()) t.alpha = 0.35f;
            foreach (var i in button.GetComponentsInChildren<Image>())
                if (i != button.targetGraphic) i.color = new Color(1, 1, 1, 0.35f);
        }

        void AddSectionLabel(RectTransform box, string text, ref float y)
        {
            var label = NewText(box, text, 30, TextAlignmentOptions.BottomLeft);
            label.color = MutedTextColor;
            label.raycastTarget = false;
            var rt = label.rectTransform;
            rt.anchorMin = new Vector2(0, 1);
            rt.anchorMax = new Vector2(1, 1);
            rt.offsetMin = new Vector2(48, y - 48f);
            rt.offsetMax = new Vector2(-40, y);
            y -= 56f;
        }

        void MakeKindButton(Transform parent, string label, Sprite icon, bool selected, UnityAction onClick)
        {
            var btn = MakePillButton(parent, label, selected ? AccentColor : NeutralColor, 104f, onClick, 32f);
            var text = btn.GetComponentInChildren<TextMeshProUGUI>();
            text.rectTransform.offsetMin = new Vector2(70, text.rectTransform.offsetMin.y);
            var iconRt = NewRect("Icon", btn.transform);
            iconRt.anchorMin = iconRt.anchorMax = new Vector2(0.5f, 0.5f);
            iconRt.sizeDelta = new Vector2(60, 60);
            iconRt.anchoredPosition = new Vector2(-70, 0);
            var img = iconRt.gameObject.AddComponent<Image>();
            img.sprite = icon;
            img.preserveAspect = true;
            img.raycastTarget = false;
        }

        void SetPlacementVisuals(string kind, string message)
        {
            bool stairs = kind == DoorData.Stairs;
            reticleImage.sprite = stairs ? stairsIcon : doorIcon;
            SetText(placeButtonText, stairs ? "Place stairs" : "Place door");
            SetText(placementText, message);
        }

        void BeginForwardPlacement(Room room)
        {
            string thing = pendingKind == DoorData.Stairs ? "stairs" : "door";
            mode = Mode.PlacingForwardDoor;
            SetPlacementVisuals(pendingKind, "Drag to move the photo until the " + thing + " icon sits on the " + thing +
                " to <b>" + room.data.name + "</b>, then tap Place " + thing + ".");
            hintBox.SetActive(false);
            RefreshUI();
        }

        void AddRoom(Room room)
        {
            rooms.Add(room);
            project.rooms.Add(room.data);

            EnsureProjectThumbnail(room.data);
            MarkDirty();
        }

        void EnsureProjectThumbnail(RoomData data)
        {
            if (!string.IsNullOrEmpty(project.thumbFile) || string.IsNullOrEmpty(data.imageFile)) return;
            string imgPath = ProjectStore.FileOf(project, data.imageFile);
            string thumbPath = ProjectStore.FileOf(project, "thumb.jpg");
            bool existed = File.Exists(thumbPath);
            if (WriteProjectThumbnail(project, imgPath) != null && !existed) sessionFiles.Add(thumbPath);
        }

        Room CreateEmptyRoom(string floorId)
        {
            var data = new RoomData { id = ProjectStore.NewId(), name = NextRoomName(), floorId = floorId };
            var room = new Room { data = data };
            rooms.Add(room);
            project.rooms.Add(data);
            MarkDirty();
            return room;
        }

        string NextRoomName()
        {
            for (int n = rooms.Count + 1; ; n++)
            {
                string name = "Room " + n;
                if (!rooms.Exists(r => r.data.name == name)) return name;
            }
        }

        bool Connected(Room a, Room b)
        {
            return a.data.doors.Exists(d => d.targetRoomId == b.data.id) || b.data.doors.Exists(d => d.targetRoomId == a.data.id);
        }

        void ConnectRooms(Room a, Room b)
        {
            if (a == b) return;
            string kind = a.data.floorId == b.data.floorId ? DoorData.Door : DoorData.Stairs;
            if (!a.data.doors.Exists(d => d.targetRoomId == b.data.id))
                a.data.doors.Add(new DoorData { targetRoomId = b.data.id, kind = kind, unplaced = true });
            if (!b.data.doors.Exists(d => d.targetRoomId == a.data.id))
                b.data.doors.Add(new DoorData { targetRoomId = a.data.id, kind = kind, unplaced = true });
            MarkDirty();
        }

        void DisconnectRooms(Room a, Room b)
        {
            a.data.doors.RemoveAll(d => d.targetRoomId == b.data.id);
            b.data.doors.RemoveAll(d => d.targetRoomId == a.data.id);
            MarkDirty();
            RebuildMarkers();
        }

        void DeleteRoom(Room room)
        {
            foreach (Room r in rooms) r.data.doors.RemoveAll(d => d.targetRoomId == room.data.id);
            rooms.Remove(room);
            project.rooms.Remove(room.data);
            if (room.thumbnail != null) Destroy(room.thumbnail);
            room.thumbnail = null;
            if (currentRoom == room)
            {
                currentRoom = null;
                if (currentTexture != null) { Destroy(currentTexture); currentTexture = null; }
                sphereMaterial.mainTexture = null;
                sphereRenderer.enabled = false;
            }
            MarkDirty();
            RebuildMarkers();
            RefreshMenu();
            RefreshUI();
        }

        void OnPlaceDoorPressed()
        {
            if (!CanEdit) return;
            Vector3 dir = cam.transform.forward.normalized;

            if (mode == Mode.PlacingForwardDoor && pendingRoom != null)
            {
                Room newRoom = pendingRoom;
                bool existing = pendingIsExisting;
                pendingRoom = null;
                pendingIsExisting = false;
                DoorData waiting = existing ? currentRoom.data.doors.Find(d => d.unplaced && d.targetRoomId == newRoom.data.id) : null;
                if (waiting != null) { waiting.Direction = dir; waiting.unplaced = false; waiting.kind = pendingKind; }
                else currentRoom.data.doors.Add(new DoorData { targetRoomId = newRoom.data.id, kind = pendingKind, Direction = dir });
                if (existing) MarkDirty();
                else AddRoom(newRoom);
                mode = Mode.Viewing;
                RebuildMarkers();
                RefreshMenu();
                RefreshUI();
                string thing = pendingKind == DoorData.Stairs ? "stairs" : "door";
                ShowHint("Tap the " + thing + " to go to <b>" + newRoom.data.name + "</b>.", -1f);
            }
            else if (mode == Mode.PlacingReturnDoor && placingDoor != null)
            {
                placingDoor.Direction = dir;
                placingDoor.unplaced = false;
                placingDoor = null;
                returnTargetRoom = null;
                MarkDirty();
                RebuildMarkers();
                if (!StartNextDoorPlacement())
                    ShowHint((pendingKind == DoorData.Stairs ? "Stairs" : "Door") + " placed. Drag to look around.", 3f);
            }
        }

        void OnCancelPlacementPressed()
        {
            if (mode == Mode.PlacingReturnDoor)
            {
                if (placingDoor != null) skippedDoors.Add(placingDoor);
                placingDoor = null;
                returnTargetRoom = null;
                StartNextDoorPlacement();
                return;
            }
            if (mode != Mode.PlacingForwardDoor) return;
            if (!pendingIsExisting) DeleteRoomFiles(pendingRoom);
            pendingRoom = null;
            pendingIsExisting = false;
            mode = Mode.Viewing;
            RefreshUI();
        }

        static bool HasPhoto(Room r) { return r != null && !string.IsNullOrEmpty(r.data.imageFile); }

        Room FirstRoomWithPhoto()
        {
            return rooms.Find(r => HasPhoto(r));
        }

        void GoThroughDoor(DoorData door)
        {
            if (mode != Mode.Viewing || transitioning) return;
            Room target = FindRoom(door.targetRoomId);
            if (target == null) return;
            if (!HasPhoto(target)) { ShowHint("<b>" + target.data.name + "</b> has no 360° photo yet.", 3f); return; }
            StartCoroutine(EnterRoom(target, currentRoom, door));
        }

        void JumpToRoom(Room room)
        {
            SetMenuOpen(false);
            if (room == currentRoom || transitioning || mode != Mode.Viewing) return;
            if (!HasPhoto(room)) { ShowHint("<b>" + room.data.name + "</b> has no 360° photo yet.", 3f); return; }
            StartCoroutine(EnterRoom(room, null, null));
        }

        bool StartNextDoorPlacement()
        {
            if (CanEdit && currentRoom != null)
            {
                foreach (DoorData d in currentRoom.data.doors)
                {
                    if (!d.unplaced || skippedDoors.Contains(d)) continue;
                    Room target = FindRoom(d.targetRoomId);
                    if (target == null) continue;
                    placingDoor = d;
                    returnTargetRoom = target;
                    pendingKind = d.IsStairs ? DoorData.Stairs : DoorData.Door;
                    string thing = d.IsStairs ? "stairs" : "door";
                    mode = Mode.PlacingReturnDoor;
                    SetPlacementVisuals(pendingKind, "Place the " + thing + " to <b>" + target.data.name +
                        "</b>: drag until the " + thing + " icon sits on it, then tap Place " + thing + ".");
                    RefreshUI();
                    return true;
                }
            }
            placingDoor = null;
            returnTargetRoom = null;
            mode = Mode.Viewing;
            RefreshUI();
            return false;
        }

        IEnumerator EnterRoom(Room room, Room cameFrom, DoorData cameThrough)
        {
            transitioning = true;
            dragging = false;
            fade.raycastTarget = true;
            yield return Fade(0f, 1f, 0.25f);
            if (hideLayoutWhenBlack) { hideLayoutWhenBlack = false; HideLayoutNow(); }

            if (project == null) { yield return Fade(1f, 0f, 0.1f); fade.raycastTarget = false; transitioning = false; yield break; }

            Texture2D tex = LoadRoomPhoto(room);
            if (tex == null)
            {
                ShowHint("Could not load " + room.data.name + ".", 4f);
            }
            else
            {
                ShowPhoto(tex);
                sphereRenderer.enabled = true;
                currentRoom = room;
            }

            pitch = 0f;
            if (cameFrom == null) yaw = 0f;
            roomStartYaw = yaw;
            vrAlign = true;
            cam.fieldOfView = defaultFov;
            hintBox.SetActive(false);

            skippedDoors.Clear();
            if (CanEdit && cameFrom != null && currentRoom == room && !room.data.doors.Exists(d => d.targetRoomId == cameFrom.data.id))
            {
                string kind = cameThrough != null && cameThrough.IsStairs ? DoorData.Stairs : DoorData.Door;
                room.data.doors.Add(new DoorData { targetRoomId = cameFrom.data.id, kind = kind, unplaced = true });
                MarkDirty();
            }
            if (currentRoom == room) StartNextDoorPlacement();

            RebuildMarkers();
            RefreshMenu();
            RefreshUI();
            lastLookTime = Time.unscaledTime;
            doorGroup.alpha = 1f;

            yield return Fade(1f, 0f, 0.25f);
            fade.raycastTarget = false;
            transitioning = false;
            if (mode == Mode.Viewing) ShowViewerTutorial();
        }

        struct Tip
        {
            public string text;
            public Func<RectTransform> target;
            public Tip(string text, Func<RectTransform> target) { this.text = text; this.target = target; }
        }

        static RectTransform Live(GameObject go) { return go != null && go.activeInHierarchy ? (RectTransform)go.transform : null; }

        void ShowViewerTutorial(bool force = false)
        {
            var steps = new List<Tip>();
            if (IsPC)
            {
                steps.Add(new Tip("Drag with the mouse to look around. Scroll to zoom. The arrow keys turn the view too.", null));
                if (markers.Count > 0)
                    steps.Add(new Tip("Click a door or stairs icon to walk to the next room.", () => markers.Count > 0 ? Live(markers[0].rect.gameObject) : null));
                steps.Add(new Tip("The menu at the top right (or press M) has all rooms, the Layout and Export.", () => Live(menuButton)));
                if (CanEdit)
                {
                    steps.Add(new Tip("To add the next room, open the menu and click <b>+ Add room</b> (or press Shift+A), then place its door in the photo.", () => Live(menuButton)));
                    steps.Add(new Tip("Press Ctrl+Z to undo and Ctrl+Shift+Z to redo. Ctrl+S saves.", null));
                }
                if (dayNightButton.activeInHierarchy) steps.Add(new Tip("The sun / moon button switches to night photos when a room has one.", () => Live(dayNightButton)));
                steps.Add(new Tip("Click the book button any time to see these tips again. Esc goes back.", () => Live(tutorialButton)));
            }
            else
            {
                steps.Add(new Tip("Drag to look around. Pinch to zoom.", null));
                if (markers.Count > 0)
                    steps.Add(new Tip("Tap a door or stairs icon to walk to the next room.", () => markers.Count > 0 ? Live(markers[0].rect.gameObject) : null));
                steps.Add(new Tip("The menu at the top right has all rooms, the Layout and Export.", () => Live(menuButton)));
                if (CanEdit)
                {
                    steps.Add(new Tip("To add the next room, open the menu, tap <b>+ Add room</b>, then place its door in the photo.", () => Live(menuButton)));
                    steps.Add(new Tip("Undo and redo are at the top left.", () => viewerUndoRow != null && viewerUndoRow.activeInHierarchy ? (RectTransform)viewerUndoRow.transform : null));
                }
                if (dayNightButton.activeInHierarchy) steps.Add(new Tip("The sun / moon button switches to night photos when a room has one.", () => Live(dayNightButton)));
                if (vrButton.activeInHierarchy)
                    steps.Add(new Tip("Tap the VR button and put your phone in a headset. Look at a door for a moment to go through it. Look down to face the start view again.", () => Live(vrButton)));
                steps.Add(new Tip("Tap the book button any time to see these tips again.", () => Live(tutorialButton)));
            }
            ShowTutorial(CanEdit ? "viewer.creator" : "viewer.client", force, steps.ToArray());
        }

        void ShowLayoutTutorial(bool force = false)
        {
            Func<RectTransform> circle = () => bubbles.Count > 0 ? bubbles[0].rect : null;
            var steps = new List<Tip> { new Tip("Each circle is a room and each line is a door between two rooms. Floors are at the top.", circle) };
            if (IsPC)
            {
                if (CanEdit)
                {
                    steps.Add(new Tip("Click a circle to select it. Shift+click, or drag a box on empty space, to select more. Drag selected circles to move them together.", circle));
                    steps.Add(new Tip("With two circles selected, press C to connect them or D to disconnect them. Right-click a circle or floor to delete it.", circle));
                }
                else steps.Add(new Tip("Click a room to view it in 360°.", circle));
                steps.Add(new Tip("Hold the mouse wheel and drag to move around, or double-click empty space and drag. Scroll to zoom.", null));
            }
            else
            {
                steps.Add(new Tip(CanEdit ? "Tap a circle for its tools. Hold a circle to delete. Drag a circle to move it." : "Tap a room to view it in 360°.", circle));
                steps.Add(new Tip("Drag the empty space to move around. Pinch to zoom.", null));
            }
            ShowTutorial(CanEdit ? "layout.creator" : "layout.client", force, steps.ToArray());
        }

        void ShowTutorial(string id, bool force, params Tip[] steps)
        {
            if (vrMode || steps.Length == 0) return;
            if (openDialog != null && !(force && tipRoot != null && openDialog == tipRoot.gameObject)) return;
            if (!force && (PlayerPrefs.GetInt(PrefTutorial + "skip", 0) == 1 || PlayerPrefs.GetInt(PrefTutorial + id, 0) == 1)) return;
            PlayerPrefs.SetInt(PrefTutorial + id, 1);
            ShowTutorialStep(steps, 0);
        }

        RectTransform tipRoot, tipBubble, tipArrow, tipTarget;
        RectTransform[] tipShades, tipEdges;

        RectTransform[] TipRects(RectTransform root, int count, Color color)
        {
            var list = new RectTransform[count];
            for (int i = 0; i < count; i++)
            {
                var img = NewRect("Part", root).gameObject.AddComponent<Image>();
                img.color = color;
                img.raycastTarget = false;
                list[i] = img.rectTransform;
            }
            return list;
        }

        void ShowTutorialStep(Tip[] steps, int i)
        {
            CloseDialog();
            bool last = i == steps.Length - 1;
            var root = NewRect("Tutorial", dialogLayer);
            Stretch(root);
            root.gameObject.AddComponent<Image>().color = new Color(0, 0, 0, 0);
            openDialog = root.gameObject;
            tipRoot = root;
            if (i == 0) StartCoroutine(FadeInGroup(root.gameObject.AddComponent<CanvasGroup>(), 0.8f));
            tipShades = TipRects(root, 4, new Color(0, 0, 0, 0.62f));
            tipEdges = TipRects(root, 4, AccentColor);
            Color bubbleColor = Hex(0x1E293B);
            tipArrow = TipRects(root, 1, bubbleColor)[0];
            tipArrow.sizeDelta = new Vector2(34, 34);
            tipArrow.localEulerAngles = new Vector3(0, 0, 45);

            float w = Mathf.Min(640f, SafeWidth() - 60f);
            tipBubble = NewRect("Tip", root);
            tipBubble.anchorMin = tipBubble.anchorMax = new Vector2(0.5f, 0.5f);
            var bg = tipBubble.gameObject.AddComponent<Image>();
            Round(bg, 28f);
            bg.color = bubbleColor;

            var count = NewText(tipBubble, T("Tip {0} of {1}", i + 1, steps.Length), 22, TextAlignmentOptions.TopLeft, true);
            count.color = MutedTextColor;
            count.raycastTarget = false;
            var text = NewText(tipBubble, steps[i].text, 28, TextAlignmentOptions.TopLeft);
            text.raycastTarget = false;
            float textH = Mathf.Ceil(text.GetPreferredValues(text.text, w - 56f, 0f).y) + 6f;
            float h = 24f + 30f + 10f + textH + 22f + 80f + 24f;
            tipBubble.sizeDelta = new Vector2(w, h);
            foreach (var t in new[] { count, text })
            {
                t.rectTransform.anchorMin = new Vector2(0, 1);
                t.rectTransform.anchorMax = new Vector2(1, 1);
                t.rectTransform.pivot = new Vector2(0.5f, 1);
            }
            count.rectTransform.offsetMin = new Vector2(28, -54);
            count.rectTransform.offsetMax = new Vector2(-28, -24);
            text.rectTransform.offsetMin = new Vector2(28, -64 - textH);
            text.rectTransform.offsetMax = new Vector2(-28, -64);

            var row = NewRect("Buttons", tipBubble);
            row.anchorMin = new Vector2(0, 0);
            row.anchorMax = new Vector2(1, 0);
            row.pivot = new Vector2(0.5f, 0);
            row.offsetMin = new Vector2(24, 24);
            row.offsetMax = new Vector2(-24, 104);
            var hlg = row.gameObject.AddComponent<HorizontalLayoutGroup>();
            hlg.spacing = 16;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = true;
            hlg.childForceExpandHeight = true;
            MakePillButton(row, "Skip tutorial", NeutralColor, 80f, () => { PlayerPrefs.SetInt(PrefTutorial + "skip", 1); CloseDialog(); }, 26f);
            MakePillButton(row, last ? "Got it" : "Next", AccentColor, 80f, () =>
            {
                if (last) CloseDialog();
                else ShowTutorialStep(steps, i + 1);
            }, 26f);

            tipTarget = steps[i].target != null ? steps[i].target() : null;
            PositionTip();
        }

        void PositionTip()
        {
            Rect rr = tipRoot.rect;
            Vector2 size = tipBubble.sizeDelta;
            bool has = tipTarget != null && tipTarget.gameObject.activeInHierarchy;
            foreach (RectTransform e in tipEdges) e.gameObject.SetActive(has);
            tipArrow.gameObject.SetActive(has);
            if (!has)
            {
                SetShade(tipShades[0], rr.min, rr.max);
                for (int k = 1; k < 4; k++) SetShade(tipShades[k], Vector2.zero, Vector2.zero);
                tipBubble.anchoredPosition = Vector2.zero;
                return;
            }
            var c = new Vector3[4];
            tipTarget.GetWorldCorners(c);
            Vector2 min = (Vector2)tipRoot.InverseTransformPoint(c[0]) - Vector2.one * 14f;
            Vector2 max = (Vector2)tipRoot.InverseTransformPoint(c[2]) + Vector2.one * 14f;
            SetShade(tipShades[0], new Vector2(rr.xMin, max.y), new Vector2(rr.xMax, rr.yMax));
            SetShade(tipShades[1], new Vector2(rr.xMin, rr.yMin), new Vector2(rr.xMax, min.y));
            SetShade(tipShades[2], new Vector2(rr.xMin, min.y), new Vector2(min.x, max.y));
            SetShade(tipShades[3], new Vector2(max.x, min.y), new Vector2(rr.xMax, max.y));
            const float e5 = 5f;
            SetShade(tipEdges[0], new Vector2(min.x - e5, max.y), new Vector2(max.x + e5, max.y + e5));
            SetShade(tipEdges[1], new Vector2(min.x - e5, min.y - e5), new Vector2(max.x + e5, min.y));
            SetShade(tipEdges[2], new Vector2(min.x - e5, min.y), new Vector2(min.x, max.y));
            SetShade(tipEdges[3], new Vector2(max.x, min.y), new Vector2(max.x + e5, max.y));

            float cx = (min.x + max.x) / 2f;
            bool below = (min.y + max.y) / 2f > 0f;
            float bx = Mathf.Clamp(cx, rr.xMin + 30f + size.x / 2f, rr.xMax - 30f - size.x / 2f);
            float by = below ? min.y - 34f - size.y / 2f : max.y + 34f + size.y / 2f;
            by = Mathf.Clamp(by, rr.yMin + 30f + size.y / 2f, rr.yMax - 30f - size.y / 2f);
            tipBubble.anchoredPosition = new Vector2(bx, by);
            tipArrow.anchorMin = tipArrow.anchorMax = new Vector2(0.5f, 0.5f);
            tipArrow.anchoredPosition = new Vector2(Mathf.Clamp(cx, bx - size.x / 2f + 44f, bx + size.x / 2f - 44f),
                below ? by + size.y / 2f : by - size.y / 2f);
            tipArrow.SetAsLastSibling();
            tipBubble.SetAsLastSibling();
        }

        IEnumerator FadeInGroup(CanvasGroup group, float duration)
        {
            group.alpha = 0f;
            for (float t = 0f; t < duration && group != null; t += Time.unscaledDeltaTime)
            {
                keepAwake = true;
                group.alpha = Mathf.SmoothStep(0f, 1f, t / duration);
                yield return null;
            }
            if (group != null) group.alpha = 1f;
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

        bool VrAvailable
        {
            get
            {
                if (Application.isEditor) return vrTestInEditor;
                if (!Application.isMobilePlatform) return false;
                float dpi = Screen.dpi;
                if (dpi <= 0f) return true;
                float inches = Mathf.Sqrt((float)Screen.width * Screen.width + (float)Screen.height * Screen.height) / dpi;
                return inches < vrMaxScreenInches;
            }
        }

        bool GyroOn { get { return SystemInfo.supportsGyroscope && Input.gyro.enabled; } }

        void OnVrButton()
        {
            if (vrMode) { SetVr(false); return; }
            ShowConfirm("Are you sure?", "Switch to VR? Put your phone in a VR headset. Tap the screen to show the buttons.",
                "Enter VR", AccentColor, () => SetVr(true));
        }

        void SetVr(bool on)
        {
            if (vrMode == on) return;
            vrMode = on;
            SetMenuOpen(false);
            EnsureVrRig();
            if (on)
            {
                Screen.orientation = ScreenOrientation.LandscapeLeft;
                Screen.sleepTimeout = SleepTimeout.NeverSleep;
                if (SystemInfo.supportsGyroscope) Input.gyro.enabled = true;
                vrAlign = true;
                vrUiTime = Time.unscaledTime;
            }
            else
            {
                Screen.orientation = ScreenOrientation.AutoRotation;
                Screen.sleepTimeout = SleepTimeout.SystemSetting;
                if (SystemInfo.supportsGyroscope) Input.gyro.enabled = false;
                cam.rect = new Rect(0f, 0f, 1f, 1f);
                cam.fieldOfView = defaultFov;
                pitch = Mathf.Clamp(pitch, -89f, 89f);
                topGroup.alpha = 1f;
                topGroup.interactable = topGroup.blocksRaycasts = true;
            }
            gazeFocus = null;
            gazeTime = 0f;
            vrRing.fillAmount = 0f;
            rightEye.gameObject.SetActive(on);
            vrBackCam.gameObject.SetActive(on);
            vrHud.SetActive(on);
            vrDoorRoot.SetActive(on);
            doorLayer.gameObject.SetActive(!on);
            RebuildMarkers();
            RefreshMenu();
            RefreshUI();
        }

        void EnsureVrRig()
        {
            if (rightEye != null) return;

            vrBackCam = new GameObject("VR Background").AddComponent<Camera>();
            vrBackCam.cullingMask = 0;
            vrBackCam.clearFlags = CameraClearFlags.SolidColor;
            vrBackCam.backgroundColor = Color.black;
            vrBackCam.depth = cam.depth - 1f;
            vrBackCam.gameObject.SetActive(false);

            rightEye = new GameObject("VR Right Eye").AddComponent<Camera>();
            rightEye.CopyFrom(cam);
            rightEye.transform.SetParent(cam.transform, false);
            rightEye.transform.localPosition = Vector3.zero;
            rightEye.transform.localRotation = Quaternion.identity;
            rightEye.depth = cam.depth + 1f;
            foreach (Camera c in new[] { vrBackCam, rightEye })
            {
                UniversalAdditionalCameraData data;
                if (!c.TryGetComponent(out data)) data = c.gameObject.AddComponent<UniversalAdditionalCameraData>();
                data.renderPostProcessing = false;
            }
            rightEye.gameObject.SetActive(false);

            var hud = new GameObject("VR Dot", typeof(RectTransform));
            hud.transform.SetParent(cam.transform, false);
            var canvas = hud.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            var hrt = (RectTransform)hud.transform;
            hrt.sizeDelta = new Vector2(100, 100);
            hrt.localPosition = new Vector3(0f, 0f, 2f);
            hrt.localScale = Vector3.one * 0.002f;
            var back = NewRect("Ring Back", hrt).gameObject.AddComponent<Image>();
            var ring = NewRect("Ring", hrt).gameObject.AddComponent<Image>();
            var dot = NewRect("Dot", hrt).gameObject.AddComponent<Image>();
            foreach (Image im in new[] { back, ring, dot })
            {
                im.raycastTarget = false;
                im.rectTransform.sizeDelta = new Vector2(64, 64);
                im.sprite = ringSprite;
            }
            back.color = new Color(1f, 1f, 1f, 0.2f);
            ring.color = AccentColor;
            ring.type = Image.Type.Filled;
            ring.fillMethod = Image.FillMethod.Radial360;
            ring.fillOrigin = (int)Image.Origin360.Top;
            ring.fillClockwise = true;
            ring.fillAmount = 0f;
            dot.sprite = circleSprite;
            dot.rectTransform.sizeDelta = new Vector2(12, 12);
            vrRing = ring;
            vrHud = hud;
            hud.SetActive(false);

            vrDoorRoot = new GameObject("VR Doors");
            vrDoorRoot.transform.SetParent(transform, false);
            vrDoorRoot.SetActive(false);
        }

        void AddVrDoor(DoorData door, Room target)
        {
            Vector3 dir = door.Direction.normalized;
            var go = new GameObject("VR Door to " + target.data.name);
            go.transform.SetParent(vrDoorRoot.transform, false);
            go.transform.position = transform.position + dir * sphereRadius * 0.85f;
            go.transform.rotation = Quaternion.LookRotation(dir, Vector3.up);
            float size = sphereRadius * 0.85f * Mathf.Tan(8f * Mathf.Deg2Rad) * 2f;
            var sr = go.AddComponent<SpriteRenderer>();
            sr.sprite = door.IsStairs ? stairsIcon : doorIcon;
            go.transform.localScale = Vector3.one * size / Mathf.Max(0.01f, sr.sprite.bounds.size.y);
            sr.color = new Color(1f, 1f, 1f, 0f);

            var labelGo = new GameObject("Label", typeof(RectTransform));
            labelGo.transform.SetParent(go.transform, false);
            labelGo.transform.localPosition = new Vector3(0f, -sr.sprite.bounds.size.y * 0.7f, 0f);
            var label = labelGo.AddComponent<TextMeshPro>();
            if (strongFont != null) label.font = strongFont;
            label.text = target.data.name;
            label.fontSize = 2.4f;
            label.alignment = TextAlignmentOptions.Center;
            label.textWrappingMode = TextWrappingModes.NoWrap;
            label.rectTransform.sizeDelta = new Vector2(8f, 1f);
            label.alpha = 0f;
            vrDoors.Add(new VrDoor { door = door, sprite = sr, label = label });
        }

        static float Heading(Quaternion q)
        {
            Vector3 f = q * Vector3.forward;
            if (f.y < -0.7f) f = q * Vector3.up;
            else if (f.y > 0.7f) f = -(q * Vector3.up);
            return Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;
        }

        void UpdateVr()
        {
            float now = Time.unscaledTime;
            float dt = Time.unscaledDeltaTime;

            if (GyroOn)
            {
                Quaternion raw = Quaternion.Euler(90f, 90f, 0f) * (Input.gyro.attitude * new Quaternion(0f, 0f, 1f, 0f));
                if (vrAlign) { vrYawOffset = yaw - Heading(raw); vrAlign = false; }
                Quaternion rot = Quaternion.Euler(0f, vrYawOffset, 0f) * raw;
                cam.transform.rotation = rot;
                yaw = Heading(rot);
                pitch = Mathf.DeltaAngle(0f, rot.eulerAngles.x);
            }
            else
            {
                vrAlign = false;
                cam.transform.rotation = Quaternion.Euler(pitch, yaw, 0f);
            }

            float w = Mathf.Min(vrSeparation, 1f - vrSeparation);
            cam.rect = new Rect(0.5f - vrSeparation * 0.5f - w * 0.5f, 0f, w, 1f);
            rightEye.rect = new Rect(0.5f + vrSeparation * 0.5f - w * 0.5f, 0f, w, 1f);
            cam.fieldOfView = rightEye.fieldOfView = vrFov;

            if (Input.touchCount > 0 || Input.GetMouseButton(0) || openDialog != null) vrUiTime = now;
            bool showUi = now - vrUiTime < 2f;
            topGroup.alpha = Mathf.MoveTowards(topGroup.alpha, showUi ? 1f : 0f, dt * 6f);
            topGroup.interactable = topGroup.blocksRaycasts = showUi;
            if (!showUi && menuOpen) SetMenuOpen(false);

            Vector3 fwd = cam.transform.forward;
            bool canGaze = mode == Mode.Viewing && !transitioning && openDialog == null && !menuOpen;
            DoorData looked = null;
            float best = 7f;
            foreach (VrDoor d in vrDoors)
            {
                float angle = Vector3.Angle(fwd, d.door.Direction);
                float a = Mathf.Max(doorIdleVisibility / 100f, Mathf.Clamp01(Mathf.InverseLerp(vrDoorShowAngle, vrDoorShowAngle * 0.4f, angle)));
                d.sprite.color = new Color(1f, 1f, 1f, a);
                d.label.alpha = a;
                if (angle < best) { best = angle; looked = d.door; }
            }
            object focus = !canGaze ? null : looked != null ? looked : fwd.y < -0.9f ? LookDown : null;
            if (focus != gazeFocus) { gazeFocus = focus; gazeTime = 0f; gazeDone = false; }
            if (focus != null && !gazeDone) gazeTime += dt;
            vrRing.fillAmount = focus != null && !gazeDone ? Mathf.Clamp01(gazeTime / Mathf.Max(0.1f, vrGazeSeconds)) : 0f;
            if (focus != null && !gazeDone && gazeTime >= vrGazeSeconds)
            {
                gazeDone = true;
                if (looked != null) GoThroughDoor(looked);
                else { yaw = roomStartYaw; vrAlign = true; }
            }
        }

        static bool IsPC { get { return !Application.isMobilePlatform; } }

        void PickImage(Action<string> onPicked)
        {
            if (IsPC)
            {
                string file = PcOpenFile("Pick a photo", new SFB.ExtensionFilter("Images", "jpg", "jpeg", "png"));
                if (file != null) onPicked(file);
                return;
            }
            if (NativeGallery.IsMediaPickerBusy()) return;
            NativeGallery.GetImageFromGallery(path =>
            {
                if (!string.IsNullOrEmpty(path)) onPicked(path);
            }, "");
        }

        static string PcOpenFile(string title, params SFB.ExtensionFilter[] filters)
        {
            string[] paths = SFB.StandaloneFileBrowser.OpenFilePanel(title, "", filters, false);
            if (paths == null || paths.Length == 0 || string.IsNullOrEmpty(paths[0])) return null;
            string path = paths[0];
            if (path.StartsWith("file://")) path = new Uri(path).LocalPath;
            return path;
        }

        void SaveOrShare(string tempPath, string extension, Action<bool> done)
        {
            if (IsPC)
            {
                bool ok = false;
                try
                {
                    string dest = SFB.StandaloneFileBrowser.SaveFilePanel("Save", "", Path.GetFileNameWithoutExtension(tempPath), extension);
                    if (!string.IsNullOrEmpty(dest))
                    {
                        if (dest.StartsWith("file://")) dest = new Uri(dest).LocalPath;
                        File.Copy(tempPath, dest, true);
                        ok = true;
                    }
                }
                catch (Exception e) { Debug.LogException(e); }
                try { File.Delete(tempPath); } catch { }
                done(ok);
                return;
            }
            NativeFilePicker.ExportFile(tempPath, success =>
            {
                try { File.Delete(tempPath); } catch { }
                done(success);
            });
        }

        Room CreateRoomFromFile(string pickedPath)
        {
            var data = new RoomData { id = ProjectStore.NewId(), name = NextRoomName() };
            var room = new Room { data = data };
            return ImportPhotoInto(room, pickedPath) ? room : null;
        }

        bool ImportPhotoInto(Room room, string pickedPath)
        {
            string imagePath = null, thumbPath = null;
            try
            {
                string stem = room.data.id + "_" + ProjectStore.NewId().Substring(0, 6);
                string ext = Path.GetExtension(pickedPath);
                if (string.IsNullOrEmpty(ext)) ext = ".jpg";
                string imageFile = stem + ext.ToLowerInvariant();
                string thumbFile = stem + "_thumb.jpg";

                imagePath = ProjectStore.FileOf(project, imageFile);
                File.Copy(pickedPath, imagePath, true);
                Texture2D full = LoadTexture(imagePath, 2048);
                if (full == null) { File.Delete(imagePath); return false; }
                Texture2D thumb = ResizeCrop(full, 384, 384, false);
                Destroy(full);
                thumbPath = ProjectStore.FileOf(project, thumbFile);
                File.WriteAllBytes(thumbPath, thumb.EncodeToJPG(85));
                sessionFiles.Add(imagePath);
                sessionFiles.Add(thumbPath);

                room.data.imageFile = imageFile;
                room.data.thumbFile = thumbFile;
                if (room.thumbnail != null) Destroy(room.thumbnail);
                room.thumbnail = thumb;
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError("[PanoramaViewer] Failed to import image: " + e);
                try { if (imagePath != null && File.Exists(imagePath)) File.Delete(imagePath); } catch {  }
                try { if (thumbPath != null && File.Exists(thumbPath)) File.Delete(thumbPath); } catch {  }
                return false;
            }
        }

        void DeleteRoomFiles(Room room)
        {
            if (room == null || project == null) return;
            if (room.thumbnail != null) Destroy(room.thumbnail);
            try
            {
                foreach (string f in new[] { room.data.imageFile, room.data.thumbFile, room.data.nightImageFile, room.data.thumbSourceFile })
                {
                    string path = ProjectStore.FileOf(project, f);
                    if (path != null && File.Exists(path)) File.Delete(path);
                }
            }
            catch {  }
        }

        static Texture2D LoadTexture(string path, int maxSize, bool readable = true)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            byte[] bytes = File.ReadAllBytes(path);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true);
            if (!tex.LoadImage(bytes, false))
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
            if (!readable) tex.Apply(false, true);

            tex.wrapModeU = TextureWrapMode.Repeat;
            tex.wrapModeV = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Trilinear;
            tex.anisoLevel = 4;
            return tex;
        }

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

        void RefreshUI()
        {
            bool placing = mode != Mode.Viewing;
            menuButton.SetActive(!placing);
            RefreshTopButtons();
            if (placing) SetMenuOpen(false);
            reticle.SetActive(placing);
            placementBar.SetActive(placing);
            cancelButton.SetActive(placing);
            SetText(cancelButtonText, mode == Mode.PlacingForwardDoor ? "Cancel" : "Later");

            bool empty = project != null && rooms.Count == 0 && pendingRoom == null;
            emptyStateText.gameObject.SetActive(empty);
            SetText(emptyStateText, CanEdit
                ? "Open the menu (top right) and tap <b>Add room</b> to import your first 360° photo."
                : "This project has no rooms yet.");
        }

        void SetMenuOpen(bool open)
        {
            if (open && !menuOpen)
            {
                SetHeaderOpen(!menuExpanded);
                headerAnim = headerOpen ? 1f : 0f;
            }
            menuOpen = open;
            if (open)
            {
                menuPanel.SetActive(true);
                RefreshMenu();
            }
        }

        void AnimateMenu()
        {
            float target = menuOpen ? 1f : 0f;
            if (!Mathf.Approximately(menuOpenAnim, target))
            {
                keepAwake = true;
                menuOpenAnim = Mathf.MoveTowards(menuOpenAnim, target, Time.unscaledDeltaTime / 0.18f);
            }

            if (menuPanel.activeSelf)
            {
                SizeMenuTiles();
                AnimateHeader();
                float e = 1f - Mathf.Pow(1f - menuOpenAnim, 3f);
                menuPanelRect.localScale = new Vector3(1f, Mathf.Max(0.001f, e), 1f);
                menuGroup.alpha = e;
                menuGroup.interactable = menuGroup.blocksRaycasts = menuOpen;
                if (!menuOpen && menuOpenAnim <= 0f) menuPanel.SetActive(false);
            }

            float targetWidth = menuExpanded ? ExpandedMenuWidth() : CompactMenuWidth();
            if (Mathf.Abs(menuWidth - targetWidth) > 0.5f)
            {
                keepAwake = true;
                menuWidth = Mathf.Lerp(menuWidth, targetWidth, 1f - Mathf.Exp(-Time.unscaledDeltaTime * 16f));
                if (Mathf.Abs(menuWidth - targetWidth) <= 0.5f) menuWidth = targetWidth;
            }
            var menuMin = new Vector2(-30f - menuWidth, menuPanelRect.offsetMin.y);
            if (menuPanelRect.offsetMin != menuMin) menuPanelRect.offsetMin = menuMin;
        }

        float SafeWidth()
        {
            float fraction = safeAreas.Count > 0 ? safeAreas[0].anchorMax.x - safeAreas[0].anchorMin.x : 1f;
            return canvasRoot.rect.width * Mathf.Max(0.1f, fraction);
        }

        float CompactMenuWidth() { return Mathf.Max(300f, Mathf.Min(700f, SafeWidth() - 60f)); }
        float ExpandedMenuWidth() { return Mathf.Max(CompactMenuWidth(), Mathf.Min(1600f, SafeWidth() - 60f)); }

        void RefreshMenu()
        {
            if (project != null) menuTitle.text = project.name;
            menuExportButton.SetActive(CanEdit);
            addButton.SetActive(CanEdit);
            barExportIcon.SetActive(CanEdit);
            barAddIcon.SetActive(CanEdit);
            layoutTile.SetActive(!vrMode);
            barLayoutIcon.SetActive(!vrMode);
            sensitivityBlock.SetActive(!vrMode);
            vrSeparationBlock.SetActive(vrMode);
            vrFovBlock.SetActive(vrMode);
            addButton.GetComponent<Button>().interactable = mode == Mode.Viewing;
            RefreshRoomList();
        }

        void ShowHint(string message, float seconds)
        {
            ((RectTransform)hintBox.transform).anchoredPosition = new Vector2(0, layoutOpen ? -330f : -180f);
            rtlBodyTexts.Add(hintText);
            SetText(hintText, message);
            hintBox.SetActive(true);
            hintHideTime = seconds > 0f ? Time.unscaledTime + seconds : -1f;
        }

        void ClearMarkers()
        {
            foreach (Marker m in markers) Destroy(m.rect.gameObject);
            markers.Clear();
            foreach (VrDoor d in vrDoors) Destroy(d.sprite.gameObject);
            vrDoors.Clear();
        }

        void RebuildMarkers()
        {
            ClearMarkers();
            if (currentRoom == null) return;

            foreach (DoorData door in currentRoom.data.doors)
            {
                if (door.unplaced) continue;
                Room target = FindRoom(door.targetRoomId);
                if (target == null) continue;

                var rt = NewRect("Door to " + target.data.name, doorLayer);
                rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
                rt.sizeDelta = new Vector2(doorIconSize, doorIconSize);
                var img = rt.gameObject.AddComponent<Image>();
                img.sprite = door.IsStairs ? stairsIcon : doorIcon;
                img.preserveAspect = true;
                var button = rt.gameObject.AddComponent<Button>();
                button.targetGraphic = img;
                DoorData captured = door;
                button.onClick.AddListener(() => GoThroughDoor(captured));

                var pill = NewRect("Label", rt);
                pill.anchorMin = pill.anchorMax = new Vector2(0.5f, 0f);
                pill.pivot = new Vector2(0.5f, 1f);
                pill.sizeDelta = new Vector2(270, 50);
                pill.anchoredPosition = new Vector2(0, -2);
                var pillImg = pill.gameObject.AddComponent<Image>();
                Pill(pillImg, 50f);
                pillImg.color = new Color(0.04f, 0.07f, 0.13f, 0.7f);
                pillImg.raycastTarget = false;
                var label = NewText(pill, target.data.name, 25, TextAlignmentOptions.Center, true);
                label.textWrappingMode = TextWrappingModes.NoWrap;
                label.raycastTarget = false;
                Stretch(label.rectTransform, 6f);

                var group = rt.gameObject.AddComponent<CanvasGroup>();
                group.alpha = IsPC ? doorIdleVisibility / 100f : 1f;
                markers.Add(new Marker { door = door, rect = rt, button = button, group = group });
                if (vrMode) AddVrDoor(door, target);
            }
        }

        void RefreshRoomList()
        {
            if (roomListContent == null) return;
            for (int i = roomListContent.childCount - 1; i >= 0; i--)
                Destroy(roomListContent.GetChild(i).gameObject);

            if (rooms.Count == 0)
            {
                var empty = NewText(roomListContent, CanEdit ? "No rooms yet. Tap Add room to import a 360° photo." : "No rooms yet.", 30, TextAlignmentOptions.Center);
                empty.color = MutedTextColor;
                empty.gameObject.AddComponent<LayoutElement>().preferredHeight = 130;
                return;
            }

            foreach (FloorData floor in project.floors)
            {
                var floorRooms = rooms.FindAll(r => r.data.floorId == floor.id);
                if (floorRooms.Count == 0) continue;

                FloorData capturedFloor = floor;
                var headerRow = NewRect("Floor " + floor.name, roomListContent);
                headerRow.gameObject.AddComponent<LayoutElement>().preferredHeight = 64;
                var header = NewText(headerRow, floor.name.ToUpperInvariant(), 26, TextAlignmentOptions.MidlineLeft, true);
                header.color = MutedTextColor;
                header.characterSpacing = 4f;
                header.raycastTarget = false;
                header.textWrappingMode = TextWrappingModes.NoWrap;
                Stretch(header.rectTransform);
                header.rectTransform.offsetMin = new Vector2(8, 0);
                header.rectTransform.offsetMax = new Vector2(CanEdit ? -70 : 0, 0);
                if (CanEdit)
                {
                    var rename = MakeIconButton(headerRow, penIcon, 56f, () =>
                        ShowTextDialog("Floor name", capturedFloor.name, "Type a name", newName =>
                        {
                            capturedFloor.name = newName;
                            MarkDirty();
                            RefreshRoomList();
                        }));
                    var rrt = (RectTransform)rename.transform;
                    rrt.anchorMin = rrt.anchorMax = rrt.pivot = new Vector2(1, 0.5f);
                    rrt.anchoredPosition = Vector2.zero;
                }

                if (menuExpanded) BuildRoomGrid(floorRooms);
                else foreach (Room room in floorRooms) BuildRoomRow(room);
            }
        }

        void EditRoomName(Room room)
        {
            ShowTextDialog("Room name", room.data.name, "Type a name", newName =>
            {
                room.data.name = newName;
                MarkDirty();
                RefreshRoomList();
                RebuildMarkers();
            });
        }

        class RoomDraft
        {
            public Room room;
            public TMP_InputField nameField;
            public string dayPath, nightPath, thumbPath;
            public bool hasNight;
            public Texture2D dayPreview, nightPreview;
            public RawImage dayImage, nightImage;
            public GameObject dayEmpty, nightEmpty, nightClear;
            public TextMeshProUGUI nightLabel;
            public string floorId, homeFloor, kind = DoorData.Door;
            public RectTransform kindRow, chipRow;
            public GameObject cropEmpty;
        }

        RoomDraft draft;
        bool cropTouched;

        void ClearDraft()
        {
            if (draft == null) return;
            if (draft.dayPreview != null) Destroy(draft.dayPreview);
            if (draft.nightPreview != null) Destroy(draft.nightPreview);
            draft = null;
        }

        static string ThumbSource(RoomData r) { return string.IsNullOrEmpty(r.thumbSourceFile) ? r.imageFile : r.thumbSourceFile; }

        RectTransform BoxPart(RectTransform box, float x, float y, float w, float h)
        {
            var rt = NewRect("Part", box);
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0, 1);
            rt.anchoredPosition = new Vector2(x, y);
            rt.sizeDelta = new Vector2(w, h);
            return rt;
        }

        RectTransform BoxRow(RectTransform box, float y, float h)
        {
            var row = BoxPart(box, 40, y, 880, h);
            var hlg = row.gameObject.AddComponent<HorizontalLayoutGroup>();
            hlg.spacing = 20;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = true;
            hlg.childForceExpandHeight = true;
            return row;
        }

        void BuildCropStage(RectTransform stage, string emptyText)
        {
            stage.gameObject.AddComponent<RectMask2D>();
            stage.gameObject.AddComponent<Image>().color = Color.black;
            cropStage = stage;
            cropImage = NewRect("Photo", stage).gameObject.AddComponent<RawImage>();
            cropImage.raycastTarget = false;
            cropImage.rectTransform.anchorMin = cropImage.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
            cropImage.enabled = false;
            cropShades = new RectTransform[4];
            for (int i = 0; i < 4; i++)
            {
                var sh = NewRect("Shade", stage);
                var img = sh.gameObject.AddComponent<Image>();
                img.color = new Color(0, 0, 0, 0.65f);
                img.raycastTarget = false;
                cropShades[i] = sh;
            }
            cropSquare = NewRect("Square", stage);
            cropSquare.anchorMin = cropSquare.anchorMax = new Vector2(0.5f, 0.5f);
            for (int i = 0; i < 4; i++)
            {
                var edge = NewRect("Edge", cropSquare);
                var img = edge.gameObject.AddComponent<Image>();
                img.color = Color.white;
                img.raycastTarget = false;
                bool vertical = i >= 2;
                edge.anchorMin = vertical ? new Vector2(i == 2 ? 0 : 1, 0) : new Vector2(0, i == 0 ? 1 : 0);
                edge.anchorMax = vertical ? new Vector2(i == 2 ? 0 : 1, 1) : new Vector2(1, i == 0 ? 1 : 0);
                edge.sizeDelta = new Vector2(4, 4);
            }
            cropSquare.gameObject.SetActive(false);
            var empty = NewText(stage, emptyText, 30, TextAlignmentOptions.Center);
            empty.color = MutedTextColor;
            empty.raycastTarget = false;
            Stretch(empty.rectTransform, 30f);
            if (draft != null) draft.cropEmpty = empty.gameObject;
        }

        void SetCropSource(Texture2D src, float zoom, Vector2 norm)
        {
            if (cropTex != null && cropTex != src) Destroy(cropTex);
            cropTex = src;
            cropImage.texture = src;
            cropImage.enabled = src != null;
            cropSquare.gameObject.SetActive(src != null);
            foreach (RectTransform sh in cropShades) sh.gameObject.SetActive(src != null);
            if (draft != null && draft.cropEmpty != null) draft.cropEmpty.SetActive(src == null);
            cropZoom = zoom <= 0f ? 1f : zoom;
            cropOffset = Vector2.zero;
            cropInitNorm = norm;
            cropInitPending = true;
            cropTouched = false;
            cropDragging = false;
        }

        void AddCropHelp(RectTransform box, float y)
        {
            var help = NewText(box, "Drag to move  ·  pinch or scroll to zoom", 26, TextAlignmentOptions.Center);
            help.color = MutedTextColor;
            help.raycastTarget = false;
            var rt = help.rectTransform;
            rt.anchorMin = new Vector2(0, 1);
            rt.anchorMax = new Vector2(1, 1);
            rt.offsetMin = new Vector2(40, y - 44f);
            rt.offsetMax = new Vector2(-40, y);
        }

        string CopyIntoProject(string pickedPath, string roomId, string tag)
        {
            try
            {
                string ext = Path.GetExtension(pickedPath);
                if (string.IsNullOrEmpty(ext)) ext = ".jpg";
                string file = roomId + tag + ProjectStore.NewId().Substring(0, 6) + ext.ToLowerInvariant();
                string path = ProjectStore.FileOf(project, file);
                File.Copy(pickedPath, path, true);
                sessionFiles.Add(path);
                return file;
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                return null;
            }
        }

        void WriteRoomThumb(Room room, Texture2D tex, float zoom, Vector2 norm)
        {
            try
            {
                string file = room.data.id + "_thumb_" + ProjectStore.NewId().Substring(0, 6) + ".jpg";
                string path = ProjectStore.FileOf(project, file);
                File.WriteAllBytes(path, tex.EncodeToJPG(88));
                sessionFiles.Add(path);
                room.data.thumbFile = file;
                room.data.cropZoom = zoom;
                room.data.cropX = norm.x;
                room.data.cropY = norm.y;
                if (room.thumbnail != null && room.thumbnail != tex) Destroy(room.thumbnail);
                room.thumbnail = tex;
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                Destroy(tex);
                ShowHint("Could not save the thumbnail.", 4f);
            }
        }

        Texture2D TakeCrop(out float zoom, out Vector2 norm)
        {
            float sq = CropSquareSize();
            zoom = cropZoom;
            norm = cropOffset / Mathf.Max(1f, sq);
            return cropTex != null ? RenderCrop() : null;
        }

        void PickThumbnailSource(RoomDraft d)
        {
            PickImage(path =>
            {
                if (draft != d) return;
                Texture2D src = LoadTexture(path, 2048);
                if (src == null) { ShowHint("Could not open that image. Try a JPG or PNG.", 4f); return; }
                d.thumbPath = path;
                SetCropSource(src, 1f, Vector2.zero);
                cropTouched = true;
            });
        }

        void ShowEditRoom(Room room)
        {
            if (!CanEdit || room == null || !rooms.Contains(room)) return;
            RectTransform box = BeginDialog("Edit room", 960, 1130);
            var d = new RoomDraft { room = room, hasNight = !string.IsNullOrEmpty(room.data.nightImageFile) };
            draft = d;
            float y = -125f;
            BuildCropStage(BoxPart(box, 40, y, 880, 460), "No photo");
            y -= 460f;
            AddCropHelp(box, y);
            y -= 54f;
            AddSectionLabel(box, "Name", ref y);
            d.nameField = MakeInputField(box, "Type a name", room.data.name, new Vector2(40, y - 110), new Vector2(-40, y));
            y -= 140f;

            var row1 = BoxRow(box, y, 112f);
            MakePillButton(row1, "Change thumbnail", NeutralColor, 112f, () => PickThumbnailSource(d), 30f);
            var night = MakePillButton(row1, d.hasNight ? "Remove night photo" : "Add night photo", NeutralColor, 112f, null, 30f);
            d.nightLabel = night.GetComponentInChildren<TextMeshProUGUI>();
            night.onClick.AddListener(() =>
            {
                if (d.hasNight) { d.hasNight = false; d.nightPath = null; SetText(d.nightLabel, "Add night photo"); return; }
                PickImage(path =>
                {
                    if (draft != d) return;
                    Texture2D test = LoadTexture(path, 256);
                    if (test == null) { ShowHint("Could not open that image. Try a JPG or PNG.", 4f); return; }
                    Destroy(test);
                    d.nightPath = path;
                    d.hasNight = true;
                    SetText(d.nightLabel, "Remove night photo");
                });
            });
            y -= 132f;

            var row2 = BoxRow(box, y, 112f);
            MakePillButton(row2, "Delete room", DangerColor, 112f, () => ConfirmDeleteRoom(room), 30f);
            MakePillButton(row2, "Cancel", NeutralColor, 112f, CloseDialog, 30f);
            MakePillButton(row2, "Done", AccentColor, 112f, () => ApplyEditRoom(d), 30f);
            EndDialog();

            Texture2D src = LoadTexture(ProjectStore.FileOf(project, ThumbSource(room.data)), 2048);
            SetCropSource(src, room.data.cropZoom, new Vector2(room.data.cropX, room.data.cropY));
        }

        void ApplyEditRoom(RoomDraft d)
        {
            Room room = d.room;
            string newName = d.nameField.text.Trim();
            float zoom;
            Vector2 norm;
            Texture2D thumb = cropTouched || d.thumbPath != null ? TakeCrop(out zoom, out norm) : null;
            zoom = cropZoom;
            norm = cropOffset / Mathf.Max(1f, CropSquareSize());
            string thumbPath = d.thumbPath, nightPath = d.nightPath;
            bool hadNight = !string.IsNullOrEmpty(room.data.nightImageFile), hasNight = d.hasNight;
            CloseDialog();
            if (!rooms.Contains(room)) { if (thumb != null) Destroy(thumb); return; }

            if (newName.Length > 0) room.data.name = newName;
            if (thumbPath != null)
            {
                string file = CopyIntoProject(thumbPath, room.data.id, "_thumbsrc_");
                if (file != null) room.data.thumbSourceFile = file;
            }
            if (thumb != null) WriteRoomThumb(room, thumb, zoom, norm);
            if (nightPath != null)
            {
                string file = CopyIntoProject(nightPath, room.data.id, "_night_");
                if (file != null) room.data.nightImageFile = file;
            }
            else if (hadNight && !hasNight) room.data.nightImageFile = null;
            MarkDirty();
            RefreshRoomList();
            RebuildMarkers();
            RefreshTopButtons();
            if (layoutOpen) RebuildLayout();
            if (room == currentRoom && nightMode && (nightPath != null || hadNight != hasNight)) StartCoroutine(SwapPhotoRoutine());
        }

        void ConfirmDeleteRoom(Room room)
        {
            bool stairs = room.data.doors.Exists(x => x.IsStairs) ||
                          rooms.Exists(o => o.data.doors.Exists(x => x.IsStairs && x.targetRoomId == room.data.id));
            RectTransform box = BeginDialog("Delete room?", 900, stairs ? 600 : 470);
            string msg = T("\"{0}\" and its doors will be removed.", room.data.name);
            if (stairs) msg = T("Warning: this room has stairs.") + "\n" + msg + " " + T("Its stairs to another floor will be removed too.");
            AddMessage(box, msg);
            AddButtonRow(box,
                new SheetAction("Cancel", NeutralColor, () => ShowEditRoom(room)),
                new SheetAction("Delete", DangerColor, () =>
                {
                    CloseDialog();
                    if (!rooms.Contains(room)) return;
                    DeleteRoom(room);
                    if (layoutOpen) RebuildLayout();
                    else if (currentRoom == null)
                    {
                        Room first = FirstRoomWithPhoto();
                        if (first != null) StartCoroutine(EnterRoom(first, null, null));
                    }
                }));
            EndDialog();
        }

        RawImage MakePhotoBox(RectTransform box, float x, float y, string label, Action onTap, out GameObject empty)
        {
            var rt = BoxPart(box, x, y, 430, 210);
            var bg = rt.gameObject.AddComponent<Image>();
            Round(bg, 24f);
            bg.color = CardColor;
            var btn = rt.gameObject.AddComponent<Button>();
            btn.targetGraphic = bg;
            btn.onClick.AddListener(() => onTap());
            rt.gameObject.AddComponent<Mask>().showMaskGraphic = true;
            var img = NewRect("Preview", rt).gameObject.AddComponent<RawImage>();
            Stretch(img.rectTransform);
            img.raycastTarget = false;
            img.enabled = false;

            var e = NewRect("Empty", rt);
            Stretch(e);
            var plus = NewRect("Plus", e).gameObject.AddComponent<Image>();
            plus.sprite = plusIcon;
            plus.raycastTarget = false;
            plus.color = MutedTextColor;
            plus.rectTransform.anchorMin = plus.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
            plus.rectTransform.sizeDelta = new Vector2(64, 64);
            plus.rectTransform.anchoredPosition = new Vector2(0, 18);
            var tap = NewText(e, "Tap to pick", 24, TextAlignmentOptions.Center);
            tap.color = MutedTextColor;
            tap.raycastTarget = false;
            tap.rectTransform.anchorMin = tap.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
            tap.rectTransform.sizeDelta = new Vector2(400, 36);
            tap.rectTransform.anchoredPosition = new Vector2(0, -36);
            empty = e.gameObject;

            var pill = NewRect("Label", rt);
            pill.anchorMin = new Vector2(0, 0);
            pill.anchorMax = new Vector2(1, 0);
            pill.pivot = new Vector2(0.5f, 0);
            pill.sizeDelta = new Vector2(0, 44);
            var pillImg = pill.gameObject.AddComponent<Image>();
            pillImg.color = new Color(0.04f, 0.07f, 0.13f, 0.75f);
            pillImg.raycastTarget = false;
            var text = NewText(pill, label, 24, TextAlignmentOptions.Center, true);
            text.raycastTarget = false;
            text.textWrappingMode = TextWrappingModes.NoWrap;
            Stretch(text.rectTransform, 4f);
            return img;
        }

        static void ShowPreview(RawImage img, GameObject empty, Texture2D tex)
        {
            img.texture = tex;
            img.enabled = tex != null;
            empty.SetActive(tex == null);
        }

        void ShowAddRoom()
        {
            if (!CanEdit || mode != Mode.Viewing) return;
            bool first = currentRoom == null;
            string homeFloor = first ? project.floors[0].id : currentRoom.data.floorId;
            bool existing = !first && rooms.Exists(r => r != currentRoom && r.data.floorId == homeFloor);
            float height = 125f + (existing ? 134f : 0f) + 440f + 54f + 56f + 140f + (first ? 0f : 56f + 104f + 30f + 56f + 96f + 30f) + 132f + 112f + 40f;
            RectTransform box = BeginDialog("Add room", 960, height);
            var d = new RoomDraft { floorId = homeFloor, homeFloor = homeFloor };
            draft = d;
            float y = -125f;

            if (existing)
            {
                var tabs = BoxRow(box, y, 104f);
                MakePillButton(tabs, "New room", AccentColor, 104f, null, 30f);
                MakePillButton(tabs, "Existing room", NeutralColor, 104f, () => { CloseDialog(); ShowExistingRoomPicker(); }, 30f);
                y -= 134f;
            }

            BuildCropStage(BoxPart(box, 40, y, 430, 440), "Pick a day photo first.");
            d.dayImage = MakePhotoBox(box, 490, y, "Day photo", () => PickImage(path =>
            {
                if (draft != d) return;
                Texture2D src = LoadTexture(path, 2048);
                if (src == null) { ShowHint("Could not open that image. Try a JPG or PNG.", 4f); return; }
                d.dayPath = path;
                if (d.dayPreview != null) Destroy(d.dayPreview);
                d.dayPreview = ResizeCrop(src, 512, 256, false);
                ShowPreview(d.dayImage, d.dayEmpty, d.dayPreview);
                if (d.thumbPath == null) SetCropSource(src, 1f, Vector2.zero);
                else Destroy(src);
            }), out d.dayEmpty);
            d.nightImage = MakePhotoBox(box, 490, y - 230f, "Night photo (optional)", () => PickImage(path =>
            {
                if (draft != d) return;
                Texture2D src = LoadTexture(path, 1024);
                if (src == null) { ShowHint("Could not open that image. Try a JPG or PNG.", 4f); return; }
                d.nightPath = path;
                if (d.nightPreview != null) Destroy(d.nightPreview);
                d.nightPreview = ResizeCrop(src, 512, 256, false);
                Destroy(src);
                ShowPreview(d.nightImage, d.nightEmpty, d.nightPreview);
                d.nightClear.SetActive(true);
            }), out d.nightEmpty);
            var clear = MakeIconButton(d.nightImage.transform.parent, closeIcon, 56f, () =>
            {
                d.nightPath = null;
                if (d.nightPreview != null) Destroy(d.nightPreview);
                d.nightPreview = null;
                ShowPreview(d.nightImage, d.nightEmpty, null);
                d.nightClear.SetActive(false);
            });
            var crt = (RectTransform)clear.transform;
            crt.anchorMin = crt.anchorMax = crt.pivot = new Vector2(1, 1);
            crt.anchoredPosition = new Vector2(-8, -8);
            d.nightClear = clear.gameObject;
            d.nightClear.SetActive(false);
            y -= 440f;
            AddCropHelp(box, y);
            y -= 54f;

            AddSectionLabel(box, "Name", ref y);
            d.nameField = MakeInputField(box, "Type a name", NextRoomName(), new Vector2(40, y - 110), new Vector2(-40, y));
            y -= 140f;

            if (!first)
            {
                AddSectionLabel(box, "Connect with", ref y);
                d.kindRow = BoxRow(box, y, 104f);
                y -= 134f;
                AddSectionLabel(box, "Floor", ref y);
                var view = BoxPart(box, 40, y, 880, 96);
                view.gameObject.AddComponent<RectMask2D>();
                view.gameObject.AddComponent<Image>().color = new Color(0, 0, 0, 0);
                d.chipRow = NewRect("Content", view);
                d.chipRow.anchorMin = new Vector2(0, 0);
                d.chipRow.anchorMax = new Vector2(0, 1);
                d.chipRow.pivot = new Vector2(0, 0.5f);
                d.chipRow.sizeDelta = Vector2.zero;
                var ch = d.chipRow.gameObject.AddComponent<HorizontalLayoutGroup>();
                ch.spacing = 16;
                ch.padding = new RectOffset(0, 0, 6, 6);
                ch.childControlWidth = true;
                ch.childControlHeight = true;
                ch.childForceExpandWidth = false;
                ch.childForceExpandHeight = true;
                d.chipRow.gameObject.AddComponent<ContentSizeFitter>().horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
                var sr = view.gameObject.AddComponent<ScrollRect>();
                sr.viewport = view;
                sr.content = d.chipRow;
                sr.vertical = false;
                sr.movementType = ScrollRect.MovementType.Clamped;
                y -= 126f;
                RefreshDraftConnect(d);
            }

            var row1 = BoxRow(box, y, 112f);
            MakePillButton(row1, "Change thumbnail", NeutralColor, 112f, () => PickThumbnailSource(d), 30f);
            y -= 132f;
            var row2 = BoxRow(box, y, 112f);
            MakePillButton(row2, "Cancel", NeutralColor, 112f, CloseDialog, 30f);
            MakePillButton(row2, "Continue", AccentColor, 112f, () => ApplyAddRoom(d, first), 30f);
            EndDialog();
        }

        void RefreshDraftConnect(RoomDraft d)
        {
            for (int i = d.kindRow.childCount - 1; i >= 0; i--) Destroy(d.kindRow.GetChild(i).gameObject);
            for (int i = d.chipRow.childCount - 1; i >= 0; i--) Destroy(d.chipRow.GetChild(i).gameObject);
            bool isDoor = d.kind == DoorData.Door;
            MakeKindButton(d.kindRow, "Door", doorIcon, isDoor, () => { d.kind = DoorData.Door; d.floorId = d.homeFloor; RefreshDraftConnect(d); });
            MakeKindButton(d.kindRow, "Stairs", stairsIcon, !isDoor, () => { d.kind = DoorData.Stairs; RefreshDraftConnect(d); });
            foreach (FloorData f in project.floors)
            {
                string id = f.id;
                var chip = MakePillButton(d.chipRow, f.name, id == d.floorId ? AccentColor : NeutralColor, 84f, () => { d.floorId = id; RefreshDraftConnect(d); }, 28f);
                float w = chip.GetComponentInChildren<TextMeshProUGUI>().GetPreferredValues(f.name).x + 70f;
                chip.gameObject.AddComponent<LayoutElement>().preferredWidth = Mathf.Max(180f, w);
                if (isDoor && id != d.homeFloor) SetDisabled(chip);
            }
            var add = MakePillButton(d.chipRow, "+  Add floor", new Color(1, 1, 1, 0.08f), 84f, () =>
            {
                var f = new FloorData { id = ProjectStore.NewId(), name = NextFloorName() };
                project.floors.Add(f);
                MarkDirty();
                d.floorId = f.id;
                d.kind = DoorData.Stairs;
                RefreshDraftConnect(d);
            }, 28f);
            add.gameObject.AddComponent<LayoutElement>().preferredWidth = 230f;
            if (isDoor) SetDisabled(add);
        }

        void ApplyAddRoom(RoomDraft d, bool first)
        {
            if (d.dayPath == null) { ShowHint("Pick a day photo first.", 2.5f); return; }
            string name = d.nameField.text.Trim();
            float zoom;
            Vector2 norm;
            Texture2D thumb = TakeCrop(out zoom, out norm);
            string dayPath = d.dayPath, nightPath = d.nightPath, thumbPath = d.thumbPath, floorId = d.floorId, kind = d.kind;
            CloseDialog();

            Room room = CreateRoomFromFile(dayPath);
            if (room == null) { if (thumb != null) Destroy(thumb); ShowHint("Could not open that image. Try a JPG or PNG.", 4f); return; }
            if (name.Length > 0) room.data.name = name;
            if (thumbPath != null) room.data.thumbSourceFile = CopyIntoProject(thumbPath, room.data.id, "_thumbsrc_");
            if (thumb != null) WriteRoomThumb(room, thumb, zoom, norm);
            if (nightPath != null) room.data.nightImageFile = CopyIntoProject(nightPath, room.data.id, "_night_");

            if (first)
            {
                room.data.floorId = project.floors[0].id;
                AddRoom(room);
                RefreshTopButtons();
                StartCoroutine(EnterRoom(room, null, null));
                return;
            }
            room.data.floorId = floorId;
            pendingRoom = room;
            pendingIsExisting = false;
            pendingKind = kind;
            BeginForwardPlacement(room);
        }

        float CropSquareSize()
        {
            Rect r = cropStage.rect;
            return Mathf.Max(100f, Mathf.Min(r.width - 80f, r.height - 40f, 1100f));
        }

        float CropScale(float square)
        {
            return square / Mathf.Min(cropTex.width, cropTex.height) * cropZoom;
        }

        void ClampCrop(float square)
        {
            cropZoom = Mathf.Clamp(cropZoom, 1f, 8f);
            float s = CropScale(square);
            float maxX = Mathf.Max(0f, (cropTex.width * s - square) / 2f);
            float maxY = Mathf.Max(0f, (cropTex.height * s - square) / 2f);
            cropOffset.x = Mathf.Clamp(cropOffset.x, -maxX, maxX);
            cropOffset.y = Mathf.Clamp(cropOffset.y, -maxY, maxY);
        }

        void LayoutCrop()
        {
            if (cropTex == null || cropImage == null) return;
            float sq = CropSquareSize();
            if (cropInitPending && cropStage.rect.width > 10f) { cropOffset = cropInitNorm * sq; cropInitPending = false; }
            ClampCrop(sq);
            float s = CropScale(sq);
            cropImage.rectTransform.sizeDelta = new Vector2(cropTex.width * s, cropTex.height * s);
            cropImage.rectTransform.anchoredPosition = cropOffset;
            cropSquare.sizeDelta = new Vector2(sq, sq);
            cropSquare.anchoredPosition = Vector2.zero;

            float h = sq / 2f, big = 4000f;
            SetShade(cropShades[0], new Vector2(-big, h), new Vector2(big, big));
            SetShade(cropShades[1], new Vector2(-big, -big), new Vector2(big, -h));
            SetShade(cropShades[2], new Vector2(-big, -h), new Vector2(-h, h));
            SetShade(cropShades[3], new Vector2(h, -h), new Vector2(big, h));
        }

        static void SetShade(RectTransform rt, Vector2 min, Vector2 max)
        {
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = Vector2.Max(max - min, Vector2.zero);
            rt.anchoredPosition = (min + max) / 2f;
        }

        void HandleCropInput()
        {
            if (cropImage == null) return;
            float unitsPerPixel = canvasRoot.rect.width / Mathf.Max(1, Screen.width) /
                                  Mathf.Max(0.01f, cropStage.lossyScale.x / canvasRoot.lossyScale.x);

            if (Input.touchCount >= 2)
            {
                Touch a = Input.GetTouch(0), b = Input.GetTouch(1);
                float dist = Vector2.Distance(a.position, b.position);
                Vector2 mid = (a.position + b.position) / 2f;
                if (a.phase == TouchPhase.Began || b.phase == TouchPhase.Began || cropPinchDist <= 0f)
                {
                    cropPinchDist = dist;
                    cropLastPos = mid;
                    return;
                }
                if (dist > 1f) ZoomCrop(dist / cropPinchDist);
                cropTouched = true;
                cropOffset += (mid - cropLastPos) * unitsPerPixel;
                cropPinchDist = dist;
                cropLastPos = mid;
                cropDragging = false;
                return;
            }
            cropPinchDist = 0f;

            if (Input.touchCount == 1)
            {
                Touch t = Input.GetTouch(0);
                if (t.phase == TouchPhase.Began)
                {
                    cropDragging = RectTransformUtility.RectangleContainsScreenPoint(cropStage, t.position, null);
                    cropLastPos = t.position;
                }
                else if (cropDragging && (t.phase == TouchPhase.Moved || t.phase == TouchPhase.Stationary))
                {
                    cropOffset += (t.position - cropLastPos) * unitsPerPixel;
                    cropTouched = true;
                    cropLastPos = t.position;
                }
                else if (t.phase == TouchPhase.Ended || t.phase == TouchPhase.Canceled) cropDragging = false;
                return;
            }
            if (Application.isMobilePlatform) { cropDragging = false; return; }

            Vector2 mp = Input.mousePosition;
            if (Input.GetMouseButtonDown(0))
            {
                cropDragging = RectTransformUtility.RectangleContainsScreenPoint(cropStage, mp, null);
                cropLastPos = mp;
            }
            else if (Input.GetMouseButton(0) && cropDragging)
            {
                cropOffset += (mp - cropLastPos) * unitsPerPixel;
                cropTouched = true;
                cropLastPos = mp;
            }
            else cropDragging = false;
            float wheel = Input.mouseScrollDelta.y;
            if (Mathf.Abs(wheel) > 0.01f && RectTransformUtility.RectangleContainsScreenPoint(cropStage, mp, null)) ZoomCrop(Mathf.Pow(1.1f, wheel));
        }

        void ZoomCrop(float factor)
        {
            cropTouched = true;
            float before = cropZoom;
            cropZoom = Mathf.Clamp(cropZoom * factor, 1f, 8f);
            cropOffset *= cropZoom / before;
        }

        Texture2D RenderCrop()
        {
            const int size = 384;
            float sq = CropSquareSize();
            ClampCrop(sq);
            float s = CropScale(sq);
            float w = cropTex.width * s, h = cropTex.height * s;
            var scale = new Vector2(sq / w, sq / h);
            var offset = new Vector2((w / 2f - cropOffset.x - sq / 2f) / w, (h / 2f - cropOffset.y - sq / 2f) / h);

            var rt = RenderTexture.GetTemporary(size, size, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            rt.filterMode = FilterMode.Bilinear;
            var previous = RenderTexture.active;
            Graphics.Blit(cropTex, rt, scale, offset);
            RenderTexture.active = rt;
            var result = new Texture2D(size, size, TextureFormat.RGBA32, false);
            result.ReadPixels(new Rect(0, 0, size, size), 0, 0);
            result.Apply(false);
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(rt);
            return result;
        }

        void BuildRoomGrid(List<Room> floorRooms)
        {
            const float spacing = 16f, minTile = 220f, nameHeight = 56f;
            float inner = ExpandedMenuWidth() - 56f;
            int cols = Mathf.Max(2, Mathf.FloorToInt((inner + spacing) / (minTile + spacing)));
            float cell = Mathf.Floor((inner - spacing * (cols - 1)) / cols);

            var gridRt = NewRect("Grid", roomListContent);
            var grid = gridRt.gameObject.AddComponent<GridLayoutGroup>();
            grid.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
            grid.constraintCount = cols;
            grid.spacing = new Vector2(spacing, spacing);
            grid.cellSize = new Vector2(cell, cell + nameHeight);

            bool canEdit = CanEdit;
            foreach (Room room in floorRooms)
            {
                Room captured = room;
                var tile = NewRect(room.data.name, gridRt);
                var hit = tile.gameObject.AddComponent<Image>();
                hit.color = new Color(0, 0, 0, 0);
                var btn = tile.gameObject.AddComponent<Button>();
                btn.targetGraphic = hit;
                btn.onClick.AddListener(() => JumpToRoom(captured));

                var frame = NewRect("Thumbnail", tile);
                frame.anchorMin = new Vector2(0, 1);
                frame.anchorMax = new Vector2(1, 1);
                frame.pivot = new Vector2(0.5f, 1);
                frame.sizeDelta = new Vector2(0, cell);
                frame.anchoredPosition = Vector2.zero;
                var frameImg = frame.gameObject.AddComponent<Image>();
                Round(frameImg, 24f);
                frameImg.color = room == currentRoom ? AccentColor : CardColor;
                frameImg.raycastTarget = false;
                frame.gameObject.AddComponent<Mask>().showMaskGraphic = true;
                var thumb = NewRect("Image", frame).gameObject.AddComponent<RawImage>();
                Stretch(thumb.rectTransform, room == currentRoom ? 6f : 0f);
                thumb.texture = room.thumbnail;
                if (room.thumbnail != null) thumb.uvRect = SquareCrop(room.thumbnail);
                thumb.raycastTarget = false;

                var label = NewText(tile, room.data.name, 28, TextAlignmentOptions.Center, true);
                label.textWrappingMode = TextWrappingModes.NoWrap;
                label.raycastTarget = false;
                var lrt = label.rectTransform;
                lrt.anchorMin = new Vector2(0, 0);
                lrt.anchorMax = new Vector2(1, 0);
                lrt.pivot = new Vector2(0.5f, 0);
                lrt.sizeDelta = new Vector2(0, nameHeight);

                if (canEdit)
                {
                    var edit = MakeIconButton(frame, penIcon, 64f, () => ShowEditRoom(captured));
                    var ert = (RectTransform)edit.transform;
                    ert.anchorMin = ert.anchorMax = ert.pivot = new Vector2(1, 1);
                    ert.anchoredPosition = new Vector2(-10, -10);
                }
            }
        }

        void BuildRoomRow(Room room)
        {
            {
                Room captured = room;
                var row = NewRect(room.data.name, roomListContent);
                row.gameObject.AddComponent<LayoutElement>().preferredHeight = 136;
                var bg = row.gameObject.AddComponent<Image>();
                Round(bg, 28f);
                bg.color = room == currentRoom ? AccentColor : CardColor;
                var btn = row.gameObject.AddComponent<Button>();
                btn.targetGraphic = bg;
                btn.onClick.AddListener(() => JumpToRoom(captured));

                var frame = NewRect("Thumbnail", row);
                frame.anchorMin = frame.anchorMax = frame.pivot = new Vector2(0, 0.5f);
                frame.sizeDelta = new Vector2(104, 104);
                frame.anchoredPosition = new Vector2(16, 0);
                var frameImg = frame.gameObject.AddComponent<Image>();
                Round(frameImg, 18f);
                frameImg.raycastTarget = false;
                frame.gameObject.AddComponent<Mask>().showMaskGraphic = false;
                var thumb = NewRect("Image", frame).gameObject.AddComponent<RawImage>();
                Stretch(thumb.rectTransform);
                thumb.texture = room.thumbnail;
                if (room.thumbnail != null) thumb.uvRect = SquareCrop(room.thumbnail);
                thumb.raycastTarget = false;

                bool canEdit = CanEdit;
                var label = NewText(row, room.data.name, 34, TextAlignmentOptions.MidlineLeft, true);
                label.textWrappingMode = TextWrappingModes.NoWrap;
                label.raycastTarget = false;
                var lrt = label.rectTransform;
                lrt.anchorMin = new Vector2(0, 0);
                lrt.anchorMax = new Vector2(1, 1);
                lrt.offsetMin = new Vector2(144, 0);
                lrt.offsetMax = new Vector2(canEdit ? -110 : -20, 0);

                if (canEdit)
                {
                    var edit = MakeIconButton(row, penIcon, 84f, () => ShowEditRoom(captured));
                    var ert = (RectTransform)edit.transform;
                    ert.anchorMin = ert.anchorMax = ert.pivot = new Vector2(1, 0.5f);
                    ert.anchoredPosition = new Vector2(-16, 0);
                }
            }
        }

        RectTransform BeginDialog(string title, float width, float height)
        {
            CloseDialog();
            var dim = NewRect("Dialog", dialogLayer);
            Stretch(dim);
            dim.gameObject.SetActive(false);
            var dimImg = dim.gameObject.AddComponent<Image>();
            dimImg.color = new Color(0, 0, 0, 0.6f);
            openDialog = dim.gameObject;

            var box = NewRect("Box", dim);
            box.anchorMin = box.anchorMax = new Vector2(0.5f, 0.5f);
            box.sizeDelta = new Vector2(width, height);
            var boxImg = box.gameObject.AddComponent<Image>();
            Round(boxImg, 44f);
            boxImg.color = SurfaceColor;
            openDialogBox = box;
            dialogLift = 0f;

            var t = NewText(box, title, 44, TextAlignmentOptions.Center, true);
            t.textWrappingMode = TextWrappingModes.NoWrap;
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
            openDialogBox = null;
            if (cropTex != null) Destroy(cropTex);
            cropTex = null;
            cropImage = null;
            ClearDraft();
            cropDragging = false;
        }

        void AddMessage(RectTransform box, string message)
        {
            var msg = NewText(box, message, 34, TextAlignmentOptions.TopLeft);
            msg.color = MutedTextColor;
            var mrt = msg.rectTransform;
            mrt.anchorMin = new Vector2(0, 0);
            mrt.anchorMax = new Vector2(1, 1);
            mrt.offsetMin = new Vector2(40, 180);
            mrt.offsetMax = new Vector2(-40, -125);
        }

        void AddButtonRow(RectTransform box, params SheetAction[] actions)
        {
            var row = NewRect("Buttons", box);
            row.anchorMin = new Vector2(0, 0);
            row.anchorMax = new Vector2(1, 0);
            row.pivot = new Vector2(0.5f, 0);
            row.offsetMin = new Vector2(40, 40);
            row.offsetMax = new Vector2(-40, 152);
            var hlg = row.gameObject.AddComponent<HorizontalLayoutGroup>();
            hlg.spacing = 20;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = true;
            hlg.childForceExpandHeight = true;
            foreach (SheetAction a in actions)
            {
                Action act = a.action;
                MakePillButton(row, a.label, a.color, 112f, () => { if (act != null) act(); });
            }
        }

        void ShowTextDialog(string title, string initial, string placeholder, Action<string> onSave)
        {
            RectTransform box = BeginDialog(title, 900, 470);
            TMP_InputField input = MakeInputField(box, placeholder, initial, new Vector2(40, -250), new Vector2(-40, -130));
            Action save = () =>
            {
                string value = input.text.Trim();
                CloseDialog();
                if (value.Length > 0) onSave(value);
            };
            input.onSubmit.AddListener(_ => { if (openDialog != null) save(); });
            AddButtonRow(box,
                new SheetAction("Cancel", NeutralColor, CloseDialog),
                new SheetAction("Save", AccentColor, save));
            EndDialog();
            input.Select();
            input.ActivateInputField();
            input.ActivateInputField();
        }

        void ShowConfirm(string title, string message, string confirmLabel, Color confirmColor, Action onConfirm)
        {
            RectTransform box = BeginDialog(title, 900, 520);
            AddMessage(box, message);
            AddButtonRow(box,
                new SheetAction("Cancel", NeutralColor, CloseDialog),
                new SheetAction(confirmLabel, confirmColor, () => { CloseDialog(); onConfirm(); }));
            EndDialog();
        }

        void ShowActionSheet(string title, params SheetAction[] actions)
        {
            const float rowH = 112f, gap = 20f;
            float height = 140f + (actions.Length + 1) * (rowH + gap) + 30f;
            RectTransform box = BeginDialog(title, 800, height);

            float y = -130f;
            for (int i = 0; i <= actions.Length; i++)
            {
                bool isCancel = i == actions.Length;
                SheetAction a = isCancel ? new SheetAction("Cancel", new Color(1, 1, 1, 0.08f), null) : actions[i];
                Action act = a.action;
                var b = MakePillButton(box, a.label, a.color, rowH, () =>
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
            Pill(bg, offsetMax.y - offsetMin.y);
            bg.color = new Color(1, 1, 1, 0.08f);

            var area = NewRect("Text Area", inputRt);
            Stretch(area);
            area.offsetMin = new Vector2(44, 10);
            area.offsetMax = new Vector2(-44, -10);
            area.gameObject.AddComponent<RectMask2D>();

            var placeholder = NewText(area, placeholderText, 40, TextAlignmentOptions.MidlineLeft);
            placeholder.color = new Color(MutedTextColor.r, MutedTextColor.g, MutedTextColor.b, 0.7f);
            placeholder.textWrappingMode = TextWrappingModes.NoWrap;
            placeholder.raycastTarget = false;
            Stretch(placeholder.rectTransform);

            var text = NewText(area, "", 40, TextAlignmentOptions.MidlineLeft, false, true);
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.overflowMode = TextOverflowModes.Overflow;
            Stretch(text.rectTransform);

            var input = inputRt.gameObject.AddComponent<TMP_InputField>();
            input.textViewport = area;
            input.textComponent = text;
            input.placeholder = placeholder;
            input.targetGraphic = bg;
            input.fontAsset = text.font;
            input.pointSize = 40;
            input.characterLimit = 40;
            input.lineType = TMP_InputField.LineType.SingleLine;
            input.caretWidth = 3;
            input.customCaretColor = true;
            input.caretColor = AccentColor;
            input.selectionColor = new Color(AccentColor.r, AccentColor.g, AccentColor.b, 0.45f);
            input.text = initial ?? "";

            var shown = NewText(area, "", 40, TextAlignmentOptions.MidlineRight);
            liveTexts.Remove(shown);
            shown.textWrappingMode = TextWrappingModes.NoWrap;
            shown.overflowMode = TextOverflowModes.Overflow;
            shown.raycastTarget = false;
            Stretch(shown.rectTransform);
            shown.gameObject.SetActive(false);
            rtlInputs.Add(new KeyValuePair<TMP_InputField, TextMeshProUGUI>(input, shown));
            return input;
        }

        void UpdateRtlInputs()
        {
            for (int i = rtlInputs.Count - 1; i >= 0; i--)
            {
                TMP_InputField input = rtlInputs[i].Key;
                TextMeshProUGUI shown = rtlInputs[i].Value;
                if (input == null || shown == null) { rtlInputs.RemoveAt(i); continue; }
                if (!input.gameObject.activeInHierarchy) continue;

                string raw = input.text ?? "";
                bool rtl = HasArabic(raw);
                if (shown.gameObject.activeSelf != rtl) shown.gameObject.SetActive(rtl);
                Color c = input.textComponent.color;
                float alpha = rtl ? 0f : TextColor.a;
                if (!Mathf.Approximately(c.a, alpha)) { c.a = alpha; input.textComponent.color = c; }
                Color caret = input.caretColor;
                float caretAlpha = rtl ? 0f : 1f;
                if (!Mathf.Approximately(caret.a, caretAlpha)) { caret.a = caretAlpha; input.caretColor = caret; }
                Color sel = input.selectionColor;
                float selAlpha = rtl ? 0f : 0.45f;
                if (!Mathf.Approximately(sel.a, selAlpha)) { sel.a = selAlpha; input.selectionColor = sel; }
                if (!rtl) continue;

                bool blinkOn = input.isFocused && Mathf.Repeat(Time.unscaledTime, 1f) < 0.55f;
                if (input.isFocused) keepAwake = true;
                string want = raw + (input.isFocused ? (blinkOn ? "|" : "\u200F ") : "");
                if (shown.text != want) shown.text = want;
            }
        }

        void BuildUI()
        {
            var canvasGo = new GameObject("App UI");
            canvasGo.transform.SetParent(transform, false);
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 100;
            scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = Screen.width > Screen.height ? new Vector2(1920, 1080) : new Vector2(1080, 1920);
            scaler.matchWidthOrHeight = 0.5f;
            raycaster = canvasGo.AddComponent<GraphicRaycaster>();
            canvasRoot = (RectTransform)canvasGo.transform;

            BuildViewerUI();
            BuildHomeUI();
            BuildLayoutUI();

            dialogLayer = NewRect("Dialogs", canvasRoot);
            Stretch(dialogLayer);

            var overlaySafe = NewSafeArea("Overlay Safe Area", canvasRoot);
            var hint = NewRect("Hint", overlaySafe);
            hint.anchorMin = hint.anchorMax = hint.pivot = new Vector2(0.5f, 1);
            hint.sizeDelta = new Vector2(700, 130);
            hint.anchoredPosition = new Vector2(0, -180);
            var hintImg = hint.gameObject.AddComponent<Image>();
            Round(hintImg, 36f);
            hintImg.color = SurfaceColor;
            hintImg.raycastTarget = false;
            hintText = NewText(hint, "", 32, TextAlignmentOptions.Center);
            hintText.raycastTarget = false;
            Stretch(hintText.rectTransform, 24);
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
            bg.color = BackgroundColor;
            homeScreen = home.gameObject;

            var patternTex = Resources.Load<Texture2D>("HomePattern");
            if (patternTex != null)
            {
                var pattern = NewRect("Pattern", home).gameObject.AddComponent<RawImage>();
                pattern.texture = patternTex;
                pattern.raycastTarget = false;
                pattern.color = new Color(1f, 1f, 1f, backgroundOpacity);
                homePattern = pattern;
                var fit = pattern.gameObject.AddComponent<AspectRatioFitter>();
                fit.aspectMode = AspectRatioFitter.AspectMode.EnvelopeParent;
                fit.aspectRatio = 1f;
            }

            var safe = NewSafeArea("Home Safe Area", home);

            pagerViewport = NewRect("Pages", safe);
            Stretch(pagerViewport);
            pagerViewport.gameObject.AddComponent<RectMask2D>();
            pager = NewRect("Strip", pagerViewport);
            Stretch(pager);
            homePages[0] = BuildHomePage(false);
            homePages[1] = BuildHomePage(true);

            BuildModeSwitch(safe);

            var lang = (RectTransform)MakeLanguageButton(safe).transform;
            homeLang = lang;
            lang.anchorMin = lang.anchorMax = lang.pivot = new Vector2(1, 1);
            lang.anchoredPosition = new Vector2(-30, -30);

            var community = MakeIconButton(safe, communityIcon, 112f, () => SetCommunityOpen(!communityOpen));
            community.GetComponent<Image>().color = SurfaceColor;
            var crt = (RectTransform)community.transform;
            crt.anchorMin = crt.anchorMax = crt.pivot = new Vector2(1, 1);
            crt.anchoredPosition = new Vector2(-30 - 112 - 20, -30);
            ((RectTransform)crt.Find("Icon")).sizeDelta = new Vector2(64, 64);
            communityButtonRt = crt;

            var blocker = NewRect("Community Blocker", safe);
            Stretch(blocker);
            var blockImg = blocker.gameObject.AddComponent<Image>();
            blockImg.color = new Color(0, 0, 0, 0);
            var blockBtn = blocker.gameObject.AddComponent<Button>();
            blockBtn.transition = Selectable.Transition.None;
            blockBtn.onClick.AddListener(() => SetCommunityOpen(false));
            blocker.SetSiblingIndex(lang.GetSiblingIndex());
            communityBlocker = blocker.gameObject;
            communityBlocker.SetActive(false);

            var panel = NewRect("Community", safe);
            panel.anchorMin = new Vector2(1, 0);
            panel.anchorMax = new Vector2(1, 1);
            panel.pivot = new Vector2(0, 0.5f);
            panel.sizeDelta = new Vector2(CommunityWidth, -60);
            panel.anchoredPosition = Vector2.zero;
            var panelImg = panel.gameObject.AddComponent<Image>();
            Round(panelImg, 44f);
            panelImg.color = SurfaceColor;
            communityPanel = panel;

            var title = NewText(panel, "Community", 44, TextAlignmentOptions.Center, true);
            title.raycastTarget = false;
            title.textWrappingMode = TextWrappingModes.NoWrap;
            var trt = title.rectTransform;
            trt.anchorMin = new Vector2(0, 1);
            trt.anchorMax = new Vector2(1, 1);
            trt.offsetMin = new Vector2(60, -120);
            trt.offsetMax = new Vector2(-30, -40);

            communityGrid = NewRect("Links", panel);
            communityGrid.anchorMin = new Vector2(0, 1);
            communityGrid.anchorMax = new Vector2(1, 1);
            communityGrid.pivot = new Vector2(0.5f, 1);
            communityGrid.offsetMin = new Vector2(50, -950);
            communityGrid.offsetMax = new Vector2(-20, -150);
            var grid = communityGrid.gameObject.AddComponent<GridLayoutGroup>();
            grid.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
            grid.constraintCount = 1;
            grid.cellSize = new Vector2(300, 190);
            grid.spacing = new Vector2(0, 14);
            grid.childAlignment = TextAnchor.UpperCenter;

            communityEmpty = NewText(panel, "Community links are coming soon.", 32, TextAlignmentOptions.Top);
            rtlBodyTexts.Add(communityEmpty);
            SetText(communityEmpty, "Community links are coming soon.");
            communityEmpty.color = MutedTextColor;
            communityEmpty.raycastTarget = false;
            var ert = communityEmpty.rectTransform;
            ert.anchorMin = new Vector2(0, 1);
            ert.anchorMax = new Vector2(1, 1);
            ert.offsetMin = new Vector2(70, -320);
            ert.offsetMax = new Vector2(-40, -160);

            var faq = NewText(panel, "<u>FAQ</u>", 34, TextAlignmentOptions.Center, true);
            faq.color = AccentColor;
            var frt = faq.rectTransform;
            frt.anchorMin = frt.anchorMax = frt.pivot = new Vector2(0.5f, 0f);
            frt.sizeDelta = new Vector2(200, 70);
            frt.anchoredPosition = new Vector2(15, 30);
            var faqBtn = faq.gameObject.AddComponent<Button>();
            faqBtn.targetGraphic = faq;
            faqBtn.onClick.AddListener(() => { if (!string.IsNullOrEmpty(faqLink)) Application.OpenURL(faqLink.Trim()); });
            communityFaq = faq.gameObject;

            var arrow = MakeIconButton(panel, chevronIcon, 84f, () => SetCommunityOpen(false));
            arrow.GetComponent<Image>().color = NeutralColor;
            var art = (RectTransform)arrow.transform;
            art.anchorMin = art.anchorMax = new Vector2(0f, 0.5f);
            art.pivot = new Vector2(0.5f, 0.5f);
            art.anchoredPosition = Vector2.zero;
            art.Find("Icon").localEulerAngles = new Vector3(0, 0, 180f);
            panel.gameObject.SetActive(false);
        }

        void SetCommunityOpen(bool open)
        {
            if (communityPanel == null) return;
            communityOpen = open;
            if (open)
            {
                BuildCommunityLinks();
                communityPanel.gameObject.SetActive(true);
            }
            communityBlocker.SetActive(open);
        }

        void AnimateCommunity()
        {
            if (communityPanel == null) return;
            float target = communityOpen ? 1f : 0f;
            if (Mathf.Approximately(communityAnim, target)) return;
            keepAwake = true;
            communityAnim = Mathf.MoveTowards(communityAnim, target, Time.unscaledDeltaTime / 0.25f);
            ApplyCommunityAnim();
        }

        void ApplyCommunityAnim()
        {
            float e = 1f - Mathf.Pow(1f - communityAnim, 3f);
            communityPanel.anchoredPosition = new Vector2(-(CommunityWidth + 30f) * e, 0f);
            float langX = Mathf.Lerp(-30f, -(CommunityWidth + 30f) - 20f, e);
            homeLang.anchoredPosition = new Vector2(langX, -30f);
            communityButtonRt.anchoredPosition = new Vector2(langX - 112f - 20f, -30f);
            if (communityAnim <= 0f) communityPanel.gameObject.SetActive(false);
        }

        void CloseCommunityNow()
        {
            if (communityPanel == null) return;
            communityOpen = false;
            communityAnim = 0f;
            communityBlocker.SetActive(false);
            ApplyCommunityAnim();
        }

        void BuildCommunityLinks()
        {
            for (int i = communityGrid.childCount - 1; i >= 0; i--) Destroy(communityGrid.GetChild(i).gameObject);
            int count = 0;
            string email = (communityEmail ?? "").Trim();
            if (email.Length > 0) { AddCommunityLink("email", emailIcon, AccentColor, "mailto:" + email, email); count++; }
            if (!string.IsNullOrEmpty(discordLink)) { AddCommunityLink("discord", discordIcon, Hex(0x5865F2), discordLink.Trim(), string.IsNullOrEmpty(discordName) ? "Discord" : discordName); count++; }
            if (!string.IsNullOrEmpty(instagramLink)) { AddCommunityLink("instagram", instagramIcon, Hex(0xD62976), instagramLink.Trim(), string.IsNullOrEmpty(instagramName) ? "Instagram" : instagramName); count++; }
            if (!string.IsNullOrEmpty(websiteLink)) { AddCommunityLink("website", globeIcon, NeutralColor, websiteLink.Trim(), string.IsNullOrEmpty(websiteName) ? "Website" : websiteName); count++; }
            bool hasFaq = !string.IsNullOrEmpty(faqLink);
            communityFaq.SetActive(hasFaq);
            communityEmpty.gameObject.SetActive(count == 0 && !hasFaq);
        }

        readonly Dictionary<string, Sprite> customIcons = new Dictionary<string, Sprite>();

        Sprite CustomIcon(string name)
        {
            Sprite sp;
            if (customIcons.TryGetValue(name, out sp)) return sp;
            var tex = Resources.Load<Texture2D>("Icons/" + name);
            sp = tex != null ? Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f)) : null;
            customIcons[name] = sp;
            return sp;
        }

        void AddCommunityLink(string key, Sprite drawn, Color color, string url, string label)
        {
            var item = NewRect(key, communityGrid);
            Sprite custom = CustomIcon(key);
            var btn = MakeIconButton(item, custom ?? drawn, 120f, () => Application.OpenURL(url));
            btn.GetComponent<Image>().color = custom != null ? NeutralColor : color;
            var brt = (RectTransform)btn.transform;
            brt.anchorMin = brt.anchorMax = brt.pivot = new Vector2(0.5f, 1f);
            brt.anchoredPosition = Vector2.zero;
            var icon = (RectTransform)brt.Find("Icon");
            icon.sizeDelta = custom != null ? new Vector2(78, 78) : new Vector2(64, 64);
            icon.GetComponent<Image>().preserveAspect = true;

            var t = NewText(item, label, 26, TextAlignmentOptions.Top);
            t.color = MutedTextColor;
            t.raycastTarget = false;
            t.enableAutoSizing = true;
            t.fontSizeMin = 16;
            t.fontSizeMax = 26;
            var tr = t.rectTransform;
            tr.anchorMin = new Vector2(0, 1);
            tr.anchorMax = new Vector2(1, 1);
            tr.offsetMin = new Vector2(0, -190);
            tr.offsetMax = new Vector2(0, -126);
        }


        HomePageUI BuildHomePage(bool creator)
        {
            var page = new HomePageUI { creator = creator };
            page.root = NewRect(creator ? "Creator Page" : "Client Page", pager);
            Stretch(page.root);

            page.content = MakeScrollList(page.root, Vector2.zero, Vector2.zero, 0f);
            page.scroll = page.content.GetComponentInParent<ScrollRect>();
            page.layout = page.content.GetComponent<VerticalLayoutGroup>();
            page.layout.padding = new RectOffset(40, 40, 50, HomeBottomPadding);
            page.layout.spacing = 28;
            page.layout.childAlignment = TextAnchor.UpperCenter;

            var title = NewText(page.content, AppTitle, 80, TextAlignmentOptions.Center, true);
            title.textWrappingMode = TextWrappingModes.NoWrap;
            title.enableAutoSizing = true;
            title.fontSizeMin = 40;
            title.fontSizeMax = 80;
            title.characterSpacing = 4f;
            title.gameObject.AddComponent<LayoutElement>().preferredHeight = 110;

            var sub = NewText(page.content, creator ? "Creator" : "Client", 34, TextAlignmentOptions.Center);
            sub.color = MutedTextColor;
            sub.gameObject.AddComponent<LayoutElement>().preferredHeight = 44;

            var row = NewRect("Actions", page.content);
            page.actions = row;
            row.gameObject.AddComponent<LayoutElement>().preferredHeight = 112;
            var hlg = row.gameObject.AddComponent<HorizontalLayoutGroup>();
            hlg.spacing = 20;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = false;
            hlg.childForceExpandHeight = true;
            if (creator)
            {
                var add = MakePillButton(row, "+  New project", AccentColor, 112f, ShowNewProjectDialog);
                add.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
            }
            else
            {
                var import = MakePillButton(row, "Import", NeutralColor, 112f, OnImportPressed);
                import.gameObject.AddComponent<LayoutElement>().flexibleWidth = 1f;
            }

            page.emptyText = NewText(page.content, "", 36, TextAlignmentOptions.Center);
            rtlBodyTexts.Add(page.emptyText);
            page.emptyText.color = MutedTextColor;
            page.emptyText.gameObject.AddComponent<LayoutElement>().preferredHeight = 260;

            if (!creator) page.mineLabel = HomeSectionLabel(page.content, "My projects");
            page.grid = HomeGrid(page.content, "Projects");
            if (!creator)
            {
                page.importLabel = HomeSectionLabel(page.content, "Imported");
                page.importGrid = HomeGrid(page.content, "Imported Projects");
            }
            return page;
        }

        GameObject HomeSectionLabel(RectTransform parent, string text)
        {
            var t = NewText(parent, text, 40, TextAlignmentOptions.BottomLeft, true);
            t.raycastTarget = false;
            t.gameObject.AddComponent<LayoutElement>().preferredHeight = 76;
            return t.gameObject;
        }

        static GridLayoutGroup HomeGrid(RectTransform parent, string name)
        {
            var gridRt = NewRect(name, parent);
            var grid = gridRt.gameObject.AddComponent<GridLayoutGroup>();
            grid.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
            grid.constraintCount = 2;
            grid.spacing = new Vector2(28, 28);
            grid.cellSize = new Vector2(480, 480);
            grid.childAlignment = TextAnchor.UpperLeft;
            return grid;
        }

        const int HomeBottomPadding = 180;

        void BuildModeSwitch(RectTransform parent)
        {
            var sw = NewRect("Mode Switch", parent);
            homeSwitch = sw;
            sw.anchorMin = sw.anchorMax = sw.pivot = new Vector2(0.5f, 0f);
            sw.sizeDelta = new Vector2(600, 104);
            sw.anchoredPosition = new Vector2(0, 36);
            var swBg = sw.gameObject.AddComponent<Image>();
            Pill(swBg, 104f);
            swBg.color = SurfaceColor;

            modeIndicator = NewRect("Indicator", sw);
            modeIndicator.offsetMin = new Vector2(8, 8);
            modeIndicator.offsetMax = new Vector2(-8, -8);
            var indImg = modeIndicator.gameObject.AddComponent<Image>();
            Pill(indImg, 88f);
            indImg.color = AccentColor;
            indImg.raycastTarget = false;

            BuildModeSegment(sw, "Client", personIcon, 0f, false, out clientLabel, out clientIcon);
            BuildModeSegment(sw, "Creator", creatorModeIcon, 0.5f, true, out creatorLabel, out creatorIcon);
            OrderModeIcons();
        }

        void OrderModeIcons()
        {
            foreach (Image icon in new[] { clientIcon, creatorIcon })
            {
                if (icon == null) continue;
                if (arabic) icon.transform.SetAsLastSibling();
                else icon.transform.SetAsFirstSibling();
            }
        }

        void BuildModeSegment(RectTransform sw, string label, Sprite icon, float x, bool creator,
            out TextMeshProUGUI labelText, out Image iconImage)
        {
            var seg = NewRect(label, sw);
            seg.anchorMin = new Vector2(x, 0f);
            seg.anchorMax = new Vector2(x + 0.5f, 1f);
            seg.offsetMin = seg.offsetMax = Vector2.zero;
            var hit = seg.gameObject.AddComponent<Image>();
            hit.color = new Color(0, 0, 0, 0);
            var btn = seg.gameObject.AddComponent<Button>();
            btn.targetGraphic = hit;
            btn.transition = Selectable.Transition.None;
            btn.onClick.AddListener(() => SwitchModeAnimated(creator));

            var hlg = seg.gameObject.AddComponent<HorizontalLayoutGroup>();
            hlg.childAlignment = TextAnchor.MiddleCenter;
            hlg.spacing = 14;
            hlg.childControlWidth = false;
            hlg.childControlHeight = false;
            hlg.childForceExpandWidth = false;
            hlg.childForceExpandHeight = false;

            iconImage = NewRect("Icon", seg).gameObject.AddComponent<Image>();
            iconImage.sprite = icon;
            iconImage.preserveAspect = true;
            iconImage.raycastTarget = false;
            iconImage.rectTransform.sizeDelta = new Vector2(46, 46);

            labelText = NewText(seg, label, 34, TextAlignmentOptions.MidlineLeft, true);
            labelText.raycastTarget = false;
            labelText.textWrappingMode = TextWrappingModes.NoWrap;
            labelText.rectTransform.sizeDelta = new Vector2(150, 60);
        }

        void BuildViewerUI()
        {
            var root = NewRect("Viewer", canvasRoot);
            Stretch(root);
            viewerRoot = root.gameObject;

            doorLayer = NewRect("Doors", root);
            Stretch(doorLayer);
            doorLayer.gameObject.AddComponent<Canvas>();
            doorRaycaster = doorLayer.gameObject.AddComponent<GraphicRaycaster>();
            doorGroup = doorLayer.gameObject.AddComponent<CanvasGroup>();

            var safe = NewSafeArea("Viewer Safe Area", root);

            emptyStateText = NewText(safe, "", 40, TextAlignmentOptions.Center);
            rtlBodyTexts.Add(emptyStateText);
            emptyStateText.raycastTarget = false;
            var emptyRt = emptyStateText.rectTransform;
            emptyRt.anchorMin = emptyRt.anchorMax = new Vector2(0.5f, 0.5f);
            emptyRt.sizeDelta = new Vector2(800, 300);

            topBar = NewRect("Top Buttons", safe);
            topBar.anchorMin = topBar.anchorMax = topBar.pivot = new Vector2(1, 1);
            topBar.anchoredPosition = new Vector2(-30, -30);
            topBar.sizeDelta = new Vector2(800, 112);
            var tb = topBar.gameObject.AddComponent<HorizontalLayoutGroup>();
            tb.spacing = 20;
            tb.childAlignment = TextAnchor.UpperRight;
            tb.childControlWidth = false;
            tb.childControlHeight = false;
            tb.childForceExpandWidth = false;
            tb.childForceExpandHeight = false;

            var book = MakeIconButton(topBar, bookIcon, 112f, () => ShowViewerTutorial(true));
            book.GetComponent<Image>().color = SurfaceColor;
            tutorialButton = book.gameObject;

            var dn = MakeIconButton(topBar, null, 112f, ToggleNight);
            dn.GetComponent<Image>().color = SurfaceColor;
            Destroy(dn.transform.Find("Icon").gameObject);
            sunImage = NewRect("Sun", dn.transform).gameObject.AddComponent<Image>();
            moonImage = NewRect("Moon", dn.transform).gameObject.AddComponent<Image>();
            sunImage.sprite = sunIcon;
            moonImage.sprite = moonIcon;
            foreach (Image im in new[] { sunImage, moonImage })
            {
                im.raycastTarget = false;
                im.preserveAspect = true;
                im.rectTransform.anchorMin = im.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
                im.rectTransform.sizeDelta = new Vector2(44, 44);
            }
            sunImage.rectTransform.anchoredPosition = new Vector2(-20, 0);
            moonImage.rectTransform.anchoredPosition = new Vector2(20, 0);
            dayNightButton = dn.gameObject;
            topGroup = topBar.gameObject.AddComponent<CanvasGroup>();
            MakeLanguageButton(topBar);

            var vr = MakeIconButton(topBar, vrIcon, 112f, OnVrButton);
            vr.GetComponent<Image>().color = SurfaceColor;
            vrButtonIcon = vr.transform.Find("Icon").GetComponent<Image>();
            vrButton = vr.gameObject;

            var menuBtn = MakeIconButton(topBar, menuIcon, 112f, () => SetMenuOpen(!menuOpen));
            menuBtn.GetComponent<Image>().color = SurfaceColor;
            menuButton = menuBtn.gameObject;

            var undoRow = NewRect("Undo", safe);
            undoRow.anchorMin = undoRow.anchorMax = undoRow.pivot = new Vector2(0, 1);
            undoRow.anchoredPosition = new Vector2(30, -30);
            undoRow.sizeDelta = new Vector2(244, 112);
            for (int i = 0; i < 2; i++)
            {
                bool redo = i == 1;
                var ub = MakeIconButton(undoRow, redo ? redoIcon : undoIcon, 112f, () => UndoRedo(redo));
                ub.GetComponent<Image>().color = SurfaceColor;
                var urt = (RectTransform)ub.transform;
                urt.anchorMin = urt.anchorMax = urt.pivot = new Vector2(0, 1);
                urt.anchoredPosition = new Vector2(i * 132, 0);
                var g = ub.gameObject.AddComponent<CanvasGroup>();
                if (redo) viewerRedoGroup = g; else viewerUndoGroup = g;
            }
            viewerUndoRow = undoRow.gameObject;
            viewerUndoRow.SetActive(false);

            menuPanelRect = NewRect("Menu Panel", safe);
            menuPanelRect.anchorMin = new Vector2(1, 0);
            menuPanelRect.anchorMax = new Vector2(1, 1);
            menuPanelRect.pivot = new Vector2(1, 1);
            menuPanelRect.offsetMin = new Vector2(-700, 30);
            menuPanelRect.offsetMax = new Vector2(-30, -160);
            var panelImg = menuPanelRect.gameObject.AddComponent<Image>();
            Round(panelImg, 44f);
            panelImg.color = SurfaceColor;
            menuPanel = menuPanelRect.gameObject;
            menuGroup = menuPanel.AddComponent<CanvasGroup>();
            var vlg = menuPanel.AddComponent<VerticalLayoutGroup>();
            vlg.padding = new RectOffset(28, 28, 26, 28);
            vlg.spacing = 18;
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;

            menuTitle = NewText(menuPanelRect, "", 42, TextAlignmentOptions.Center, true);
            menuTitle.textWrappingMode = TextWrappingModes.NoWrap;
            menuTitle.gameObject.AddComponent<LayoutElement>().preferredHeight = 70;

            BuildMenuHeader(menuPanelRect);

            var listHolder = NewRect("Rooms", menuPanelRect);
            listHolder.gameObject.AddComponent<LayoutElement>().flexibleHeight = 1f;
            roomListContent = MakeScrollList(listHolder, Vector2.zero, Vector2.zero, 14);
            roomListScroll = roomListContent.GetComponentInParent<ScrollRect>();
            roomListScroll.onValueChanged.AddListener(_ => OnRoomListScrolled());

            var expand = MakeIconButton(menuPanelRect, chevronIcon, 84f, () =>
            {
                menuExpanded = !menuExpanded;
                roomListScroll.StopMovement();
                expandIcon.localEulerAngles = new Vector3(0, 0, menuExpanded ? 180f : 0f);
                RefreshRoomList();
            });
            expand.onClick.AddListener(() => { if (menuExpanded) SetHeaderOpen(false); });
            expand.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
            expand.GetComponent<Image>().color = NeutralColor;
            var exRt = (RectTransform)expand.transform;
            exRt.anchorMin = exRt.anchorMax = new Vector2(0f, 0.5f);
            exRt.pivot = new Vector2(0.5f, 0.5f);
            exRt.anchoredPosition = Vector2.zero;
            expandIcon = (RectTransform)exRt.Find("Icon");
            menuPanel.SetActive(false);

            var ret = NewRect("Reticle", root);
            ret.anchorMin = ret.anchorMax = new Vector2(0.5f, 0.5f);
            ret.sizeDelta = new Vector2(190, 190);
            reticleImage = ret.gameObject.AddComponent<Image>();
            reticleImage.sprite = doorIcon;
            reticleImage.preserveAspect = true;
            reticleImage.raycastTarget = false;
            reticle = ret.gameObject;

            placementBarRect = NewRect("Placement Bar", safe);
            placementBarRect.anchorMin = placementBarRect.anchorMax = placementBarRect.pivot = new Vector2(0.5f, 0);
            placementBarRect.sizeDelta = new Vector2(1000, 330);
            placementBarRect.anchoredPosition = new Vector2(0, 30);
            var barImg = placementBarRect.gameObject.AddComponent<Image>();
            Round(barImg, 44f);
            barImg.color = SurfaceColor;
            placementBar = placementBarRect.gameObject;

            placementText = NewText(placementBarRect, "", 32, TextAlignmentOptions.Center);
            var ptRt = placementText.rectTransform;
            ptRt.anchorMin = new Vector2(0, 1);
            ptRt.anchorMax = new Vector2(1, 1);
            ptRt.offsetMin = new Vector2(36, -180);
            ptRt.offsetMax = new Vector2(-36, -24);

            var buttons = NewRect("Buttons", placementBarRect);
            buttons.anchorMin = new Vector2(0, 0);
            buttons.anchorMax = new Vector2(1, 0);
            buttons.pivot = new Vector2(0.5f, 0);
            buttons.offsetMin = new Vector2(30, 30);
            buttons.offsetMax = new Vector2(-30, 138);
            var bHlg = buttons.gameObject.AddComponent<HorizontalLayoutGroup>();
            bHlg.spacing = 20;
            bHlg.childControlWidth = true;
            bHlg.childControlHeight = true;
            bHlg.childForceExpandWidth = true;
            bHlg.childForceExpandHeight = true;
            cancelButton = MakePillButton(buttons, "Cancel", NeutralColor, 108f, OnCancelPlacementPressed).gameObject;
            cancelButtonText = cancelButton.GetComponentInChildren<TextMeshProUGUI>();
            placeButtonText = MakePillButton(buttons, "Place door", AccentColor, 108f, OnPlaceDoorPressed).GetComponentInChildren<TextMeshProUGUI>();
        }

        void BuildMenuHeader(RectTransform panel)
        {
            var header = NewRect("Header", panel);
            headerLayout = header.gameObject.AddComponent<LayoutElement>();
            headerLayout.preferredHeight = headerLayout.minHeight = HeaderOpenHeight();
            header.gameObject.AddComponent<RectMask2D>();

            headerFull = NewRect("Full", header);
            headerFull.anchorMin = new Vector2(0, 1);
            headerFull.anchorMax = new Vector2(1, 1);
            headerFull.pivot = new Vector2(0.5f, 1);
            headerFull.sizeDelta = new Vector2(0, 400);
            headerFullGroup = headerFull.gameObject.AddComponent<CanvasGroup>();
            var vlg = headerFull.gameObject.AddComponent<VerticalLayoutGroup>();
            vlg.spacing = 18;
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;

            var navRow = NewRect("Nav", headerFull);
            navRow.gameObject.AddComponent<LayoutElement>().preferredHeight = 130;
            var navHlg = navRow.gameObject.AddComponent<HorizontalLayoutGroup>();
            navHlg.spacing = 18;
            navHlg.childAlignment = TextAnchor.MiddleCenter;
            navHlg.childControlWidth = true;
            navHlg.childControlHeight = true;
            navHlg.childForceExpandWidth = false;
            navHlg.childForceExpandHeight = true;
            MakeTileButton(navRow, homeIcon, "Home", () => { SetMenuOpen(false); RequestGoHome(); });
            menuExportButton = MakeTileButton(navRow, exportIcon, "Export", OnViewerExportPressed).gameObject;
            layoutTile = MakeTileButton(navRow, layoutIcon, "Layout", OpenLayout).gameObject;

            var add = MakePillButton(headerFull, "+  Add room", AccentColor, 104f, OnAddRoomPressed);
            add.gameObject.AddComponent<LayoutElement>().preferredHeight = 104;
            addButton = add.gameObject;

            BuildSensitivity(headerFull);

            var bar = NewRect("Bar", header);
            bar.anchorMin = new Vector2(0, 1);
            bar.anchorMax = new Vector2(1, 1);
            bar.pivot = new Vector2(0.5f, 1);
            bar.sizeDelta = new Vector2(0, HeaderBarHeight);
            var barImg = bar.gameObject.AddComponent<Image>();
            Pill(barImg, HeaderBarHeight);
            barImg.color = CardColor;
            var barBtn = bar.gameObject.AddComponent<Button>();
            barBtn.targetGraphic = barImg;
            barBtn.onClick.AddListener(() => SetHeaderOpen(true));
            headerBarGroup = bar.gameObject.AddComponent<CanvasGroup>();
            var barHlg = bar.gameObject.AddComponent<HorizontalLayoutGroup>();
            barHlg.childAlignment = TextAnchor.MiddleCenter;
            barHlg.spacing = 40;
            barHlg.childControlWidth = false;
            barHlg.childControlHeight = false;
            barHlg.childForceExpandWidth = false;
            barHlg.childForceExpandHeight = false;
            MakeBarIcon(bar, homeIcon);
            barExportIcon = MakeBarIcon(bar, exportIcon);
            barLayoutIcon = MakeBarIcon(bar, layoutIcon);
            barAddIcon = MakeBarIcon(bar, plusIcon);

            var fold = MakeIconButton(header, chevronIcon, 64f, () => SetHeaderOpen(false));
            fold.GetComponent<Image>().color = NeutralColor;
            var foldRt = (RectTransform)fold.transform;
            foldRt.anchorMin = foldRt.anchorMax = new Vector2(0.5f, 0f);
            foldRt.pivot = new Vector2(0.5f, 0f);
            foldRt.anchoredPosition = new Vector2(0, 4);
            foldRt.Find("Icon").localEulerAngles = new Vector3(0, 0, -90f);
            headerFoldGroup = fold.gameObject.AddComponent<CanvasGroup>();
        }

        const float HeaderBarHeight = 64f;
        const float HeaderFoldReserve = 74f;
        readonly List<LayoutElement> menuTiles = new List<LayoutElement>();

        void SizeMenuTiles()
        {
            float inner = menuWidth - 56f;
            float w = Mathf.Floor(Mathf.Clamp((inner - 2f * 18f) / 3f, 120f, 190f));
            foreach (LayoutElement le in menuTiles)
                if (!Mathf.Approximately(le.preferredWidth, w)) le.minWidth = le.preferredWidth = w;
        }

        float HeaderContentHeight()
        {
            float h = 130f + 18f + 110f;
            if (CanEdit) h += 104f + 18f;
            if (vrMode) h += 110f + 18f;
            return h;
        }

        float HeaderOpenHeight()
        {
            return HeaderContentHeight() + HeaderFoldReserve;
        }

        GameObject MakeBarIcon(Transform bar, Sprite icon)
        {
            var img = NewRect("Icon", bar).gameObject.AddComponent<Image>();
            img.sprite = icon;
            img.preserveAspect = true;
            img.color = MutedTextColor;
            img.raycastTarget = false;
            img.rectTransform.sizeDelta = new Vector2(36, 36);
            return img.gameObject;
        }

        Button MakeTileButton(Transform parent, Sprite icon, string label, UnityAction onClick)
        {
            var rt = NewRect("Tile " + label, parent);
            var le = rt.gameObject.AddComponent<LayoutElement>();
            le.minWidth = le.preferredWidth = 190;
            le.flexibleWidth = 0;
            menuTiles.Add(le);
            var img = rt.gameObject.AddComponent<Image>();
            Round(img, 28f);
            img.color = NeutralColor;
            var btn = rt.gameObject.AddComponent<Button>();
            btn.targetGraphic = img;
            btn.onClick.AddListener(onClick);

            var iconRt = NewRect("Icon", rt);
            iconRt.anchorMin = iconRt.anchorMax = new Vector2(0.5f, 1f);
            iconRt.pivot = new Vector2(0.5f, 1f);
            iconRt.sizeDelta = new Vector2(52, 52);
            iconRt.anchoredPosition = new Vector2(0, -20);
            var iconImg = iconRt.gameObject.AddComponent<Image>();
            iconImg.sprite = icon;
            iconImg.preserveAspect = true;
            iconImg.raycastTarget = false;

            var text = NewText(rt, label, 26, TextAlignmentOptions.Center, true);
            text.raycastTarget = false;
            text.textWrappingMode = TextWrappingModes.NoWrap;
            var trt = text.rectTransform;
            trt.anchorMin = new Vector2(0, 0);
            trt.anchorMax = new Vector2(1, 0);
            trt.pivot = new Vector2(0.5f, 0);
            trt.sizeDelta = new Vector2(0, 44);
            trt.anchoredPosition = new Vector2(0, 14);
            return btn;
        }

        void SetHeaderOpen(bool open)
        {
            headerOpen = open;
            scrollYAtOpen = roomListContent != null ? Mathf.Max(0f, roomListContent.anchoredPosition.y) : 0f;
        }

        const float PullToOpen = 70f;

        void OnRoomListScrolled()
        {
            if (roomListContent == null) return;
            float y = roomListContent.anchoredPosition.y;
            if (headerOpen) { if (y - scrollYAtOpen > 60f) SetHeaderOpen(false); }
            else if (y < -PullToOpen) SetHeaderOpen(true);
        }

        float headerApplied = -1f, headerAppliedContent = -1f;

        void AnimateHeader()
        {
            float target = headerOpen ? 1f : 0f;
            if (!Mathf.Approximately(headerAnim, target))
            {
                keepAwake = true;
                headerAnim = Mathf.MoveTowards(headerAnim, target, Time.unscaledDeltaTime / 0.2f);
            }
            float content = HeaderContentHeight();
            if (headerAnim == headerApplied && content == headerAppliedContent) return;
            headerApplied = headerAnim;
            headerAppliedContent = content;
            float e = headerAnim * headerAnim * (3f - 2f * headerAnim);

            float hh = Mathf.Lerp(HeaderBarHeight, HeaderOpenHeight(), e);
            headerLayout.preferredHeight = headerLayout.minHeight = hh;
            headerFull.sizeDelta = new Vector2(0, content);
            headerFull.localScale = new Vector3(1f, Mathf.Max(0.001f, e), 1f);
            headerFullGroup.alpha = e;
            headerFullGroup.blocksRaycasts = headerFullGroup.interactable = e > 0.95f;
            headerBarGroup.alpha = 1f - e;
            headerBarGroup.blocksRaycasts = headerBarGroup.interactable = e < 0.05f;
            headerFoldGroup.alpha = e;
            headerFoldGroup.blocksRaycasts = headerFoldGroup.interactable = e > 0.95f;
        }

        void BuildSensitivity(RectTransform parent)
        {
            sensitivitySlider = MakeSlider(parent, "Look sensitivity", 0.3f, 2.5f, sensitivity, v =>
            {
                sensitivity = v;
                PlayerPrefs.SetFloat(PrefSensitivity, v);
            }, out sensitivityBlock);
            MakeSlider(parent, "VR: distance between the two views", 0.3f, 0.7f, vrSeparation, v =>
            {
                vrSeparation = v;
                PlayerPrefs.SetFloat(PrefVrSeparation, v);
            }, out vrSeparationBlock);
            MakeSlider(parent, "VR: field of view", 50f, 110f, vrFov, v =>
            {
                vrFov = v;
                PlayerPrefs.SetFloat(PrefVrFov, v);
            }, out vrFovBlock);
            vrSeparationBlock.SetActive(false);
            vrFovBlock.SetActive(false);
        }

        Slider MakeSlider(RectTransform parent, string title, float min, float max, float value, UnityAction<float> onChange, out GameObject blockObject)
        {
            var block = NewRect(title, parent);
            block.gameObject.AddComponent<LayoutElement>().preferredHeight = 110;
            blockObject = block.gameObject;

            var label = NewText(block, title, 28, TextAlignmentOptions.TopLeft);
            label.color = MutedTextColor;
            label.raycastTarget = false;
            var lrt = label.rectTransform;
            lrt.anchorMin = new Vector2(0, 1);
            lrt.anchorMax = new Vector2(1, 1);
            lrt.offsetMin = new Vector2(8, -44);
            lrt.offsetMax = new Vector2(-8, 0);

            var sliderRt = NewRect("Slider", block);
            sliderRt.anchorMin = new Vector2(0, 0);
            sliderRt.anchorMax = new Vector2(1, 0);
            sliderRt.pivot = new Vector2(0.5f, 0);
            sliderRt.offsetMin = new Vector2(8, 0);
            sliderRt.offsetMax = new Vector2(-8, 60);

            var track = NewRect("Background", sliderRt);
            track.anchorMin = new Vector2(0, 0.5f);
            track.anchorMax = new Vector2(1, 0.5f);
            track.sizeDelta = new Vector2(0, 12);
            var trackImg = track.gameObject.AddComponent<Image>();
            Pill(trackImg, 12f);
            trackImg.color = NeutralColor;

            var fillArea = NewRect("Fill Area", sliderRt);
            fillArea.anchorMin = new Vector2(0, 0.5f);
            fillArea.anchorMax = new Vector2(1, 0.5f);
            fillArea.sizeDelta = new Vector2(0, 12);
            var fill = NewRect("Fill", fillArea);
            fill.anchorMin = Vector2.zero;
            fill.anchorMax = new Vector2(0, 1);
            fill.sizeDelta = Vector2.zero;
            var fillImg = fill.gameObject.AddComponent<Image>();
            Pill(fillImg, 12f);
            fillImg.color = AccentColor;
            fillImg.raycastTarget = false;

            var handleArea = NewRect("Handle Slide Area", sliderRt);
            Stretch(handleArea);
            handleArea.offsetMin = new Vector2(24, 0);
            handleArea.offsetMax = new Vector2(-24, 0);
            var handle = NewRect("Handle", handleArea);
            handle.anchorMin = new Vector2(0, 0);
            handle.anchorMax = new Vector2(0, 1);
            handle.sizeDelta = new Vector2(48, 0);
            var handleImg = handle.gameObject.AddComponent<Image>();
            handleImg.sprite = circleSprite;
            handleImg.preserveAspect = true;
            handleImg.color = Color.white;

            var slider = sliderRt.gameObject.AddComponent<Slider>();
            slider.fillRect = fill;
            slider.handleRect = handle;
            slider.targetGraphic = handleImg;
            slider.direction = Slider.Direction.LeftToRight;
            slider.minValue = min;
            slider.maxValue = max;
            slider.SetValueWithoutNotify(value);
            slider.onValueChanged.AddListener(onChange);
            return slider;
        }

        void Relayout()
        {
            if (canvasRoot.rect.width < 100f || canvasRoot.rect.height < 100f) return;
            laidOutSize = canvasRoot.rect.size;
            float safeFraction = safeAreas.Count > 0 ? safeAreas[0].anchorMax.x - safeAreas[0].anchorMin.x : 1f;
            float width = laidOutSize.x * Mathf.Max(0.1f, safeFraction);

            const float minCard = 340f, spacing = 28f;
            float side = Mathf.Max(40f, (width - 1500f) / 2f);
            float inner = width - side * 2f;
            int cols = Mathf.Clamp(Mathf.FloorToInt((inner + spacing) / (minCard + spacing)), 2, 6);
            float cell = Mathf.Floor((inner - spacing * (cols - 1)) / cols);
            foreach (HomePageUI page in homePages)
            {
                page.layout.padding = new RectOffset(Mathf.RoundToInt(side), Mathf.RoundToInt(side), 160, HomeBottomPadding);
                foreach (GridLayoutGroup g in new[] { page.grid, page.importGrid })
                {
                    if (g == null) continue;
                    g.constraintCount = cols;
                    g.cellSize = new Vector2(cell, cell);
                }
                LayoutRebuilder.MarkLayoutForRebuild(page.content);
            }
            LayoutPages();

            if (menuOpen && menuExpanded) RefreshRoomList();
            placementBarRect.sizeDelta = new Vector2(Mathf.Min(1000f, width - 60f), placementBarRect.sizeDelta.y);
            if (layoutOpen) RefreshLayoutChrome();
        }

        RectTransform MakeScrollList(RectTransform parent, Vector2 offsetMin, Vector2 offsetMax, float spacing)
        {
            var scrollRt = NewRect("Scroll View", parent);
            scrollRt.anchorMin = new Vector2(0, 0);
            scrollRt.anchorMax = new Vector2(1, 1);
            scrollRt.offsetMin = offsetMin;
            scrollRt.offsetMax = offsetMax;
            var scrollImg = scrollRt.gameObject.AddComponent<Image>();
            scrollImg.color = new Color(0, 0, 0, 0);
            var scroll = scrollRt.gameObject.AddComponent<ScrollRect>();
            scroll.horizontal = false;
            scroll.movementType = ScrollRect.MovementType.Elastic;
            scroll.scrollSensitivity = 30f;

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
            appliedSafeArea = new Rect();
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
            laidOutSize = Vector2.zero;
        }

        static RectTransform NewRect(string name, Transform parent)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.layer = 5;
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

        static readonly string[] ArabicText =
        {
            "Saved.", "تم الحفظ.",
            "Add a 360° photo to every room first.", "أضف صورة 360° لكل غرفة أولاً.",
            "No projects yet.\nTap <b>New project</b> to start, or <b>Import</b> a project file.", "لا توجد مشاريع بعد.\nاضغط <b>مشروع جديد</b> للبدء، أو <b>استيراد</b> لفتح ملف مشروع.",
            "No projects yet.\nTap <b>Import</b> to open a project file you received.", "لا توجد مشاريع بعد.\nاضغط <b>استيراد</b> لفتح ملف مشروع استلمته.",
            "{0} room", "{0} غرفة",
            "{0} rooms", "{0} غرف",
            "{0} floor", "{0} طابق",
            "{0} floors", "{0} طوابق",
            "{0} and {1}", "{0} و{1}",
            "View only", "عرض فقط",
            "Rename", "إعادة تسمية",
            "Project name", "اسم المشروع",
            "Type a name", "اكتب اسماً",
            "Change thumbnail", "تغيير الصورة المصغرة",
            "Could not open that image. Try a JPG or PNG.", "تعذر فتح الصورة. جرّب JPG أو PNG.",
            "Export", "تصدير",
            "Delete", "حذف",
            "Delete project?", "حذف المشروع؟",
            "\"{0}\" and all its rooms will be removed from this device. This cannot be undone.", "سيُحذف \"{0}\" وكل غرفه من هذا الجهاز. لا يمكن التراجع عن ذلك.",
            "New project", "مشروع جديد",
            "Thumbnail (optional)", "الصورة المصغرة (اختياري)",
            "Choose image", "اختر صورة",
            "Cancel", "إلغاء",
            "Create", "إنشاء",
            "Could not create the project.", "تعذر إنشاء المشروع.",
            "Importing...", "جارٍ الاستيراد...",
            "Imported \"{0}\" (view only).", "تم استيراد \"{0}\" (عرض فقط).",
            "Could not import that file.", "تعذر استيراد هذا الملف.",
            "This is not a project file.", "هذا ليس ملف مشروع.",
            "This file was made with a newer version of the app. Please update.", "هذا الملف من إصدار أحدث من التطبيق. يرجى التحديث.",
            "Export is not supported on this device.", "التصدير غير مدعوم على هذا الجهاز.",
            "Preparing export...", "جارٍ تجهيز التصدير...",
            "Export failed.", "فشل التصدير.",
            "Project exported.", "تم تصدير المشروع.",
            "Export cancelled.", "تم إلغاء التصدير.",
            "Save changes?", "حفظ التغييرات؟",
            "Exit app?", "الخروج من التطبيق؟",
            "Website", "الموقع",
            "<u>FAQ</u>", "<u>الأسئلة الشائعة</u>",
            "No projects yet.\nTap <b>New project</b> to start.", "لا توجد مشاريع بعد.\nاضغط <b>مشروع جديد</b> للبدء.",
            "My projects", "مشاريعي",
            "Imported", "المستوردة",
            "Community", "المجتمع",
            "Email us", "راسلنا",
            "Discord", "ديسكورد",
            "Instagram", "إنستغرام",
            "FAQ", "الأسئلة الشائعة",
            "Community links are coming soon.", "روابط المجتمع قريباً.",
            "Drag with the mouse to look around. Scroll to zoom. The arrow keys turn the view too.", "اسحب بالماوس للنظر حولك. استخدم العجلة للتكبير. تعمل الأسهم أيضاً لتدوير المنظر.",
            "Click a door or stairs icon to walk to the next room.", "انقر على أيقونة باب أو درج للانتقال إلى الغرفة التالية.",
            "The menu at the top right (or press M) has all rooms, the Layout and Export.", "القائمة في أعلى اليمين (أو اضغط M) فيها كل الغرف والمخطط والتصدير.",
            "To add the next room, open the menu and click <b>+ Add room</b> (or press Shift+A), then place its door in the photo.", "لإضافة الغرفة التالية، افتح القائمة وانقر <b>+ إضافة غرفة</b> (أو اضغط Shift+A)، ثم ضع بابها في الصورة.",
            "Press Ctrl+Z to undo and Ctrl+Shift+Z to redo. Ctrl+S saves.", "اضغط Ctrl+Z للتراجع و Ctrl+Shift+Z للإعادة. Ctrl+S للحفظ.",
            "Click the book button any time to see these tips again. Esc goes back.", "انقر زر الكتاب في أي وقت لرؤية هذه النصائح مجدداً. Esc للرجوع.",
            "Drag to look around. Pinch to zoom.", "اسحب للنظر حولك. باعد إصبعيك للتكبير.",
            "Undo and redo are at the top left.", "التراجع والإعادة في أعلى اليسار.",
            "Tap the book button any time to see these tips again.", "اضغط زر الكتاب في أي وقت لرؤية هذه النصائح مجدداً.",
            "Click a circle to select it. Shift+click, or drag a box on empty space, to select more. Drag selected circles to move them together.", "انقر دائرة لتحديدها. استخدم Shift+نقر، أو اسحب مربعاً في مكان فارغ، لتحديد المزيد. اسحب الدوائر المحددة لتحريكها معاً.",
            "With two circles selected, press C to connect them or D to disconnect them. Right-click a circle or floor to delete it.", "عند تحديد دائرتين، اضغط C لربطهما أو D لفصلهما. انقر بالزر الأيمن على دائرة أو طابق لحذفه.",
            "Click a room to view it in 360°.", "انقر على غرفة لعرضها بزاوية 360°.",
            "Hold the mouse wheel and drag to move around, or double-click empty space and drag. Scroll to zoom.", "اضغط عجلة الماوس واسحب للتنقل، أو انقر مرتين في مكان فارغ واسحب. استخدم العجلة للتكبير.",
            "Drag the empty space to move around. Pinch to zoom.", "اسحب المساحة الفارغة للتنقل. باعد إصبعيك للتكبير.",
            "2 rooms selected · C to connect · D to disconnect · Delete to remove · drag to move", "غرفتان محددتان · C للربط · D للفصل · Delete للحذف · اسحب للتحريك",
            "{0} rooms selected · Delete to remove · drag to move", "{0} غرف محددة · Delete للحذف · اسحب للتحريك",
            "Click or drag a box to select · Shift+click for more · right-click to delete", "انقر أو اسحب مربعاً للتحديد · Shift+نقر للمزيد · زر أيمن للحذف",
            "Select two rooms first (Shift+click or drag a box).", "حدد غرفتين أولاً (Shift+نقر أو اسحب مربعاً).",
            "Do you want to close {0}?", "هل تريد إغلاق {0}؟",
            "Exit", "خروج",
            "You have unsaved changes in \"{0}\".", "لديك تغييرات غير محفوظة في \"{0}\".",
            "Discard", "تجاهل",
            "Save", "حفظ",
            "Could not save. Is the device storage full?", "تعذر الحفظ. هل مساحة الجهاز ممتلئة؟",
            "Save and export?", "حفظ وتصدير؟",
            "Your changes will be saved before exporting.", "سيتم حفظ تغييراتك قبل التصدير.",
            "Save & export", "حفظ وتصدير",
            "Add room", "إضافة غرفة",
            "New room (pick photo)", "غرفة جديدة (اختر صورة)",
            "Existing room", "غرفة موجودة",
            "Pick a room", "اختر غرفة",
            "Already connected", "متصلة بالفعل",
            "Connect to {0}", "ربط مع {0}",
            "Connect with", "الربط عبر",
            "Door", "باب",
            "Stairs", "درج",
            "Back", "رجوع",
            "Continue", "متابعة",
            "Where is {0}?", "أين {0}؟",
            "Floor (doors stay on this floor)", "الطابق (الأبواب تبقى في هذا الطابق)",
            "Floor", "الطابق",
            "+  Add floor", "+  إضافة طابق",
            "Place stairs", "ضع الدرج",
            "Place door", "ضع الباب",
            "Drag to move the photo until the door icon sits on the door to <b>{0}</b>, then tap Place door.", "اسحب الصورة حتى تصبح أيقونة الباب فوق الباب المؤدي إلى <b>{0}</b>، ثم اضغط ضع الباب.",
            "Drag to move the photo until the stairs icon sits on the stairs to <b>{0}</b>, then tap Place stairs.", "اسحب الصورة حتى تصبح أيقونة الدرج فوق الدرج المؤدي إلى <b>{0}</b>، ثم اضغط ضع الدرج.",
            "Tap the door to go to <b>{0}</b>.", "اضغط على الباب للذهاب إلى <b>{0}</b>.",
            "Tap the stairs to go to <b>{0}</b>.", "اضغط على الدرج للذهاب إلى <b>{0}</b>.",
            "Door placed. Drag to look around.", "تم وضع الباب. اسحب للنظر حولك.",
            "Stairs placed. Drag to look around.", "تم وضع الدرج. اسحب للنظر حولك.",
            "<b>{0}</b> has no 360° photo yet.", "<b>{0}</b> ليس لها صورة 360° بعد.",
            "Place the door to <b>{0}</b>: drag until the door icon sits on it, then tap Place door.", "ضع الباب المؤدي إلى <b>{0}</b>: اسحب حتى تصبح أيقونة الباب فوقه، ثم اضغط ضع الباب.",
            "Place the stairs to <b>{0}</b>: drag until the stairs icon sits on it, then tap Place stairs.", "ضع الدرج المؤدي إلى <b>{0}</b>: اسحب حتى تصبح أيقونة الدرج فوقه، ثم اضغط ضع الدرج.",
            "Could not load {0}.", "تعذر تحميل {0}.",
            "Are you sure?", "هل أنت متأكد؟",
            "Switch to VR? Put your phone in a VR headset. Tap the screen to show the buttons.", "التبديل إلى الواقع الافتراضي؟ ضع هاتفك في نظارة VR. اضغط على الشاشة لإظهار الأزرار.",
            "Enter VR", "دخول VR",
            "Later", "لاحقاً",
            "Open the menu (top right) and tap <b>Add room</b> to import your first 360° photo.", "افتح القائمة (أعلى اليمين) واضغط <b>إضافة غرفة</b> لاستيراد أول صورة 360°.",
            "This project has no rooms yet.", "لا توجد غرف في هذا المشروع بعد.",
            "No rooms yet. Tap Add room to import a 360° photo.", "لا توجد غرف بعد. اضغط إضافة غرفة لاستيراد صورة 360°.",
            "No rooms yet.", "لا توجد غرف بعد.",
            "Floor name", "اسم الطابق",
            "Room name", "اسم الغرفة",
            "Crop thumbnail", "قص الصورة المصغرة",
            "Add night photo", "إضافة صورة ليلية",
            "Change night photo", "تغيير الصورة الليلية",
            "Remove night photo", "إزالة الصورة الليلية",
            "This room has no night photo.", "لا توجد صورة ليلية لهذه الغرفة.",
            "Could not save the thumbnail.", "تعذر حفظ الصورة المصغرة.",
            "Drag to move  ·  pinch to zoom", "اسحب للتحريك  ·  قرّب بإصبعين للتكبير",
            "Creator", "المصمم",
            "Client", "العميل",
            "+  New project", "+  مشروع جديد",
            "Import", "استيراد",
            "Home", "الرئيسية",
            "Layout", "المخطط",
            "+  Add room", "+  إضافة غرفة",
            "+  Add stairs", "+  إضافة درج",
            "Look sensitivity", "حساسية النظر",
            "VR: distance between the two views", "VR: المسافة بين الصورتين",
            "VR: field of view", "VR: مجال الرؤية",
            "View", "عرض",
            "Image", "صورة",
            "Size", "الحجم",
            "Color", "اللون",
            "Connect", "ربط",
            "Disconnect", "فصل",
            "Add 360 photos first", "أضف صور 360 أولاً",
            "These rooms need a 360° photo: <b>{0}</b>. Tap a room to add its photo, or delete it.", "هذه الغرف تحتاج صورة 360°: <b>{0}</b>. اضغط على غرفة لإضافة صورتها، أو احذفها.",
            "OK", "حسناً",
            "No photo", "بلا صورة",
            "Small", "صغير",
            "Medium", "متوسط",
            "Large", "كبير",
            "XL", "كبير جداً",
            "Tap more circles or floors to select them. Tap a red bin to delete.", "اضغط دوائر أو طوابق أخرى لتحديدها. اضغط سلة الحذف الحمراء للحذف.",
            "Tap the room where the stairs start.", "اضغط على الغرفة التي يبدأ منها الدرج.",
            "Tap a room to connect it with <b>{0}</b>. Switch floor to join with stairs.", "اضغط على غرفة لربطها مع <b>{0}</b>. بدّل الطابق للربط بدرج.",
            "Tap a connected room to disconnect it from <b>{0}</b>.", "اضغط على غرفة متصلة لفصلها عن <b>{0}</b>.",
            "Tap a circle to select it · hold to delete · drag to move", "اضغط دائرة لتحديدها · اضغط مطولاً للحذف · اسحب للتحريك",
            "Tap a room to view it in 360°", "اضغط على غرفة لعرضها بـ 360°",
            "Keep at least one floor.", "أبقِ طابقاً واحداً على الأقل.",
            "This deletes {0}.", "سيتم حذف {0}.",
            "The 1 room on the deleted floors will be deleted too.", "وسيتم حذف غرفة واحدة في الطوابق المحذوفة أيضاً.",
            "The {0} rooms on the deleted floors will be deleted too.", "وسيتم حذف {0} غرف في الطوابق المحذوفة أيضاً.",
            "Delete {0}?", "حذف {0}؟",
            "Add a room on this floor first.", "أضف غرفة في هذا الطابق أولاً.",
            "Stairs from {0}", "درج من {0}",
            "Go to floor", "إلى الطابق",
            "Stairs to {0}", "درج إلى {0}",
            "+  New room", "+  غرفة جديدة",
            "<b>{0}</b> and <b>{1}</b> are already connected.", "<b>{0}</b> و<b>{1}</b> متصلتان بالفعل.",
            "Stairs added from <b>{0}</b> to <b>{1}</b> ({2}).", "تمت إضافة درج من <b>{0}</b> إلى <b>{1}</b> ({2}).",
            "Connected <b>{0}</b> and <b>{1}</b>.", "تم ربط <b>{0}</b> و<b>{1}</b>.",
            "<b>{0}</b> and <b>{1}</b> are not connected.", "<b>{0}</b> و<b>{1}</b> غير متصلتين.",
            "Disconnected <b>{0}</b> and <b>{1}</b>.", "تم فصل <b>{0}</b> و<b>{1}</b>.",
            "Add a 360° photo to <b>{0}</b> first.", "أضف صورة 360° إلى <b>{0}</b> أولاً.",
            "<b>{0}</b> is not connected to any room.", "<b>{0}</b> غير متصلة بأي غرفة.",
            "Delete room?", "حذف الغرفة؟",
            "\"{0}\" and its doors will be removed.", "سيتم حذف \"{0}\" وأبوابها.",
            "Night: rooms with a night photo show it.", "ليل: الغرف التي لها صورة ليلية تعرضها.",
            "Day", "نهار",
            "Night photo added to <b>{0}</b>. Use the sun / moon button to switch.", "تمت إضافة صورة ليلية إلى <b>{0}</b>. استخدم زر الشمس / القمر للتبديل.",
            "Could not add the night photo.", "تعذر إضافة الصورة الليلية.",
            "Done", "تم",
            "Added <b>{0}</b>. Tap it to add a 360° photo.", "تمت إضافة <b>{0}</b>. اضغط عليها لإضافة صورة 360°.",
            "Tip {0} of {1}", "نصيحة {0} من {1}",
            "Next", "التالي",
            "Got it", "فهمت",
            "Skip tutorial", "تخطي الشرح",
            "Welcome to {0}. Make 360° tours of your interiors and share them with your clients.", "مرحباً بك في {0}. اصنع جولات 360° لتصاميمك الداخلية وشاركها مع عملائك.",
            "Swipe left or right, or use the switch at the bottom, to change between Creator and Client.", "اسحب يميناً أو يساراً، أو استخدم المفتاح في الأسفل، للتبديل بين المصمم والعميل.",
            "Creator: tap <b>+ New project</b> to start. Client: tap <b>Import</b> to open a .pano file you received.", "المصمم: اضغط <b>+ مشروع جديد</b> للبدء. العميل: اضغط <b>استيراد</b> لفتح ملف .pano استلمته.",
            "Tap the globe at the top right to switch between English and Arabic.", "اضغط على الكرة الأرضية أعلى اليمين للتبديل بين الإنجليزية والعربية.",
            "Drag to look around. Pinch, or use the mouse wheel, to zoom.", "اسحب للنظر حولك. قرّب بإصبعين، أو استخدم عجلة الفأرة، للتكبير.",
            "Tap a door or stairs icon to walk to the next room.", "اضغط على أيقونة باب أو درج للانتقال إلى الغرفة التالية.",
            "The menu at the top right has all rooms, the Layout and Export.", "القائمة أعلى اليمين فيها كل الغرف والمخطط والتصدير.",
            "To add the next room, open the menu, tap <b>+ Add room</b>, then place its door in the photo.", "لإضافة الغرفة التالية، افتح القائمة واضغط <b>+ إضافة غرفة</b>، ثم ضع بابها في الصورة.",
            "The sun / moon button switches to night photos when a room has one.", "زر الشمس / القمر يبدّل إلى الصور الليلية إن وُجدت للغرفة.",
            "Tap the VR button and put your phone in a headset. Look at a door for a moment to go through it. Look down to face the start view again.", "اضغط زر VR وضع هاتفك في النظارة. انظر إلى باب لحظة للمرور منه. انظر للأسفل للعودة إلى الاتجاه الأول.",
            "Each circle is a room and each line is a door between two rooms. Floors are at the top.", "كل دائرة غرفة وكل خط باب بين غرفتين. الطوابق في الأعلى.",
            "Tap a circle for its tools. Hold a circle to delete. Drag a circle to move it.", "اضغط دائرة لعرض أدواتها. اضغط مطولاً للحذف. اسحب الدائرة لتحريكها.",
            "Drag the empty space to move around. Pinch or scroll to zoom.", "اسحب المساحة الفارغة للتنقل. قرّب بإصبعين أو بالعجلة للتكبير.",
            "Tap a room to view it in 360°.", "اضغط على غرفة لعرضها بـ 360°.",
            "Project file (.pano)", "ملف المشروع (.pano)",
            "Web page (.html)", "صفحة ويب (.html)",
            "Web page quality", "جودة صفحة الويب",
            "Max (original photos)", "أقصى (الصور الأصلية)",
            "High (4096 px)", "عالية (4096 بكسل)",
            "Light (2048 px, small file)", "خفيفة (2048 بكسل، ملف صغير)",
            "Preparing web page...", "جارٍ تجهيز صفحة الويب...",
            "Web page exported.", "تم تصدير صفحة الويب.",
            "Rooms", "الغرف",
            "Night", "ليل",
            "Edit room", "تعديل الغرفة",
            "New room", "غرفة جديدة",
            "Name", "الاسم",
            "Day photo", "صورة النهار",
            "Night photo (optional)", "صورة الليل (اختياري)",
            "Tap to pick", "اضغط للاختيار",
            "Pick a day photo first.", "اختر صورة النهار أولاً.",
            "Drag to move  ·  pinch or scroll to zoom", "اسحب للتحريك  ·  قرّب بإصبعين أو بالعجلة للتكبير",
            "Delete room", "حذف الغرفة",
            "Warning: this room has stairs.", "تنبيه: هذه الغرفة فيها درج.",
            "Its stairs to another floor will be removed too.", "وسيتم حذف الدرج المؤدي إلى طابق آخر أيضاً.",
            "Nothing to undo.", "لا يوجد ما يمكن التراجع عنه.",
            "Nothing to redo.", "لا يوجد ما يمكن إعادته.",
            "Undo", "تراجع",
            "Redo", "إعادة",
            "Click a circle to select it · right-click to delete · drag to move", "انقر دائرة لتحديدها · انقر بالزر الأيمن للحذف · اسحب للتحريك",
            "No photo", "بلا صورة",
        };

        bool arabic;
        static Dictionary<string, string> arExact;
        static List<KeyValuePair<System.Text.RegularExpressions.Regex, string>> arTemplates;
        readonly Dictionary<TMP_Text, string> liveTexts = new Dictionary<TMP_Text, string>();
        readonly List<TextMeshProUGUI> langLabels = new List<TextMeshProUGUI>();
        Sprite globeIcon;

        static void BuildArabic()
        {
            if (arExact != null) return;
            arExact = new Dictionary<string, string>();
            arTemplates = new List<KeyValuePair<System.Text.RegularExpressions.Regex, string>>();
            for (int i = 0; i + 1 < ArabicText.Length; i += 2)
            {
                string en = ArabicText[i];
                arExact[en] = ArabicText[i + 1];
                if (!en.Contains("{0}")) continue;
                string pattern = "^" + System.Text.RegularExpressions.Regex.Replace(
                    System.Text.RegularExpressions.Regex.Escape(en), @"\\\{\d}", "(.*?)") + "$";
                if (en.StartsWith("{0} ") && !en.Contains("{1}")) pattern = "^(\\d+)" + pattern.Substring("^(.*?)".Length);
                arTemplates.Add(new KeyValuePair<System.Text.RegularExpressions.Regex, string>(
                    new System.Text.RegularExpressions.Regex(pattern, System.Text.RegularExpressions.RegexOptions.Singleline), ArabicText[i + 1]));
            }
        }

        static bool Translatable(string en)
        {
            if (string.IsNullOrEmpty(en)) return false;
            BuildArabic();
            if (arExact.ContainsKey(en)) return true;
            foreach (var t in arTemplates) if (t.Key.IsMatch(en)) return true;
            return false;
        }

        string T(string en)
        {
            if (!arabic || string.IsNullOrEmpty(en)) return en;
            BuildArabic();
            string ar;
            if (arExact.TryGetValue(en, out ar)) return ar;
            foreach (var t in arTemplates)
            {
                var m = t.Key.Match(en);
                if (!m.Success) continue;
                string result = t.Value;
                for (int i = 1; i < m.Groups.Count; i++) result = result.Replace("{" + (i - 1) + "}", m.Groups[i].Value);
                return result;
            }
            return en;
        }

        string T(string en, params object[] args) { return string.Format(T(en), args); }

        void SetText(TMP_Text t, string en)
        {
            if (Translatable(en)) liveTexts[t] = en;
            else liveTexts.Remove(t);
            string shown = T(en);
            t.text = shown;
            bool rtl = HasArabic(shown);
            if (rtl && t.overflowMode == TextOverflowModes.Ellipsis) { t.overflowMode = TextOverflowModes.Overflow; arabicOverflow.Add(t); }
            else if (!rtl && arabicOverflow.Remove(t)) t.overflowMode = TextOverflowModes.Ellipsis;
            AlignForLanguage(t, rtl);
            if (liveTexts.Count > 1500) PruneLiveTexts();
        }

        readonly Dictionary<TMP_Text, HorizontalAlignmentOptions> rtlAligned = new Dictionary<TMP_Text, HorizontalAlignmentOptions>();
        readonly HashSet<TMP_Text> rtlBodyTexts = new HashSet<TMP_Text>();

        void AlignForLanguage(TMP_Text t, bool rtl)
        {
            HorizontalAlignmentOptions original;
            if (rtlAligned.TryGetValue(t, out original))
            {
                if (rtl) return;
                t.horizontalAlignment = original;
                rtlAligned.Remove(t);
                return;
            }
            if (!rtl) return;
            HorizontalAlignmentOptions h = t.horizontalAlignment;
            bool flip = h == HorizontalAlignmentOptions.Left || h == HorizontalAlignmentOptions.Justified ||
                        h == HorizontalAlignmentOptions.Flush || (h == HorizontalAlignmentOptions.Center && rtlBodyTexts.Contains(t));
            if (!flip) return;
            rtlAligned[t] = h;
            t.horizontalAlignment = HorizontalAlignmentOptions.Right;
        }

        readonly HashSet<TMP_Text> arabicOverflow = new HashSet<TMP_Text>();

        static bool HasArabic(string text)
        {
            if (text == null) return false;
            foreach (char c in text)
                if ((c >= '\u0600' && c <= '\u06FF') || (c >= '\uFB50' && c <= '\uFEFF')) return true;
            return false;
        }

        void PruneLiveTexts()
        {
            var dead = new List<TMP_Text>();
            foreach (var kv in liveTexts) if (kv.Key == null) dead.Add(kv.Key);
            foreach (TMP_Text t in dead) liveTexts.Remove(t);
            arabicOverflow.RemoveWhere(t => t == null);
            rtlBodyTexts.RemoveWhere(t => t == null);
            var deadAligned = new List<TMP_Text>();
            foreach (var kv in rtlAligned) if (kv.Key == null) deadAligned.Add(kv.Key);
            foreach (TMP_Text t in deadAligned) rtlAligned.Remove(t);
        }

        void SetLanguage(bool toArabic)
        {
            arabic = toArabic;
            PlayerPrefs.SetInt(PrefArabic, arabic ? 1 : 0);
            PruneLiveTexts();
            foreach (var kv in new List<KeyValuePair<TMP_Text, string>>(liveTexts)) SetText(kv.Key, kv.Value);
            foreach (TextMeshProUGUI l in langLabels) if (l != null) l.text = arabic ? "AR" : "EN";
            OrderModeIcons();
            if (project == null) RefreshProjectList();
            else
            {
                RefreshMenu();
                RefreshUI();
                if (layoutOpen) RebuildLayout();
            }
        }

        Button MakeLanguageButton(Transform parent)
        {
            var b = MakeIconButton(parent, globeIcon, 112f, () => SetLanguage(!arabic));
            b.GetComponent<Image>().color = SurfaceColor;
            var icon = (RectTransform)b.transform.Find("Icon");
            icon.sizeDelta = new Vector2(50, 50);
            icon.anchoredPosition = new Vector2(0, 13);
            var t = NewText(b.transform, arabic ? "AR" : "EN", 24, TextAlignmentOptions.Center, true);
            t.raycastTarget = false;
            t.textWrappingMode = TextWrappingModes.NoWrap;
            t.rectTransform.anchorMin = t.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
            t.rectTransform.sizeDelta = new Vector2(100, 30);
            t.rectTransform.anchoredPosition = new Vector2(0, -27);
            langLabels.Add(t);
            return b;
        }

        TextMeshProUGUI NewText(Transform parent, string text, float size, TextAlignmentOptions align, bool strong = false, bool plain = false)
        {
            var go = NewRect("Text", parent).gameObject;
            TextMeshProUGUI tmp;
            if (plain) tmp = go.AddComponent<TextMeshProUGUI>();
            else
            {
                var rtl = go.AddComponent<RTLTMPro.RTLTextMeshPro>();
                rtl.Farsi = false;
                rtl.PreserveNumbers = true;
                rtl.FixTags = true;
                tmp = rtl;
            }
            TMP_FontAsset font = strong ? strongFont : regularFont;
            if (font != null) tmp.font = font;
            if (strong && (font == null || strongFont == regularFont)) tmp.fontStyle = FontStyles.Bold;
            tmp.fontSize = size;
            tmp.alignment = align;
            tmp.color = TextColor;
            tmp.textWrappingMode = TextWrappingModes.Normal;
            tmp.overflowMode = TextOverflowModes.Ellipsis;
            SetText(tmp, text);
            return tmp;
        }

        Button MakePillButton(Transform parent, string label, Color color, float height, UnityAction onClick, float fontSize = 36f)
        {
            var rt = NewRect("Button " + label, parent);
            rt.sizeDelta = new Vector2(rt.sizeDelta.x, height);
            var img = rt.gameObject.AddComponent<Image>();
            Pill(img, height);
            img.color = color;
            var btn = rt.gameObject.AddComponent<Button>();
            btn.targetGraphic = img;
            if (onClick != null) btn.onClick.AddListener(onClick);
            if (color == AccentColor)
            {
                rt.gameObject.AddComponent<Mask>().showMaskGraphic = true;
                var shade = NewRect("Shade", rt).gameObject.AddComponent<RawImage>();
                var fit = shade.gameObject.AddComponent<AspectRatioFitter>();
                fit.aspectMode = AspectRatioFitter.AspectMode.EnvelopeParent;
                fit.aspectRatio = 1f;
                shade.texture = radialTexture;
                shade.color = Hex(0x1D4ED8);
                shade.raycastTarget = false;
            }
            var text = NewText(rt, label, fontSize, TextAlignmentOptions.Center, true);
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.raycastTarget = false;
            Stretch(text.rectTransform, 8f);
            return btn;
        }

        Button MakeIconButton(Transform parent, Sprite icon, float size, UnityAction onClick)
        {
            var rt = NewRect("Icon Button", parent);
            rt.sizeDelta = new Vector2(size, size);
            var img = rt.gameObject.AddComponent<Image>();
            img.sprite = circleSprite;
            img.color = SubtleColor;
            var btn = rt.gameObject.AddComponent<Button>();
            btn.targetGraphic = img;
            if (onClick != null) btn.onClick.AddListener(onClick);
            var iconRt = NewRect("Icon", rt);
            iconRt.anchorMin = iconRt.anchorMax = new Vector2(0.5f, 0.5f);
            iconRt.sizeDelta = new Vector2(size * 0.5f, size * 0.5f);
            var iconImg = iconRt.gameObject.AddComponent<Image>();
            iconImg.sprite = icon;
            iconImg.preserveAspect = true;
            iconImg.raycastTarget = false;
            return btn;
        }

        void Pill(Image img, float height)
        {
            img.sprite = circleSprite;
            img.type = Image.Type.Sliced;
            img.pixelsPerUnitMultiplier = CircleSpriteRadius * 2f / Mathf.Max(1f, height);
        }

        void Round(Image img, float radius)
        {
            img.sprite = roundedSprite;
            img.type = Image.Type.Sliced;
            img.pixelsPerUnitMultiplier = RoundedSpriteRadius / Mathf.Max(1f, radius);
        }

        void CreateArt()
        {
            circleSprite = MakeSprite(Rasterize(128, p => SdCircle(p, new Vector2(0.5f, 0.5f), 0.5f), false), 64f);

            float r = RoundedSpriteRadius / 128f;
            roundedSprite = MakeSprite(Rasterize(128, p => SdBox(p, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), r), false), RoundedSpriteRadius);

            doorIcon = MakeSprite(Rasterize(256, SdDoor, true), 0f);
            stairsIcon = MakeSprite(Rasterize(256, SdStairs, true), 0f);
            homeIcon = MakeSprite(Rasterize(128, SdHome, false), 0f);
            exportIcon = MakeSprite(Rasterize(128, SdExport, false), 0f);
            layoutIcon = MakeSprite(Rasterize(128, SdBubbles, false), 0f);
            eyeIcon = MakeSprite(Rasterize(128, SdEye, false), 0f);
            imageIcon = MakeSprite(Rasterize(128, SdImage, false), 0f);
            sizeIcon = MakeSprite(Rasterize(128, SdSize, false), 0f);
            bucketIcon = MakeSprite(Rasterize(128, SdBucket, false), 0f);
            connectIcon = MakeSprite(Rasterize(128, SdConnect, false), 0f);
            disconnectIcon = MakeSprite(Rasterize(128, SdDisconnect, false), 0f);
            binIcon = MakeSprite(Rasterize(128, SdBin, false), 0f);
            sunIcon = MakeSprite(Rasterize(128, SdSun, false), 0f);
            Vector2 mid = new Vector2(0.5f, 0.5f);
            vrIcon = MakeSprite(Rasterize(128, p => Mathf.Max(
                SdBox(p, mid, new Vector2(0.38f, 0.2f), 0.09f),
                -SdCircle(p, new Vector2(0.5f, 0.3f), 0.1f),
                -SdCircle(p, new Vector2(0.33f, 0.53f), 0.085f),
                -SdCircle(p, new Vector2(0.67f, 0.53f), 0.085f)), false), 0f);
            screenIcon = MakeSprite(Rasterize(128, p => Mathf.Abs(SdBox(p, mid, new Vector2(0.36f, 0.22f), 0.05f)) - 0.035f, false), 0f);
            globeIcon = MakeSprite(Rasterize(128, p => Mathf.Min(
                Mathf.Abs(SdCircle(p, mid, 0.34f)) - 0.035f,
                Mathf.Abs(new Vector2((p.x - 0.5f) / 0.45f, p.y - 0.5f).magnitude - 0.34f) * 0.45f - 0.03f,
                SdSegment(p, new Vector2(0.18f, 0.5f), new Vector2(0.82f, 0.5f), 0.03f),
                SdSegment(p, new Vector2(0.5f, 0.17f), new Vector2(0.5f, 0.83f), 0.03f)), false), 0f);
            undoIcon = MakeSprite(Rasterize(128, SdUndo, false), 0f);
            bookIcon = MakeSprite(Rasterize(128, SdBook, false), 0f);
            communityIcon = MakeSprite(Rasterize(128, SdCommunity, false), 0f);
            emailIcon = MakeSprite(Rasterize(128, SdEmail, false), 0f);
            discordIcon = MakeSprite(Rasterize(128, SdDiscord, false), 0f);
            instagramIcon = MakeSprite(Rasterize(128, SdInstagram, false), 0f);
            redoIcon = MakeSprite(Rasterize(128, q => SdUndo(new Vector2(1f - q.x, q.y)), false), 0f);
            ringSprite = MakeSprite(Rasterize(128, p => Mathf.Abs(SdCircle(p, mid, 0.42f)) - 0.07f, false), 0f);
            moonIcon = MakeSprite(Rasterize(128, p =>
                Mathf.Max(SdCircle(p, new Vector2(0.5f, 0.5f), 0.34f), -SdCircle(p, new Vector2(0.66f, 0.62f), 0.29f)), false), 0f);
            closeIcon = MakeSprite(Rasterize(128, p =>
                Mathf.Min(SdSegment(p, new Vector2(0.27f, 0.27f), new Vector2(0.73f, 0.73f), 0.05f),
                          SdSegment(p, new Vector2(0.27f, 0.73f), new Vector2(0.73f, 0.27f), 0.05f)), false), 0f);
            plusIcon = MakeSprite(Rasterize(128, p =>
                Mathf.Min(SdSegment(p, new Vector2(0.5f, 0.2f), new Vector2(0.5f, 0.8f), 0.06f),
                          SdSegment(p, new Vector2(0.2f, 0.5f), new Vector2(0.8f, 0.5f), 0.06f)), false), 0f);
            chevronIcon = MakeSprite(Rasterize(128, p =>
                Mathf.Min(SdSegment(p, new Vector2(0.60f, 0.24f), new Vector2(0.36f, 0.5f), 0.055f),
                          SdSegment(p, new Vector2(0.36f, 0.5f), new Vector2(0.60f, 0.76f), 0.055f)), false), 0f);
            penIcon = MakeSprite(Rasterize(128, SdPen, false), 0f);
            dotsIcon = MakeSprite(Rasterize(128, p =>
                Mathf.Min(SdCircle(p, new Vector2(0.22f, 0.5f), 0.085f),
                Mathf.Min(SdCircle(p, new Vector2(0.5f, 0.5f), 0.085f),
                          SdCircle(p, new Vector2(0.78f, 0.5f), 0.085f))), false), 0f);
            personIcon = MakeSprite(Rasterize(128, p =>
                Mathf.Min(SdCircle(p, new Vector2(0.5f, 0.69f), 0.17f),
                          SdBox(p, new Vector2(0.5f, 0.25f), new Vector2(0.32f, 0.16f), 0.13f)), false), 0f);
            creatorModeIcon = MakeSprite(Rasterize(128, SdPaperAndPen, false), 0f);
            menuIcon = MakeSprite(Rasterize(128, p =>
                Mathf.Min(SdSegment(p, new Vector2(0.24f, 0.31f), new Vector2(0.76f, 0.31f), 0.04f),
                Mathf.Min(SdSegment(p, new Vector2(0.24f, 0.5f), new Vector2(0.76f, 0.5f), 0.04f),
                          SdSegment(p, new Vector2(0.24f, 0.69f), new Vector2(0.76f, 0.69f), 0.04f))), false), 0f);

            radialTexture = new Texture2D(128, 128, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            var rpx = new Color[128 * 128];
            for (int y = 0; y < 128; y++)
                for (int x = 0; x < 128; x++)
                {
                    float dx = (x + 0.5f) / 64f - 1f, dy = (y + 0.5f) / 64f - 1f;
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    rpx[y * 128 + x] = new Color(1f, 1f, 1f, Mathf.SmoothStep(0f, 0.9f, Mathf.InverseLerp(0.25f, 1.05f, dist)));
                }
            radialTexture.SetPixels(rpx);
            radialTexture.Apply(false);

            gradientTexture = new Texture2D(4, 128, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            for (int y = 0; y < 128; y++)
            {
                float t = 1f - y / 127f;
                float a = t * t * (3f - 2f * t);
                for (int x = 0; x < 4; x++) gradientTexture.SetPixel(x, y, new Color(1, 1, 1, a));
            }
            gradientTexture.Apply();
        }

        static float SdDoor(Vector2 p)
        {
            float w = 0.032f;
            float frame = Mathf.Min(SdSegment(p, new Vector2(0.27f, 0.08f), new Vector2(0.27f, 0.90f), w),
                          Mathf.Min(SdSegment(p, new Vector2(0.27f, 0.90f), new Vector2(0.73f, 0.90f), w),
                                    SdSegment(p, new Vector2(0.73f, 0.90f), new Vector2(0.73f, 0.08f), w)));
            float leaf = SdPolygon(p, new[]
            {
                new Vector2(0.29f, 0.10f), new Vector2(0.60f, 0.03f),
                new Vector2(0.60f, 0.96f), new Vector2(0.29f, 0.88f),
            });
            float knob = SdCircle(p, new Vector2(0.53f, 0.49f), 0.028f);
            leaf = Mathf.Max(leaf, -knob);
            return Mathf.Min(frame, leaf);
        }

        static float SdSun(Vector2 p)
        {
            var c = new Vector2(0.5f, 0.5f);
            float d = SdCircle(p, c, 0.17f);
            for (int i = 0; i < 8; i++)
            {
                float a = i * Mathf.PI / 4f;
                var dir = new Vector2(Mathf.Cos(a), Mathf.Sin(a));
                d = Mathf.Min(d, SdSegment(p, c + dir * 0.27f, c + dir * 0.40f, 0.04f));
            }
            return d;
        }

        static float SdEye(Vector2 p)
        {
            float almond = Mathf.Max(SdCircle(p, new Vector2(0.5f, 0.20f), 0.46f), SdCircle(p, new Vector2(0.5f, 0.80f), 0.46f));
            return Mathf.Min(Mathf.Abs(almond) - 0.035f, SdCircle(p, new Vector2(0.5f, 0.5f), 0.11f));
        }

        static float SdImage(Vector2 p)
        {
            float frame = Mathf.Abs(SdBox(p, new Vector2(0.5f, 0.5f), new Vector2(0.36f, 0.30f), 0.06f)) - 0.035f;
            float hills = SdPolygon(p, new[] { new Vector2(0.20f, 0.28f), new Vector2(0.40f, 0.52f), new Vector2(0.52f, 0.38f),
                                               new Vector2(0.62f, 0.48f), new Vector2(0.80f, 0.28f) });
            return Mathf.Min(Mathf.Min(frame, hills), SdCircle(p, new Vector2(0.64f, 0.64f), 0.06f));
        }

        static float SdSize(Vector2 p)
        {
            float d = SdCircle(p, new Vector2(0.5f, 0.5f), 0.11f);
            for (int sx = -1; sx <= 1; sx += 2)
                for (int sy = -1; sy <= 1; sy += 2)
                {
                    var tip = new Vector2(0.5f + sx * 0.34f, 0.5f + sy * 0.34f);
                    var from = new Vector2(0.5f + sx * 0.18f, 0.5f + sy * 0.18f);
                    d = Mathf.Min(d, SdSegment(p, from, tip, 0.035f));
                    d = Mathf.Min(d, SdSegment(p, tip, new Vector2(tip.x - sx * 0.15f, tip.y), 0.035f));
                    d = Mathf.Min(d, SdSegment(p, tip, new Vector2(tip.x, tip.y - sy * 0.15f), 0.035f));
                }
            return d;
        }

        static Vector2 Rotate(Vector2 p, Vector2 c, float degrees)
        {
            float a = degrees * Mathf.Deg2Rad, x = p.x - c.x, y = p.y - c.y;
            return new Vector2(c.x + x * Mathf.Cos(a) - y * Mathf.Sin(a), c.y + x * Mathf.Sin(a) + y * Mathf.Cos(a));
        }

        static float SdBucket(Vector2 p)
        {
            Vector2 q = Rotate(p, new Vector2(0.42f, 0.52f), 35f);
            float body = SdPolygon(q, new[] { new Vector2(0.20f, 0.70f), new Vector2(0.64f, 0.70f), new Vector2(0.58f, 0.26f), new Vector2(0.26f, 0.26f) });
            float rim = SdSegment(q, new Vector2(0.16f, 0.72f), new Vector2(0.68f, 0.72f), 0.035f);
            float drop = Mathf.Min(SdCircle(p, new Vector2(0.80f, 0.24f), 0.075f),
                SdPolygon(p, new[] { new Vector2(0.735f, 0.27f), new Vector2(0.865f, 0.27f), new Vector2(0.80f, 0.42f) }));
            return Mathf.Min(Mathf.Min(body, rim), drop);
        }

        static float SdConnect(Vector2 p)
        {
            float d = SdSegment(p, new Vector2(0.12f, 0.34f), new Vector2(0.88f, 0.34f), 0.04f);
            d = Mathf.Min(d, SdSegment(p, new Vector2(0.5f, 0.52f), new Vector2(0.5f, 0.84f), 0.04f));
            return Mathf.Min(d, SdSegment(p, new Vector2(0.34f, 0.68f), new Vector2(0.66f, 0.68f), 0.04f));
        }

        static float SdDisconnect(Vector2 p)
        {
            float d = SdSegment(p, new Vector2(0.10f, 0.5f), new Vector2(0.36f, 0.5f), 0.04f);
            d = Mathf.Min(d, SdSegment(p, new Vector2(0.64f, 0.5f), new Vector2(0.90f, 0.5f), 0.04f));
            d = Mathf.Min(d, SdSegment(p, new Vector2(0.38f, 0.34f), new Vector2(0.38f, 0.66f), 0.04f));
            return Mathf.Min(d, SdSegment(p, new Vector2(0.62f, 0.34f), new Vector2(0.62f, 0.66f), 0.04f));
        }

        static float SdBin(Vector2 p)
        {
            float lid = SdSegment(p, new Vector2(0.22f, 0.72f), new Vector2(0.78f, 0.72f), 0.04f);
            float handle = Mathf.Max(Mathf.Abs(SdBox(p, new Vector2(0.5f, 0.79f), new Vector2(0.10f, 0.05f), 0.02f)) - 0.03f, 0.72f - p.y);
            float body = SdPolygon(p, new[] { new Vector2(0.29f, 0.64f), new Vector2(0.71f, 0.64f), new Vector2(0.66f, 0.16f), new Vector2(0.34f, 0.16f) });
            float slots = Mathf.Min(SdBox(p, new Vector2(0.43f, 0.40f), new Vector2(0.025f, 0.16f), 0.02f),
                                    SdBox(p, new Vector2(0.57f, 0.40f), new Vector2(0.025f, 0.16f), 0.02f));
            return Mathf.Min(Mathf.Min(lid, handle), Mathf.Max(body, -slots));
        }

        static float SdBubbles(Vector2 p)
        {
            Vector2 big = new Vector2(0.68f, 0.36f), mid = new Vector2(0.24f, 0.46f), small = new Vector2(0.44f, 0.80f);
            float d = Mathf.Min(SdCircle(p, big, 0.21f), SdCircle(p, mid, 0.14f));
            d = Mathf.Min(d, SdCircle(p, small, 0.09f));
            d = Mathf.Min(d, SdSegment(p, big, mid, 0.035f));
            return Mathf.Min(d, SdSegment(p, mid, small, 0.035f));
        }

        static float SdHome(Vector2 p)
        {
            float roof = SdPolygon(p, new[] { new Vector2(0.08f, 0.50f), new Vector2(0.50f, 0.90f), new Vector2(0.92f, 0.50f) }) - 0.02f;
            float body = SdBox(p, new Vector2(0.5f, 0.32f), new Vector2(0.29f, 0.22f), 0.04f);
            float door = SdBox(p, new Vector2(0.5f, 0.19f), new Vector2(0.08f, 0.13f), 0.02f);
            return Mathf.Max(Mathf.Min(roof, body), -door);
        }

        static float SdExport(Vector2 p)
        {
            const float w = 0.05f;
            float tray = Mathf.Min(SdSegment(p, new Vector2(0.20f, 0.52f), new Vector2(0.20f, 0.14f), w),
                         Mathf.Min(SdSegment(p, new Vector2(0.20f, 0.14f), new Vector2(0.80f, 0.14f), w),
                                   SdSegment(p, new Vector2(0.80f, 0.14f), new Vector2(0.80f, 0.52f), w)));
            float shaft = SdSegment(p, new Vector2(0.5f, 0.36f), new Vector2(0.5f, 0.86f), w);
            float head = Mathf.Min(SdSegment(p, new Vector2(0.31f, 0.68f), new Vector2(0.5f, 0.87f), w),
                                   SdSegment(p, new Vector2(0.5f, 0.87f), new Vector2(0.69f, 0.68f), w));
            return Mathf.Min(tray, Mathf.Min(shaft, head));
        }

        static float SdStairs(Vector2 p)
        {
            float steps = SdPolygon(p, new[]
            {
                new Vector2(0.10f, 0.10f), new Vector2(0.90f, 0.10f), new Vector2(0.90f, 0.72f),
                new Vector2(0.70f, 0.72f), new Vector2(0.70f, 0.56f),
                new Vector2(0.50f, 0.56f), new Vector2(0.50f, 0.40f),
                new Vector2(0.30f, 0.40f), new Vector2(0.30f, 0.24f),
                new Vector2(0.10f, 0.24f),
            });
            float rail = Mathf.Min(SdSegment(p, new Vector2(0.20f, 0.50f), new Vector2(0.80f, 0.92f), 0.028f),
                         Mathf.Min(SdSegment(p, new Vector2(0.20f, 0.50f), new Vector2(0.20f, 0.24f), 0.022f),
                                   SdSegment(p, new Vector2(0.80f, 0.92f), new Vector2(0.80f, 0.72f), 0.022f)));
            return Mathf.Min(steps, rail);
        }

        static float SdPen(Vector2 p)
        {
            Vector2 a = new Vector2(0.34f, 0.34f), b = new Vector2(0.76f, 0.76f);
            float body = SdSegment(p, a, b, 0.085f);
            float tip = SdPolygon(p, new[] { new Vector2(0.18f, 0.18f), new Vector2(0.37f, 0.25f), new Vector2(0.25f, 0.37f) });
            float notch = SdSegment(p, new Vector2(0.58f, 0.72f), new Vector2(0.72f, 0.58f), 0.016f);
            return Mathf.Max(Mathf.Min(body, tip), -notch);
        }

        static float SdPaperAndPen(Vector2 p)
        {
            float paper = Mathf.Abs(SdBox(p, new Vector2(0.40f, 0.5f), new Vector2(0.24f, 0.33f), 0.05f)) - 0.035f;
            float lines = Mathf.Min(SdSegment(p, new Vector2(0.28f, 0.64f), new Vector2(0.52f, 0.64f), 0.026f),
                          Mathf.Min(SdSegment(p, new Vector2(0.28f, 0.52f), new Vector2(0.48f, 0.52f), 0.026f),
                                    SdSegment(p, new Vector2(0.28f, 0.40f), new Vector2(0.40f, 0.40f), 0.026f)));
            float pen = Mathf.Min(SdSegment(p, new Vector2(0.62f, 0.34f), new Vector2(0.86f, 0.70f), 0.055f),
                                  SdPolygon(p, new[] { new Vector2(0.53f, 0.20f), new Vector2(0.66f, 0.27f), new Vector2(0.56f, 0.34f) }));
            float drawing = Mathf.Min(paper, lines);
            drawing = Mathf.Max(drawing, -(pen - 0.045f));
            return Mathf.Min(drawing, pen);
        }

        static float SdCircle(Vector2 p, Vector2 c, float r) { return (p - c).magnitude - r; }

        static float SdSegment(Vector2 p, Vector2 a, Vector2 b, float r)
        {
            Vector2 pa = p - a, ba = b - a;
            float h = Mathf.Clamp01(Vector2.Dot(pa, ba) / Vector2.Dot(ba, ba));
            return (pa - ba * h).magnitude - r;
        }

        static float SdBox(Vector2 p, Vector2 c, Vector2 half, float r)
        {
            Vector2 q = new Vector2(Mathf.Abs(p.x - c.x), Mathf.Abs(p.y - c.y)) - half + new Vector2(r, r);
            Vector2 outside = new Vector2(Mathf.Max(q.x, 0f), Mathf.Max(q.y, 0f));
            return outside.magnitude + Mathf.Min(Mathf.Max(q.x, q.y), 0f) - r;
        }

        static float SdBook(Vector2 p)
        {
            bool right = p.x > 0.5f;
            Vector2 q = right ? new Vector2(1f - p.x, p.y) : p;
            float page = SdPolygon(q, new[] { new Vector2(0.1f, 0.3f), new Vector2(0.47f, 0.24f), new Vector2(0.47f, 0.7f), new Vector2(0.1f, 0.76f) });
            float lines = 1f;
            for (int i = 0; i < 3; i++)
            {
                float y = 0.6f - i * 0.1f;
                lines = Mathf.Min(lines, SdSegment(q, new Vector2(0.17f, y), new Vector2(0.4f, y - 0.037f), 0.017f));
            }
            return Mathf.Max(page, -lines);
        }

        static float SdEmail(Vector2 p)
        {
            float box = SdBox(p, new Vector2(0.5f, 0.5f), new Vector2(0.36f, 0.25f), 0.05f);
            float v = Mathf.Min(SdSegment(p, new Vector2(0.17f, 0.72f), new Vector2(0.5f, 0.47f), 0.04f),
                                SdSegment(p, new Vector2(0.5f, 0.47f), new Vector2(0.83f, 0.72f), 0.04f));
            return Mathf.Max(box, -v);
        }

        static float SdDiscord(Vector2 p)
        {
            float body = SdBox(p, new Vector2(0.5f, 0.52f), new Vector2(0.3f, 0.2f), 0.14f);
            body = Mathf.Min(body, SdCircle(p, new Vector2(0.27f, 0.38f), 0.1f));
            body = Mathf.Min(body, SdCircle(p, new Vector2(0.73f, 0.38f), 0.1f));
            float eyes = Mathf.Min(SdCircle(p, new Vector2(0.39f, 0.5f), 0.065f), SdCircle(p, new Vector2(0.61f, 0.5f), 0.065f));
            return Mathf.Max(body, -eyes);
        }

        static float SdInstagram(Vector2 p)
        {
            float frame = Mathf.Abs(SdBox(p, new Vector2(0.5f, 0.5f), new Vector2(0.32f, 0.32f), 0.1f)) - 0.045f;
            float lens = Mathf.Abs(SdCircle(p, new Vector2(0.5f, 0.5f), 0.13f)) - 0.045f;
            float dot = SdCircle(p, new Vector2(0.7f, 0.7f), 0.04f);
            return Mathf.Min(frame, Mathf.Min(lens, dot));
        }

        static float SdCommunity(Vector2 p)
        {
            Vector2[] at = { new Vector2(0.5f, 0.71f), new Vector2(0.2f, 0.24f), new Vector2(0.8f, 0.24f) };
            float d = 1f;
            foreach (Vector2 c in at)
            {
                d = Mathf.Min(d, SdCircle(p, c + new Vector2(0f, 0.055f), 0.072f));
                Vector2 body = c - new Vector2(0f, 0.13f);
                d = Mathf.Min(d, Mathf.Max(SdCircle(p, body, 0.1f), body.y - p.y));
            }
            for (int i = 0; i < 3; i++)
            {
                Vector2 a = at[i] - new Vector2(0f, 0.02f), b = at[(i + 1) % 3] - new Vector2(0f, 0.02f);
                Vector2 dir = (b - a).normalized;
                d = Mathf.Min(d, SdSegment(p, a + dir * 0.19f, b - dir * 0.19f, 0.022f));
            }
            return d;
        }

        static float SdUndo(Vector2 p)
        {
            Vector2 d = p - new Vector2(0.53f, 0.4f);
            float arc = Mathf.Max(Mathf.Abs(d.magnitude - 0.26f) - 0.05f, -d.y);
            float head = SdPolygon(p, new[] { new Vector2(0.12f, 0.46f), new Vector2(0.42f, 0.46f), new Vector2(0.27f, 0.25f) });
            return Mathf.Min(arc, head);
        }

        static float SdPolygon(Vector2 p, Vector2[] v)
        {
            float d = Vector2.Dot(p - v[0], p - v[0]);
            float s = 1f;
            for (int i = 0, j = v.Length - 1; i < v.Length; j = i, i++)
            {
                Vector2 e = v[j] - v[i];
                Vector2 w = p - v[i];
                Vector2 b = w - e * Mathf.Clamp01(Vector2.Dot(w, e) / Vector2.Dot(e, e));
                d = Mathf.Min(d, Vector2.Dot(b, b));
                bool c1 = p.y >= v[i].y, c2 = p.y < v[j].y, c3 = e.x * w.y > e.y * w.x;
                if ((c1 && c2 && c3) || (!c1 && !c2 && !c3)) s = -s;
            }
            return s * Mathf.Sqrt(d);
        }

        static Texture2D Rasterize(int size, Func<Vector2, float> sdf, bool shadow)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, true) { wrapMode = TextureWrapMode.Clamp };
            var px = new Color[size * size];
            float pixel = 1f / size;
            Vector2 shadowOffset = new Vector2(0.012f, -0.018f);
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    var p = new Vector2((x + 0.5f) / size, (y + 0.5f) / size);
                    float a = Mathf.Clamp01(0.5f - sdf(p) / pixel);
                    float s = 0f;
                    if (shadow)
                    {
                        float d = sdf(p - shadowOffset);
                        s = Mathf.Clamp01(1f - Mathf.Max(d, 0f) / 0.05f) * 0.55f;
                    }
                    float outA = a + s * (1f - a);
                    float c = outA > 0f ? a / outA : 1f;
                    px[y * size + x] = new Color(c, c, c, outA);
                }
            }
            tex.SetPixels(px);
            tex.Apply(true);
            return tex;
        }

        static Sprite MakeSprite(Texture2D tex, float border)
        {
            return Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f), 100f, 0,
                SpriteMeshType.FullRect, new Vector4(border, border, border, border));
        }

        const float BubbleBase = 110f;
        const float StairsBubble = 70f;
        const float GridTile = 256f;
        static readonly Color LayoutBackColor = Hex(0x1A2332);
        static readonly string[] BubbleColors =
            { "3B82F6", "0EA5E9", "14B8A6", "22C55E", "F59E0B", "F97316", "EF4444", "EC4899", "8B5CF6", "64748B" };
        static readonly float[] BubbleSizes = { 0.7f, 1f, 1.35f, 1.75f };
        static readonly string[] BubbleSizeNames = { "Small", "Medium", "Large", "XL" };

        class Bubble
        {
            public Room room;
            public DoorData stairs;
            public Room owner;
            public Room stairsTarget;
            public RectTransform rect;
            public float radius;
        }

        GameObject layoutRoot;
        Image layoutBackground;
        RawImage layoutGrid;
        Texture2D layoutGridTexture;
        RectTransform layoutWorld, layoutLines, layoutNodes;
        RectTransform layoutFloorContent;
        RectTransform layoutBottom;
        TextMeshProUGUI layoutHint;
        GameObject layoutAddButton, layoutAddStairsButton, layoutCancelConnect;
        RectTransform layoutArrow;
        bool layoutPanAnimating;
        Vector2 layoutPanTarget;
        readonly List<Bubble> bubbles = new List<Bubble>();
        bool layoutOpen;
        bool hideLayoutWhenBlack;
        string layoutFloorId;
        float layoutZoom = 1f;
        Vector2 layoutPan;
        Room layoutConnectFrom;
        string layoutLinkMode;
        Room layoutSelected
        {
            get { return layoutPicked.Count == 1 ? layoutPicked[0] : null; }
            set { layoutPicked.Clear(); if (value != null) layoutPicked.Add(value); }
        }
        bool layoutDeleteMode;
        readonly HashSet<Room> deleteRooms = new HashSet<Room>();
        readonly HashSet<string> deleteFloors = new HashSet<string>();
        readonly List<RectTransform> bobbing = new List<RectTransform>();
        readonly Dictionary<GameObject, string> chipFloors = new Dictionary<GameObject, string>();
        RectTransform layoutActionBar;
        GameObject layoutButtonsRow;
        float layoutPressTime;
        bool layoutLongPressed;
        string layoutPressFloor;
        const float LongPressSeconds = 0.5f;

        bool layoutPressing, layoutMoved;
        Vector2 layoutPressPos, layoutLastPos;
        Bubble layoutPressBubble;
        float layoutPinchDist;

        void BuildLayoutUI()
        {
            var root = NewRect("Layout", canvasRoot);
            Stretch(root);
            layoutBackground = root.gameObject.AddComponent<Image>();
            layoutBackground.color = LayoutBackColor;
            layoutRoot = root.gameObject;

            layoutGridTexture = new Texture2D(128, 128, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Bilinear };
            var px = new Color[128 * 128];
            for (int y = 0; y < 128; y++)
                for (int x = 0; x < 128; x++)
                {
                    float a = 0f;
                    if (x % 32 == 0 || y % 32 == 0) a = 0.05f;
                    if (x == 0 || y == 0) a = 0.10f;
                    px[y * 128 + x] = new Color(1f, 1f, 1f, a);
                }
            layoutGridTexture.SetPixels(px);
            layoutGridTexture.Apply(false);
            layoutGrid = NewRect("Grid", root).gameObject.AddComponent<RawImage>();
            Stretch(layoutGrid.rectTransform);
            layoutGrid.texture = layoutGridTexture;
            layoutGrid.raycastTarget = false;

            layoutWorld = NewRect("World", root);
            layoutWorld.anchorMin = layoutWorld.anchorMax = new Vector2(0.5f, 0.5f);
            layoutWorld.sizeDelta = Vector2.zero;
            layoutLines = NewRect("Lines", layoutWorld);
            layoutLines.anchorMin = layoutLines.anchorMax = new Vector2(0.5f, 0.5f);
            layoutNodes = NewRect("Circles", layoutWorld);
            layoutNodes.anchorMin = layoutNodes.anchorMax = new Vector2(0.5f, 0.5f);

            var arrow = MakeIconButton(root, chevronIcon, 100f, () =>
            {
                Vector2 c = BubblesCenter();
                layoutPanTarget = -c * layoutZoom;
                layoutPanAnimating = true;
            });
            arrow.GetComponent<Image>().color = SurfaceColor;
            layoutArrow = (RectTransform)arrow.transform;
            layoutArrow.anchorMin = layoutArrow.anchorMax = new Vector2(0.5f, 0.5f);
            layoutArrow.gameObject.SetActive(false);

            var safe = NewSafeArea("Layout Safe Area", root);

            var back = MakeIconButton(safe, chevronIcon, 112f, RequestCloseLayout);
            back.GetComponent<Image>().color = SurfaceColor;
            var backRt = (RectTransform)back.transform;
            backRt.anchorMin = backRt.anchorMax = backRt.pivot = new Vector2(0, 1);
            backRt.anchoredPosition = new Vector2(30, -30);

            var layoutBook = MakeIconButton(safe, bookIcon, 112f, () => ShowLayoutTutorial(true));
            layoutBook.GetComponent<Image>().color = SurfaceColor;
            var lbRt = (RectTransform)layoutBook.transform;
            lbRt.anchorMin = lbRt.anchorMax = lbRt.pivot = new Vector2(1, 1);
            lbRt.anchoredPosition = new Vector2(-30, -30);

            var layoutLang = (RectTransform)MakeLanguageButton(safe).transform;
            layoutLang.anchorMin = layoutLang.anchorMax = layoutLang.pivot = new Vector2(1, 1);
            layoutLang.anchoredPosition = new Vector2(-30 - 112 - 20, -30);

            var title = NewText(safe, "Layout", 44, TextAlignmentOptions.Center, true);
            title.raycastTarget = false;
            var trt = title.rectTransform;
            trt.anchorMin = new Vector2(0, 1);
            trt.anchorMax = new Vector2(1, 1);
            trt.offsetMin = new Vector2(170, -142);
            trt.offsetMax = new Vector2(-300, -30);

            for (int i = 0; i < 2; i++)
            {
                bool redo = i == 1;
                var ub = MakeIconButton(safe, redo ? redoIcon : undoIcon, 96f, () => UndoRedo(redo));
                ub.GetComponent<Image>().color = SurfaceColor;
                var urt = (RectTransform)ub.transform;
                urt.anchorMin = urt.anchorMax = urt.pivot = new Vector2(0, 1);
                urt.anchoredPosition = new Vector2(162 + i * 116, -38);
                var g = ub.gameObject.AddComponent<CanvasGroup>();
                if (redo) redoGroup = g; else undoGroup = g;
                shortcutTags[ub.gameObject] = redo ? "Ctrl+Shift+Z" : "Ctrl+Z";
            }

            var floorView = NewRect("Floors", safe);
            floorView.anchorMin = new Vector2(0, 1);
            floorView.anchorMax = new Vector2(1, 1);
            floorView.offsetMin = new Vector2(30, -310);
            floorView.offsetMax = new Vector2(-30, -160);
            floorView.gameObject.AddComponent<Image>().color = new Color(0, 0, 0, 0);
            floorView.gameObject.AddComponent<RectMask2D>();
            layoutFloorContent = NewRect("Content", floorView);
            layoutFloorContent.anchorMin = new Vector2(0.5f, 0);
            layoutFloorContent.anchorMax = new Vector2(0.5f, 1);
            layoutFloorContent.pivot = new Vector2(0.5f, 0.5f);
            layoutFloorContent.sizeDelta = Vector2.zero;
            var fh = layoutFloorContent.gameObject.AddComponent<HorizontalLayoutGroup>();
            fh.spacing = 16;
            fh.padding = new RectOffset(8, 8, 12, 56);
            fh.childAlignment = TextAnchor.UpperCenter;
            fh.childControlWidth = true;
            fh.childControlHeight = true;
            fh.childForceExpandWidth = false;
            fh.childForceExpandHeight = true;
            layoutFloorContent.gameObject.AddComponent<ContentSizeFitter>().horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
            var fs = floorView.gameObject.AddComponent<ScrollRect>();
            fs.viewport = floorView;
            fs.content = layoutFloorContent;
            fs.vertical = false;
            fs.movementType = ScrollRect.MovementType.Clamped;

            layoutBottom = NewRect("Bottom", safe);
            layoutBottom.anchorMin = layoutBottom.anchorMax = layoutBottom.pivot = new Vector2(0.5f, 0);
            layoutBottom.anchoredPosition = new Vector2(0, 30);
            var bImg = layoutBottom.gameObject.AddComponent<Image>();
            Round(bImg, 44f);
            bImg.color = SurfaceColor;
            layoutHint = NewText(layoutBottom, "", 30, TextAlignmentOptions.Center);
            rtlBodyTexts.Add(layoutHint);
            layoutHint.color = MutedTextColor;
            layoutHint.raycastTarget = false;
            var hrt = layoutHint.rectTransform;
            hrt.anchorMin = new Vector2(0, 1);
            hrt.anchorMax = new Vector2(1, 1);
            hrt.offsetMin = new Vector2(36, -110);
            hrt.offsetMax = new Vector2(-36, -16);

            var row = NewRect("Buttons", layoutBottom);
            row.anchorMin = new Vector2(0, 0);
            row.anchorMax = new Vector2(1, 0);
            row.pivot = new Vector2(0.5f, 0);
            row.offsetMin = new Vector2(30, 28);
            row.offsetMax = new Vector2(-30, 132);
            var rh = row.gameObject.AddComponent<HorizontalLayoutGroup>();
            rh.spacing = 20;
            rh.childControlWidth = true;
            rh.childControlHeight = true;
            rh.childForceExpandWidth = true;
            rh.childForceExpandHeight = true;
            layoutAddButton = MakePillButton(row, "+  Add room", AccentColor, 104f, OnLayoutAddRoom).gameObject;
            layoutAddStairsButton = MakePillButton(row, "+  Add stairs", NeutralColor, 104f, OnLayoutAddStairs).gameObject;
            layoutCancelConnect = MakePillButton(row, "Cancel", NeutralColor, 104f, CancelLayoutMode).gameObject;
            shortcutTags[layoutAddButton] = "Shift+A";
            shortcutTags[layoutAddStairsButton] = "Shift+S";
            shortcutTags[layoutCancelConnect] = "Esc";
            layoutButtonsRow = row.gameObject;

            layoutActionBar = NewRect("Actions", layoutBottom);
            Stretch(layoutActionBar);
            layoutActionBar.offsetMin = new Vector2(12, 14);
            layoutActionBar.offsetMax = new Vector2(-12, -10);
            var ah = layoutActionBar.gameObject.AddComponent<HorizontalLayoutGroup>();
            ah.childControlWidth = true;
            ah.childControlHeight = true;
            ah.childForceExpandWidth = true;
            ah.childForceExpandHeight = true;
            MakeBarAction(layoutActionBar, eyeIcon, "View", NeutralColor, ActView);
            MakeBarAction(layoutActionBar, imageIcon, "Image", NeutralColor, ActImage);
            MakeBarAction(layoutActionBar, penIcon, "Rename", NeutralColor, ActRename);
            MakeBarAction(layoutActionBar, sizeIcon, "Size", NeutralColor, ActSize);
            MakeBarAction(layoutActionBar, bucketIcon, "Color", NeutralColor, ActColor);
            MakeBarAction(layoutActionBar, connectIcon, "Connect", NeutralColor, ActConnect);
            MakeBarAction(layoutActionBar, disconnectIcon, "Disconnect", NeutralColor, ActDisconnect);
            MakeBarAction(layoutActionBar, binIcon, "Delete", DangerColor, ActDelete);
            MakeBarAction(layoutActionBar, closeIcon, "Cancel", NeutralColor, ActCancel);
            foreach (var kv in new[] { new[] { "View", "V" }, new[] { "Rename", "F2" }, new[] { "Delete", "Del" }, new[] { "Cancel", "Esc" }, new[] { "Connect", "Select 2nd room + C" }, new[] { "Disconnect", "Select 2nd room + D" } })
            {
                Transform item = layoutActionBar.Find("Action " + kv[0]);
                if (item != null) shortcutTags[item.gameObject] = kv[1];
            }
            layoutActionBar.gameObject.SetActive(false);

            layoutRoot.SetActive(false);
        }

        void OpenLayout()
        {
            if (vrMode) return;
            if (project == null || mode != Mode.Viewing || transitioning || busy || layoutOpen) return;
            SetMenuOpen(false);
            layoutFloorId = currentRoom != null ? currentRoom.data.floorId : project.floors[0].id;
            ResetLayoutModes();
            StartCoroutine(FadeSwap(() =>
            {
                layoutOpen = true;
                layoutRoot.SetActive(true);
                hintBox.SetActive(false);
                layoutZoom = 1f;
                RebuildLayout();
                CenterLayoutOn(currentRoom);
                ShowLayoutTutorial();
            }));
        }

        IEnumerator FadeSwap(Action swap)
        {
            transitioning = true;
            fade.raycastTarget = true;
            yield return Fade(0f, 1f, 0.2f);
            swap();
            yield return Fade(1f, 0f, 0.2f);
            fade.raycastTarget = false;
            transitioning = false;
        }

        void RequestCloseLayout()
        {
            if (!layoutOpen || transitioning) return;
            if (!CanLeaveLayout()) return;
            CloseLayoutTo(null);
        }

        bool CanLeaveLayout()
        {
            if (!CanEdit) return true;
            var missing = rooms.FindAll(r => !HasPhoto(r));
            if (missing.Count == 0) return true;
            var names = new List<string>();
            foreach (Room r in missing) names.Add(r.data.name);
            RectTransform box = BeginDialog("Add 360 photos first", 900, 560);
            AddMessage(box, "These rooms need a 360° photo: <b>" + string.Join(", ", names.ToArray()) +
                "</b>. Tap a room to add its photo, or delete it.");
            AddButtonRow(box, new SheetAction("OK", AccentColor, CloseDialog));
            EndDialog();
            return false;
        }

        void CloseLayoutTo(Room target)
        {
            ResetLayoutModes();
            if (target == null)
                target = currentRoom != null && rooms.Contains(currentRoom) && HasPhoto(currentRoom) ? currentRoom : FirstRoomWithPhoto();
            if (target != null && target != currentRoom)
            {
                hideLayoutWhenBlack = true;
                StartCoroutine(EnterRoom(target, null, null));
            }
            else StartCoroutine(FadeSwap(() =>
            {
                HideLayoutNow();
                RebuildMarkers();
                RefreshMenu();
                if (currentRoom != null) StartNextDoorPlacement(); else RefreshUI();
            }));
        }

        void HideLayoutNow()
        {
            layoutOpen = false;
            layoutPressing = false;
            layoutRoot.SetActive(false);
        }

        static Color ParseHex(string hex, Color fallback)
        {
            Color c;
            if (!string.IsNullOrEmpty(hex) && ColorUtility.TryParseHtmlString("#" + hex, out c)) return c;
            return fallback;
        }

        static float RoomRadius(Room r) { return BubbleBase * (r.data.size > 0f ? r.data.size : 1f); }
        static Vector2 RoomPos(Room r) { return new Vector2(r.data.bx, r.data.by); }

        List<Bubble> StairsLinks(string floorId)
        {
            var list = new List<Bubble>();
            foreach (Room r in rooms)
            {
                if (r.data.floorId != floorId) continue;
                foreach (DoorData d in r.data.doors)
                {
                    if (!d.IsStairs) continue;
                    Room t = FindRoom(d.targetRoomId);
                    if (t == null || t.data.floorId == floorId) continue;
                    list.Add(new Bubble { stairs = d, owner = r, stairsTarget = t, radius = StairsBubble });
                }
            }
            return list;
        }

        void EnsureLaidOut(string floorId)
        {
            var floorRooms = rooms.FindAll(r => r.data.floorId == floorId);
            var occupied = new List<Vector2>();
            foreach (Room r in floorRooms) if (r.data.laidOut) occupied.Add(RoomPos(r));

            int guard = 0;
            while (floorRooms.Exists(r => !r.data.laidOut) && guard++ < 1000)
            {
                bool placed = false;
                foreach (Room r in floorRooms)
                {
                    if (r.data.laidOut) continue;
                    Room nb = floorRooms.Find(o => o.data.laidOut && Connected(o, r));
                    if (nb == null) continue;
                    PlaceRoom(r, FreeSpot(occupied, RoomPos(nb), 300f), occupied);
                    placed = true;
                }
                if (placed) continue;
                Room first = floorRooms.Find(r => !r.data.laidOut);
                Vector2 around = occupied.Count > 0 ? occupied[0] : Vector2.zero;
                PlaceRoom(first, FreeSpot(occupied, around, occupied.Count > 0 ? 300f : 0f), occupied);
            }

            foreach (Bubble s in StairsLinks(floorId))
            {
                if (s.stairs.laidOut) { occupied.Add(new Vector2(s.stairs.bx, s.stairs.by)); continue; }
                Vector2 p = FreeSpot(occupied, RoomPos(s.owner), RoomRadius(s.owner) + 150f);
                s.stairs.bx = p.x;
                s.stairs.by = p.y;
                s.stairs.laidOut = true;
                occupied.Add(p);
            }
        }

        static void PlaceRoom(Room r, Vector2 p, List<Vector2> occupied)
        {
            r.data.bx = p.x;
            r.data.by = p.y;
            r.data.laidOut = true;
            occupied.Add(p);
        }

        static Vector2 FreeSpot(List<Vector2> occupied, Vector2 around, float startRadius)
        {
            const float minGap = 250f;
            for (int ring = 0; ring < 40; ring++)
            {
                float rad = startRadius + ring * 220f;
                int steps = rad < 1f ? 1 : 12;
                for (int i = 0; i < steps; i++)
                {
                    float ang = (i * 30f - 20f) * Mathf.Deg2Rad;
                    Vector2 p = around + new Vector2(Mathf.Cos(ang), Mathf.Sin(ang)) * rad;
                    if (!occupied.Exists(o => Vector2.Distance(o, p) < minGap)) return p;
                }
            }
            return around + new Vector2(UnityEngine.Random.Range(-400f, 400f), UnityEngine.Random.Range(-400f, 400f));
        }

        void RebuildLayout()
        {
            if (!layoutOpen || project == null) return;
            if (!project.floors.Exists(f => f.id == layoutFloorId)) layoutFloorId = project.floors[0].id;
            if (layoutConnectFrom != null && !rooms.Contains(layoutConnectFrom)) { layoutConnectFrom = null; layoutLinkMode = null; }
            layoutPicked.RemoveAll(r => !rooms.Contains(r) || r.data.floorId != layoutFloorId);
            deleteRooms.RemoveWhere(r => !rooms.Contains(r));
            deleteFloors.RemoveWhere(id => !project.floors.Exists(f => f.id == id));
            layoutDeleteMode = deleteRooms.Count + deleteFloors.Count > 0;
            EnsureLaidOut(layoutFloorId);

            for (int i = layoutNodes.childCount - 1; i >= 0; i--) Destroy(layoutNodes.GetChild(i).gameObject);
            bubbles.Clear();
            bobbing.Clear();

            foreach (Room r in rooms)
            {
                if (r.data.floorId != layoutFloorId) continue;
                float rad = RoomRadius(r);
                var rt = NewRect(r.data.name, layoutNodes);
                rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
                rt.sizeDelta = new Vector2(rad * 2f, rad * 2f);
                rt.anchoredPosition = RoomPos(r);
                var body = NewRect("Body", rt);
                Stretch(body);

                if ((layoutPicked.Contains(r) && !layoutDeleteMode) || deleteRooms.Contains(r))
                {
                    var ring = NewRect("Ring", body).gameObject.AddComponent<Image>();
                    Stretch(ring.rectTransform, -10f);
                    ring.sprite = circleSprite;
                    ring.color = Color.white;
                    ring.raycastTarget = false;
                }
                var circle = NewRect("Circle", body).gameObject.AddComponent<Image>();
                Stretch(circle.rectTransform);
                circle.sprite = circleSprite;
                circle.color = ParseHex(r.data.color, AccentColor);
                circle.raycastTarget = false;

                bool photo = HasPhoto(r);
                var name = NewText(body, r.data.name, Mathf.Clamp(rad * 0.3f, 24f, 44f), TextAlignmentOptions.Center, true);
                name.raycastTarget = false;
                name.rectTransform.anchorMin = name.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
                name.rectTransform.sizeDelta = new Vector2(rad * 1.6f, rad * 1.1f);
                if (!photo && CanEdit)
                {
                    name.rectTransform.anchoredPosition = new Vector2(0, rad * 0.12f);
                    var tag = NewText(body, "No photo", Mathf.Clamp(rad * 0.2f, 20f, 30f), TextAlignmentOptions.Center);
                    tag.color = new Color(1f, 1f, 1f, 0.7f);
                    tag.raycastTarget = false;
                    tag.rectTransform.anchorMin = tag.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
                    tag.rectTransform.sizeDelta = new Vector2(rad * 1.6f, 40f);
                    tag.rectTransform.anchoredPosition = new Vector2(0, -rad * 0.38f);
                }
                if (deleteRooms.Contains(r))
                {
                    bobbing.Add(body);
                    AddDeleteBin(body, 76f);
                }
                bubbles.Add(new Bubble { room = r, rect = rt, radius = rad });
            }

            foreach (Bubble s in StairsLinks(layoutFloorId))
            {
                var rt = NewRect("Stairs", layoutNodes);
                rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
                rt.sizeDelta = new Vector2(StairsBubble * 2f, StairsBubble * 2f);
                rt.anchoredPosition = new Vector2(s.stairs.bx, s.stairs.by);
                var circle = rt.gameObject.AddComponent<Image>();
                circle.sprite = circleSprite;
                circle.color = NeutralColor;
                circle.raycastTarget = false;
                var icon = NewRect("Icon", rt).gameObject.AddComponent<Image>();
                icon.rectTransform.anchorMin = icon.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
                icon.rectTransform.sizeDelta = new Vector2(StairsBubble * 1.25f, StairsBubble * 1.25f);
                icon.sprite = stairsIcon;
                icon.preserveAspect = true;
                icon.raycastTarget = false;

                var pill = NewRect("Label", rt);
                pill.anchorMin = pill.anchorMax = new Vector2(0.5f, 0f);
                pill.pivot = new Vector2(0.5f, 1f);
                pill.sizeDelta = new Vector2(320, 52);
                pill.anchoredPosition = new Vector2(0, -8);
                var pillImg = pill.gameObject.AddComponent<Image>();
                Pill(pillImg, 52f);
                pillImg.color = new Color(0.04f, 0.07f, 0.13f, 0.8f);
                pillImg.raycastTarget = false;
                var label = NewText(pill, FloorName(s.stairsTarget.data.floorId) + " · " + s.stairsTarget.data.name, 24, TextAlignmentOptions.Center, true);
                label.textWrappingMode = TextWrappingModes.NoWrap;
                label.raycastTarget = false;
                Stretch(label.rectTransform, 6f);

                s.rect = rt;
                bubbles.Add(s);
            }

            RebuildLayoutLines();
            RebuildFloorChips();
            RefreshLayoutChrome();
        }

        void RebuildLayoutLines()
        {
            for (int i = layoutLines.childCount - 1; i >= 0; i--) Destroy(layoutLines.GetChild(i).gameObject);

            var floorRooms = rooms.FindAll(r => r.data.floorId == layoutFloorId);
            for (int i = 0; i < floorRooms.Count; i++)
                for (int j = i + 1; j < floorRooms.Count; j++)
                {
                    Room a = floorRooms[i], b = floorRooms[j];
                    if (!Connected(a, b)) continue;
                    bool stairs = a.data.doors.Exists(d => d.targetRoomId == b.data.id && d.IsStairs) ||
                                  b.data.doors.Exists(d => d.targetRoomId == a.data.id && d.IsStairs);
                    AddLayoutLine(RoomPos(a), RoomPos(b), stairs);
                }
            foreach (Bubble s in bubbles)
                if (s.stairs != null) AddLayoutLine(RoomPos(s.owner), new Vector2(s.stairs.bx, s.stairs.by), false);
        }

        void AddLayoutLine(Vector2 a, Vector2 b, bool stairsIconInMiddle)
        {
            Vector2 d = b - a;
            var line = NewRect("Line", layoutLines).gameObject.AddComponent<Image>();
            line.color = new Color(1f, 1f, 1f, 0.55f);
            line.raycastTarget = false;
            var rt = line.rectTransform;
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = new Vector2(d.magnitude, 6f);
            rt.anchoredPosition = (a + b) / 2f;
            rt.localEulerAngles = new Vector3(0, 0, Mathf.Atan2(d.y, d.x) * Mathf.Rad2Deg);
            if (!stairsIconInMiddle) return;
            var dot = NewRect("Stairs", layoutLines).gameObject.AddComponent<Image>();
            dot.sprite = circleSprite;
            dot.color = NeutralColor;
            dot.raycastTarget = false;
            dot.rectTransform.anchorMin = dot.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
            dot.rectTransform.sizeDelta = new Vector2(76, 76);
            dot.rectTransform.anchoredPosition = (a + b) / 2f;
            var icon = NewRect("Icon", dot.rectTransform).gameObject.AddComponent<Image>();
            icon.sprite = stairsIcon;
            icon.preserveAspect = true;
            icon.raycastTarget = false;
            Stretch(icon.rectTransform, 10f);
        }

        void RebuildFloorChips()
        {
            for (int i = layoutFloorContent.childCount - 1; i >= 0; i--) Destroy(layoutFloorContent.GetChild(i).gameObject);
            chipFloors.Clear();
            foreach (FloorData f in project.floors)
            {
                string id = f.id;
                bool picked = deleteFloors.Contains(id);
                var holder = NewRect("Floor " + f.name, layoutFloorContent);
                var body = NewRect("Body", holder);
                Stretch(body);
                if (picked)
                {
                    var ring = NewRect("Ring", body).gameObject.AddComponent<Image>();
                    Stretch(ring.rectTransform, -6f);
                    Pill(ring, 96f);
                    ring.color = Color.white;
                    ring.raycastTarget = false;
                }
                var chip = MakePillButton(body, f.name, f.id == layoutFloorId ? AccentColor : NeutralColor, 84f, () => OnFloorChipClicked(id), 30f);
                var crt = (RectTransform)chip.transform;
                Stretch(crt);
                float w = chip.GetComponentInChildren<TextMeshProUGUI>().GetPreferredValues(f.name).x + 80f;
                var le = holder.gameObject.AddComponent<LayoutElement>();
                le.preferredWidth = Mathf.Max(200f, w);
                le.preferredHeight = 84f;
                chipFloors[chip.gameObject] = id;
                if (picked)
                {
                    bobbing.Add(body);
                    AddDeleteBin(holder, 60f);
                }
            }
            if (CanEdit && !layoutDeleteMode)
            {
                var holder = NewRect("Add floor", layoutFloorContent);
                var le = holder.gameObject.AddComponent<LayoutElement>();
                le.preferredWidth = 240f;
                le.preferredHeight = 84f;
                var add = MakePillButton(holder, "+  Add floor", new Color(1, 1, 1, 0.08f), 84f, () =>
                {
                    var f = new FloorData { id = ProjectStore.NewId(), name = NextFloorName() };
                    project.floors.Add(f);
                    MarkDirty();
                    RefreshRoomList();
                    SwitchLayoutFloor(f.id, null);
                }, 30f);
                Stretch((RectTransform)add.transform);
            }
        }

        void AddDeleteBin(RectTransform parent, float size)
        {
            var bin = MakeIconButton(parent, binIcon, size, ConfirmDeleteSelection);
            shortcutTags[bin.gameObject] = "Del";
            bin.GetComponent<Image>().color = DangerColor;
            var brt = (RectTransform)bin.transform;
            brt.anchorMin = brt.anchorMax = new Vector2(0.5f, 0f);
            brt.pivot = new Vector2(0.5f, 0.5f);
            brt.anchoredPosition = Vector2.zero;
            ((RectTransform)brt.Find("Icon")).sizeDelta = new Vector2(size * 0.6f, size * 0.6f);
        }

        void MakeBarAction(Transform parent, Sprite icon, string label, Color color, UnityAction onClick)
        {
            var item = NewRect("Action " + label, parent);
            var btn = MakeIconButton(item, icon, 88f, onClick);
            btn.GetComponent<Image>().color = color;
            var brt = (RectTransform)btn.transform;
            brt.anchorMin = brt.anchorMax = brt.pivot = new Vector2(0.5f, 1f);
            brt.anchoredPosition = new Vector2(0, -12);
            var text = NewText(item, label, 22, TextAlignmentOptions.Center, true);
            text.color = MutedTextColor;
            text.raycastTarget = false;
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.enableAutoSizing = true;
            text.fontSizeMin = 16;
            text.fontSizeMax = 22;
            var trt = text.rectTransform;
            trt.anchorMin = new Vector2(0, 0);
            trt.anchorMax = new Vector2(1, 0);
            trt.pivot = new Vector2(0.5f, 0);
            trt.sizeDelta = new Vector2(0, 34);
            trt.anchoredPosition = new Vector2(0, 8);
        }

        void RefreshLayoutChrome()
        {
            bool edit = CanEdit;
            bool deleting = edit && layoutDeleteMode;
            bool linking = edit && layoutLinkMode != null && (layoutConnectFrom != null || layoutLinkMode == "stairs");
            bool selected = edit && !deleting && !linking && layoutSelected != null;
            layoutActionBar.gameObject.SetActive(selected);
            layoutHint.gameObject.SetActive(!selected);
            layoutButtonsRow.SetActive(edit && !selected);
            layoutAddButton.SetActive(edit && !deleting && !linking && !selected);
            layoutAddStairsButton.SetActive(edit && !deleting && !linking && !selected);
            layoutCancelConnect.SetActive(deleting || linking);
            undoGroup.gameObject.SetActive(edit);
            redoGroup.gameObject.SetActive(edit);
            RefreshUndoButtons();
            float width = Mathf.Min(1000f, SafeWidth() - 60f);
            layoutBottom.sizeDelta = new Vector2(width, selected ? 160f : edit ? 250f : 130f);
            var hrt = layoutHint.rectTransform;
            hrt.offsetMin = new Vector2(36, edit ? -110f : -114f);
            hrt.offsetMax = new Vector2(-36, -16f);
            if (deleting)
                SetText(layoutHint, "Tap more circles or floors to select them. Tap a red bin to delete.");
            else if (linking && layoutLinkMode == "stairs")
                SetText(layoutHint, "Tap the room where the stairs start.");
            else if (linking && layoutLinkMode == "connect")
                SetText(layoutHint, "Tap a room to connect it with <b>" + layoutConnectFrom.data.name + "</b>. Switch floor to join with stairs.");
            else if (linking)
                SetText(layoutHint, "Tap a connected room to disconnect it from <b>" + layoutConnectFrom.data.name + "</b>.");
            else if (edit && IsPC && layoutPicked.Count > 1)
                SetText(layoutHint, layoutPicked.Count == 2
                    ? "2 rooms selected · C to connect · D to disconnect · Delete to remove · drag to move"
                    : string.Format("{0} rooms selected · Delete to remove · drag to move", layoutPicked.Count));
            else if (edit)
                SetText(layoutHint, IsPC ? "Click or drag a box to select · Shift+click for more · right-click to delete" : "Tap a circle to select it · hold to delete · drag to move");
            else
                SetText(layoutHint, "Tap a room to view it in 360°");
        }

        void ResetLayoutModes()
        {
            layoutConnectFrom = null;
            layoutLinkMode = null;
            layoutSelected = null;
            layoutDeleteMode = false;
            deleteRooms.Clear();
            deleteFloors.Clear();
            layoutPressing = false;
        }

        void CancelLayoutMode()
        {
            if (layoutDeleteMode) { deleteRooms.Clear(); deleteFloors.Clear(); layoutDeleteMode = false; }
            else if (layoutLinkMode != null) { layoutLinkMode = null; layoutConnectFrom = null; }
            else layoutSelected = null;
            RebuildLayout();
        }

        void OnFloorChipClicked(string floorId)
        {
            if (layoutLongPressed) return;
            if (layoutDeleteMode) { ToggleDeleteFloor(floorId); return; }
            if (layoutLinkMode == null) layoutSelected = null;
            SwitchLayoutFloor(floorId, null);
        }

        void ToggleDeleteRoom(Room r)
        {
            if (!deleteRooms.Remove(r)) deleteRooms.Add(r);
            AfterDeleteToggle();
        }

        void ToggleDeleteFloor(string id)
        {
            if (!deleteFloors.Remove(id)) deleteFloors.Add(id);
            AfterDeleteToggle();
        }

        void AfterDeleteToggle()
        {
            layoutDeleteMode = deleteRooms.Count + deleteFloors.Count > 0;
            layoutSelected = null;
            layoutLinkMode = null;
            layoutConnectFrom = null;
            RebuildLayout();
        }

        void ConfirmDeleteSelection()
        {
            if (!CanEdit || !layoutDeleteMode) return;
            if (deleteFloors.Count >= project.floors.Count) { ShowHint("Keep at least one floor.", 3f); return; }
            var doomed = rooms.FindAll(r => deleteRooms.Contains(r) || deleteFloors.Contains(r.data.floorId));
            int extra = doomed.FindAll(r => !deleteRooms.Contains(r)).Count;
            var parts = new List<string>();
            if (deleteRooms.Count > 0) parts.Add(T(deleteRooms.Count == 1 ? "{0} room" : "{0} rooms", deleteRooms.Count));
            if (deleteFloors.Count > 0) parts.Add(T(deleteFloors.Count == 1 ? "{0} floor" : "{0} floors", deleteFloors.Count));
            string what = parts.Count == 2 ? T("{0} and {1}", parts[0], parts[1]) : parts[0];
            string msg = T("This deletes {0}.", what);
            if (extra > 0) msg += " " + (extra == 1 ? T("The 1 room on the deleted floors will be deleted too.") : T("The {0} rooms on the deleted floors will be deleted too.", extra));
            ShowConfirm(T("Delete {0}?", what), msg, "Delete", DangerColor, () =>
            {
                foreach (Room r in doomed) DeleteRoom(r);
                project.floors.RemoveAll(f => deleteFloors.Contains(f.id));
                MarkDirty();
                ResetLayoutModes();
                RefreshRoomList();
                RebuildLayout();
                CenterLayoutOn(rooms.Find(r => r.data.floorId == layoutFloorId));
            });
        }

        void SwitchLayoutFloor(string floorId, Room centerOn)
        {
            layoutFloorId = floorId;
            if (layoutLinkMode == null) layoutSelected = null;
            RebuildLayout();
            if (centerOn == null) centerOn = rooms.Find(r => r.data.floorId == floorId);
            CenterLayoutOn(centerOn);
        }

        void CenterLayoutOn(Room r)
        {
            Vector2 p = r != null && r.data.floorId == layoutFloorId ? RoomPos(r) : Vector2.zero;
            layoutPan = -p * layoutZoom;
        }

        void UpdateLayoutView()
        {
            var zoomScale = new Vector3(layoutZoom, layoutZoom, 1f);
            if (layoutWorld.localScale != zoomScale) layoutWorld.localScale = zoomScale;
            if (layoutWorld.anchoredPosition != layoutPan) layoutWorld.anchoredPosition = layoutPan;
            Vector2 size = ((RectTransform)layoutRoot.transform).rect.size;
            float tile = GridTile * layoutZoom;
            var uv = new Rect((-size.x / 2f - layoutPan.x) / tile, (-size.y / 2f - layoutPan.y) / tile, size.x / tile, size.y / tile);
            if (layoutGrid.uvRect != uv) layoutGrid.uvRect = uv;

            if (layoutPanAnimating)
            {
                layoutPan = Vector2.Lerp(layoutPan, layoutPanTarget, 1f - Mathf.Exp(-Time.unscaledDeltaTime * 10f));
                if ((layoutPan - layoutPanTarget).sqrMagnitude < 1f) { layoutPan = layoutPanTarget; layoutPanAnimating = false; }
            }
            UpdateLayoutArrow(size);

            float t = Time.unscaledTime;
            for (int i = 0; i < bobbing.Count; i++)
                if (bobbing[i] != null) bobbing[i].anchoredPosition = new Vector2(0f, Mathf.Sin(t * 7f + i * 1.3f) * 5f);
        }

        Vector2 BubblesCenter()
        {
            if (bubbles.Count == 0) return Vector2.zero;
            Vector2 sum = Vector2.zero;
            foreach (Bubble b in bubbles) sum += b.rect.anchoredPosition;
            return sum / bubbles.Count;
        }

        void UpdateLayoutArrow(Vector2 size)
        {
            float bottom = layoutBottom.sizeDelta.y + 60f, top = 340f, side = 70f;
            var view = new Rect(-size.x / 2f, -size.y / 2f + bottom, size.x, size.y - bottom - top);
            bool anyVisible = false;
            foreach (Bubble b in bubbles)
                if (view.Contains(layoutPan + b.rect.anchoredPosition * layoutZoom)) { anyVisible = true; break; }
            bool show = bubbles.Count > 0 && !anyVisible;
            if (layoutArrow.gameObject.activeSelf != show) layoutArrow.gameObject.SetActive(show);
            if (!show) return;

            Vector2 from = view.center;
            Vector2 dir = (layoutPan + BubblesCenter() * layoutZoom - from).normalized;
            if (dir == Vector2.zero) dir = Vector2.up;
            float tx = dir.x > 0f ? (view.xMax - side - from.x) / dir.x : dir.x < 0f ? (view.xMin + side - from.x) / dir.x : float.MaxValue;
            float ty = dir.y > 0f ? (view.yMax - side - from.y) / dir.y : dir.y < 0f ? (view.yMin + side - from.y) / dir.y : float.MaxValue;
            layoutArrow.anchoredPosition = from + dir * Mathf.Max(0f, Mathf.Min(tx, ty));
            layoutArrow.Find("Icon").localEulerAngles = new Vector3(0, 0, Mathf.Atan2(dir.y, dir.x) * Mathf.Rad2Deg + 180f);
        }

        string FloorChipAt(Vector2 screen)
        {
            if (EventSystem.current == null) return null;
            var data = new PointerEventData(EventSystem.current) { position = screen };
            raycastResults.Clear();
            raycaster.Raycast(data, raycastResults);
            string id;
            if (raycastResults.Count > 0 && chipFloors.TryGetValue(raycastResults[0].gameObject, out id)) return id;
            return null;
        }

        Vector2 ScreenToLayout(Vector2 screen)
        {
            float upp = canvasRoot.rect.width / Mathf.Max(1, Screen.width);
            Vector2 local = (screen - new Vector2(Screen.width, Screen.height) / 2f) * upp;
            return (local - layoutPan) / layoutZoom;
        }

        float UnitsPerPixel() { return canvasRoot.rect.width / Mathf.Max(1, Screen.width); }

        bool OnLayoutBackground(Vector2 screen)
        {
            if (EventSystem.current == null) return true;
            var data = new PointerEventData(EventSystem.current) { position = screen };
            raycastResults.Clear();
            raycaster.Raycast(data, raycastResults);
            return raycastResults.Count == 0 || raycastResults[0].gameObject == layoutRoot;
        }

        Bubble BubbleAt(Vector2 screen)
        {
            Vector2 p = ScreenToLayout(screen);
            for (int i = bubbles.Count - 1; i >= 0; i--)
            {
                Bubble b = bubbles[i];
                if (Vector2.Distance(p, b.rect.anchoredPosition) <= b.radius + 10f) return b;
            }
            return null;
        }

        void HandleLayoutInput()
        {
            if (Input.touchCount >= 2)
            {
                Touch a = Input.GetTouch(0), b = Input.GetTouch(1);
                float dist = Vector2.Distance(a.position, b.position);
                Vector2 mid = (a.position + b.position) / 2f;
                layoutPressing = false;
                layoutPressFloor = null;
                layoutMoved = true;
                if (layoutPinchDist <= 0f || a.phase == TouchPhase.Began || b.phase == TouchPhase.Began)
                {
                    layoutPinchDist = dist;
                    layoutLastPos = mid;
                    return;
                }
                ZoomLayout(dist / layoutPinchDist, mid);
                layoutPan += (mid - layoutLastPos) * UnitsPerPixel();
                layoutPinchDist = dist;
                layoutLastPos = mid;
                return;
            }
            layoutPinchDist = 0f;

            bool down, held, up;
            Vector2 pos;
            if (Input.touchCount == 1)
            {
                Touch t = Input.GetTouch(0);
                pos = t.position;
                down = t.phase == TouchPhase.Began;
                up = t.phase == TouchPhase.Ended || t.phase == TouchPhase.Canceled;
                held = !down && !up;
            }
            else if (!Application.isMobilePlatform)
            {
                pos = Input.mousePosition;
                down = Input.GetMouseButtonDown(0);
                up = Input.GetMouseButtonUp(0);
                held = Input.GetMouseButton(0) && !down;
                float wheel = Input.mouseScrollDelta.y;
                if (Mathf.Abs(wheel) > 0.01f && OnLayoutBackground(pos)) ZoomLayout(Mathf.Pow(1.1f, wheel), pos);
                if (Input.GetMouseButtonDown(2) && OnLayoutBackground(pos))
                {
                    layoutWheelPan = true;
                    layoutPanAnimating = false;
                    layoutLastPos = pos;
                    return;
                }
                if (layoutWheelPan)
                {
                    if (Input.GetMouseButton(2)) { layoutPan += (pos - layoutLastPos) * UnitsPerPixel(); layoutLastPos = pos; }
                    else layoutWheelPan = false;
                    return;
                }
                if (Input.GetMouseButtonDown(1) && CanEdit && layoutLinkMode == null)
                {
                    string floor = FloorChipAt(pos);
                    Bubble hit = floor == null && OnLayoutBackground(pos) ? BubbleAt(pos) : null;
                    if (floor != null) ToggleDeleteFloor(floor);
                    else if (hit != null && hit.room != null) ToggleDeleteRoom(hit.room);
                    return;
                }
            }
            else { layoutPressing = false; layoutPressFloor = null; return; }

            if (down)
            {
                layoutPanAnimating = false;
                layoutLongPressed = false;
                layoutMoved = false;
                layoutPressTime = Time.unscaledTime;
                layoutPressPos = layoutLastPos = pos;
                layoutPressFloor = FloorChipAt(pos);
                layoutPressing = OnLayoutBackground(pos);
                layoutPressBubble = layoutPressing ? BubbleAt(pos) : null;
                layoutBoxing = false;
                layoutDoublePan = false;
                if (PcMouse() && layoutPressing && layoutPressBubble == null)
                {
                    bool dbl = layoutLastEmptyClick > 0f && Time.unscaledTime - layoutLastEmptyClick < 0.35f &&
                               Vector2.Distance(pos, layoutLastEmptyPos) < 30f;
                    layoutLastEmptyClick = dbl ? -1f : Time.unscaledTime;
                    layoutLastEmptyPos = pos;
                    if (dbl) layoutDoublePan = true;
                    else if (CanEdit && !layoutDeleteMode && layoutLinkMode == null) layoutBoxing = true;
                }
                return;
            }

            if (held)
            {
                if (!layoutMoved && Vector2.Distance(pos, layoutPressPos) > 14f) layoutMoved = true;

                if (!layoutMoved && !layoutLongPressed && CanEdit && layoutLinkMode == null &&
                    Time.unscaledTime - layoutPressTime > LongPressSeconds)
                {
                    if (layoutPressing && layoutPressBubble != null && layoutPressBubble.room != null)
                    {
                        layoutLongPressed = true;
                        deleteRooms.Add(layoutPressBubble.room);
                        AfterDeleteToggle();
                    }
                    else if (layoutPressFloor != null)
                    {
                        layoutLongPressed = true;
                        deleteFloors.Add(layoutPressFloor);
                        AfterDeleteToggle();
                    }
                }

                if (!layoutPressing || layoutLongPressed) { layoutLastPos = pos; return; }
                if (layoutMoved)
                {
                    Vector2 delta = (pos - layoutLastPos) * UnitsPerPixel();
                    if (layoutBoxing) ShowLayoutBox(layoutPressPos, pos);
                    else if (CanEdit && !layoutDeleteMode && !layoutDoublePan && layoutPressBubble != null)
                    {
                        Room pr = layoutPressBubble.room;
                        if (pr != null && layoutPicked.Count > 1 && layoutPicked.Contains(pr))
                        {
                            foreach (Bubble b in bubbles)
                                if (b.room != null && layoutPicked.Contains(b.room)) MoveBubble(b, delta / layoutZoom);
                        }
                        else MoveBubble(layoutPressBubble, delta / layoutZoom);
                    }
                    else layoutPan += delta;
                }
                layoutLastPos = pos;
                return;
            }

            if (up)
            {
                bool wasPressing = layoutPressing;
                layoutPressing = false;
                layoutPressFloor = null;
                bool boxing = layoutBoxing, doublePan = layoutDoublePan;
                layoutBoxing = layoutDoublePan = false;
                if (layoutBoxRect != null) layoutBoxRect.gameObject.SetActive(false);
                if (!wasPressing || layoutLongPressed || doublePan) return;
                bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
                if (boxing && layoutMoved) { BoxSelect(layoutPressPos, pos, shift); return; }
                if (layoutMoved)
                {
                    if (layoutPressBubble != null && CanEdit && !layoutDeleteMode) MarkDirty();
                    return;
                }
                if (PcMouse() && shift && CanEdit && !layoutDeleteMode && layoutLinkMode == null)
                {
                    if (layoutPressBubble != null && layoutPressBubble.room != null)
                    {
                        Room r = layoutPressBubble.room;
                        if (!layoutPicked.Remove(r)) layoutPicked.Add(r);
                        RebuildLayout();
                    }
                    return;
                }
                OnLayoutTap(layoutPressBubble);
            }
        }

        static bool PcMouse() { return Input.touchCount == 0 && !Application.isMobilePlatform; }

        void ShowLayoutBox(Vector2 fromScreen, Vector2 toScreen)
        {
            var parent = (RectTransform)layoutRoot.transform;
            if (layoutBoxRect == null)
            {
                var img = NewRect("Selection Box", parent).gameObject.AddComponent<Image>();
                img.color = new Color(AccentColor.r, AccentColor.g, AccentColor.b, 0.15f);
                img.raycastTarget = false;
                var outline = img.gameObject.AddComponent<Outline>();
                outline.effectColor = new Color(AccentColor.r, AccentColor.g, AccentColor.b, 0.9f);
                outline.effectDistance = new Vector2(2f, -2f);
                layoutBoxRect = img.rectTransform;
                layoutBoxRect.anchorMin = layoutBoxRect.anchorMax = new Vector2(0.5f, 0.5f);
                layoutBoxRect.pivot = Vector2.zero;
            }
            Vector2 a, b;
            RectTransformUtility.ScreenPointToLocalPointInRectangle(parent, fromScreen, null, out a);
            RectTransformUtility.ScreenPointToLocalPointInRectangle(parent, toScreen, null, out b);
            layoutBoxRect.gameObject.SetActive(true);
            layoutBoxRect.SetAsLastSibling();
            Color boxColor = toScreen.x >= fromScreen.x ? Hex(0x22C55E) : AccentColor;
            layoutBoxRect.GetComponent<Image>().color = new Color(boxColor.r, boxColor.g, boxColor.b, 0.15f);
            layoutBoxRect.GetComponent<Outline>().effectColor = new Color(boxColor.r, boxColor.g, boxColor.b, 0.9f);
            layoutBoxRect.anchoredPosition = Vector2.Min(a, b);
            layoutBoxRect.sizeDelta = new Vector2(Mathf.Abs(a.x - b.x), Mathf.Abs(a.y - b.y));
        }

        void BoxSelect(Vector2 fromScreen, Vector2 toScreen, bool add)
        {
            Vector2 a = ScreenToLayout(fromScreen), b = ScreenToLayout(toScreen);
            Rect area = Rect.MinMaxRect(Mathf.Min(a.x, b.x), Mathf.Min(a.y, b.y), Mathf.Max(a.x, b.x), Mathf.Max(a.y, b.y));
            bool touching = toScreen.x >= fromScreen.x;
            if (!add) layoutPicked.Clear();
            foreach (Bubble bub in bubbles)
            {
                if (bub.room == null || layoutPicked.Contains(bub.room)) continue;
                Vector2 c = bub.rect.anchoredPosition;
                float r = bub.radius;
                bool hit;
                if (touching)
                {
                    float dx = Mathf.Max(area.xMin - c.x, 0f, c.x - area.xMax);
                    float dy = Mathf.Max(area.yMin - c.y, 0f, c.y - area.yMax);
                    hit = dx * dx + dy * dy <= r * r;
                }
                else hit = c.x - r >= area.xMin && c.x + r <= area.xMax && c.y - r >= area.yMin && c.y + r <= area.yMax;
                if (hit) layoutPicked.Add(bub.room);
            }
            RebuildLayout();
        }

        void LinkPicked(bool connect)
        {
            if (!CanEdit) return;
            if (layoutPicked.Count != 2)
            {
                ShowHint("Select two rooms first (Shift+click or drag a box).", 3f);
                return;
            }
            layoutLinkMode = connect ? "connect" : "disconnect";
            LinkRooms(layoutPicked[0], layoutPicked[1]);
            layoutLinkMode = null;
            layoutConnectFrom = null;
            RebuildLayout();
        }

        void ZoomLayout(float factor, Vector2 screenPivot)
        {
            Vector2 before = ScreenToLayout(screenPivot);
            layoutZoom = Mathf.Clamp(layoutZoom * factor, 0.3f, 2.5f);
            Vector2 after = ScreenToLayout(screenPivot);
            layoutPan += (after - before) * layoutZoom;
        }

        void MoveBubble(Bubble b, Vector2 delta)
        {
            Vector2 p = b.rect.anchoredPosition + delta;
            b.rect.anchoredPosition = p;
            if (b.room != null) { b.room.data.bx = p.x; b.room.data.by = p.y; b.room.data.laidOut = true; }
            else if (b.stairs != null) { b.stairs.bx = p.x; b.stairs.by = p.y; b.stairs.laidOut = true; }
            RebuildLayoutLines();
        }

        void OnLayoutTap(Bubble b)
        {
            if (!CanEdit)
            {
                if (b == null) return;
                if (b.stairs != null) SwitchLayoutFloor(b.stairsTarget.data.floorId, b.stairsTarget);
                else if (HasPhoto(b.room)) CloseLayoutTo(b.room);
                return;
            }

            if (layoutDeleteMode)
            {
                if (b != null && b.room != null) ToggleDeleteRoom(b.room);
                else CancelLayoutMode();
                return;
            }

            if (b != null && b.stairs != null)
            {
                SwitchLayoutFloor(b.stairsTarget.data.floorId, b.stairsTarget);
                return;
            }

            if (layoutLinkMode == "stairs")
            {
                layoutLinkMode = null;
                RebuildLayout();
                if (b != null) ShowStairsFloorDialog(b.room);
                return;
            }

            if (layoutLinkMode != null)
            {
                if (b != null && b.room != layoutConnectFrom) LinkRooms(layoutConnectFrom, b.room);
                layoutLinkMode = null;
                layoutConnectFrom = null;
                RebuildLayout();
                return;
            }

            layoutSelected = b != null ? b.room : null;
            RebuildLayout();
        }

        void OnLayoutAddStairs()
        {
            if (!CanEdit) return;
            var here = rooms.FindAll(r => r.data.floorId == layoutFloorId);
            if (here.Count == 0) { ShowHint("Add a room on this floor first.", 3f); return; }
            if (here.Count == 1) { ShowStairsFloorDialog(here[0]); return; }
            layoutSelected = null;
            layoutConnectFrom = null;
            layoutLinkMode = "stairs";
            RebuildLayout();
        }

        void ShowStairsFloorDialog(Room from)
        {
            const int cols = 3;
            const float chipH = 96f, gap = 16f, innerWidth = 820f;
            var floors = project.floors.FindAll(f => f.id != from.data.floorId);
            int chipRows = (floors.Count + 1 + cols - 1) / cols;
            float chipsHeight = chipRows * chipH + (chipRows - 1) * gap;
            RectTransform box = BeginDialog("Stairs from " + from.data.name, 900, 130f + 56f + chipsHeight + 36f + 152f);
            float y = -125f;
            AddSectionLabel(box, "Go to floor", ref y);
            var chips = NewRect("Floors", box);
            chips.anchorMin = new Vector2(0, 1);
            chips.anchorMax = new Vector2(1, 1);
            chips.offsetMin = new Vector2(40, y - chipsHeight);
            chips.offsetMax = new Vector2(-40, y);
            var grid = chips.gameObject.AddComponent<GridLayoutGroup>();
            grid.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
            grid.constraintCount = cols;
            grid.spacing = new Vector2(gap, gap);
            grid.cellSize = new Vector2(Mathf.Floor((innerWidth - gap * (cols - 1)) / cols), chipH);
            foreach (FloorData f in floors)
            {
                string id = f.id;
                MakePillButton(chips, f.name, NeutralColor, chipH, () => ShowStairsRoomDialog(from, id), 30f);
            }
            MakePillButton(chips, "+  Add floor", new Color(1, 1, 1, 0.08f), chipH, () =>
            {
                var f = new FloorData { id = ProjectStore.NewId(), name = NextFloorName() };
                project.floors.Add(f);
                MarkDirty();
                RefreshRoomList();
                RebuildLayout();
                ShowStairsRoomDialog(from, f.id);
            }, 30f);
            AddButtonRow(box, new SheetAction("Cancel", NeutralColor, CloseDialog));
            EndDialog();
        }

        void ShowStairsRoomDialog(Room from, string floorId)
        {
            var list = rooms.FindAll(r => r.data.floorId == floorId);
            ShowRoomPicker("Stairs to " + FloorName(floorId), list,
                r => Connected(from, r) ? "Already connected" : FloorName(floorId),
                r => { CloseDialog(); FinishStairs(from, r); },
                new SheetAction("Back", NeutralColor, () => ShowStairsFloorDialog(from)),
                new SheetAction("+  New room", AccentColor, () =>
                {
                    CloseDialog();
                    FinishStairs(from, CreateEmptyRoom(floorId));
                }));
        }

        void FinishStairs(Room from, Room to)
        {
            if (Connected(from, to)) { ShowHint("<b>" + from.data.name + "</b> and <b>" + to.data.name + "</b> are already connected.", 3f); return; }
            ConnectRooms(from, to);
            RefreshRoomList();
            RebuildLayout();
            ShowHint("Stairs added from <b>" + from.data.name + "</b> to <b>" + to.data.name + "</b> (" + FloorName(to.data.floorId) + ").", 3f);
        }

        void LinkRooms(Room from, Room to)
        {
            bool connected = Connected(from, to);
            string names = "<b>" + from.data.name + "</b> and <b>" + to.data.name + "</b>";
            if (layoutLinkMode == "connect")
            {
                if (connected) { ShowHint(names + " are already connected.", 2.5f); return; }
                ConnectRooms(from, to);
                ShowHint("Connected " + names + ".", 2.5f);
            }
            else
            {
                if (!connected) { ShowHint(names + " are not connected.", 2.5f); return; }
                DisconnectRooms(from, to);
                ShowHint("Disconnected " + names + ".", 2.5f);
            }
        }

        void ActView()
        {
            Room r = layoutSelected;
            if (r == null) return;
            if (!HasPhoto(r)) { ShowHint("Add a 360° photo to <b>" + r.data.name + "</b> first.", 3f); return; }
            if (CanLeaveLayout()) CloseLayoutTo(r);
        }

        void ActImage()
        {
            Room r = layoutSelected;
            if (r == null) return;
            PickImage(path =>
            {
                if (!CanEdit || !rooms.Contains(r)) return;
                if (!ImportPhotoInto(r, path)) { ShowHint("Could not open that image. Try a JPG or PNG.", 4f); return; }
                EnsureProjectThumbnail(r.data);
                MarkDirty();
                if (r == currentRoom) StartCoroutine(EnterRoomReload(r));
                RefreshRoomList();
                RebuildLayout();
            });
        }

        void ActRename()
        {
            Room r = layoutSelected;
            if (r == null) return;
            ShowTextDialog("Room name", r.data.name, "Type a name", newName =>
            {
                r.data.name = newName;
                MarkDirty();
                RefreshRoomList();
                RebuildMarkers();
                RebuildLayout();
            });
        }

        void ActSize() { if (layoutSelected != null) ShowSizeDialog(layoutSelected); }
        void ActColor() { if (layoutSelected != null) ShowColorDialog(layoutSelected); }

        void ActConnect()
        {
            if (layoutSelected == null) return;
            layoutConnectFrom = layoutSelected;
            layoutLinkMode = "connect";
            RebuildLayout();
        }

        void ActDisconnect()
        {
            Room r = layoutSelected;
            if (r == null) return;
            if (!rooms.Exists(o => o != r && Connected(r, o))) { ShowHint("<b>" + r.data.name + "</b> is not connected to any room.", 3f); return; }
            layoutConnectFrom = r;
            layoutLinkMode = "disconnect";
            RebuildLayout();
        }

        void ActDelete()
        {
            Room r = layoutSelected;
            if (r == null) return;
            ShowConfirm("Delete room?", "\"" + r.data.name + "\" and its doors will be removed.", "Delete", DangerColor, () =>
            {
                DeleteRoom(r);
                layoutSelected = null;
                RefreshRoomList();
                RebuildLayout();
            });
        }

        void ActCancel()
        {
            layoutSelected = null;
            RebuildLayout();
        }

        IEnumerator EnterRoomReload(Room r)
        {
            Texture2D tex = LoadRoomPhoto(r);
            if (tex != null) ShowPhoto(tex);
            yield break;
        }

        string ActivePhotoFile(Room r)
        {
            return nightMode && !string.IsNullOrEmpty(r.data.nightImageFile) ? r.data.nightImageFile : r.data.imageFile;
        }

        Texture2D LoadRoomPhoto(Room r)
        {
            string path = ProjectStore.FileOf(project, ActivePhotoFile(r));
            int max = Mathf.Min(IsPC ? maxTextureSize : Mathf.Min(maxTextureSize, mobileMaxTextureSize), SystemInfo.maxTextureSize);
            return path != null ? LoadTexture(path, max, false) : null;
        }

        void ShowPhoto(Texture2D tex)
        {
            if (currentTexture != null) Destroy(currentTexture);
            currentTexture = tex;
            sphereMaterial.mainTexture = tex;
            if (sphereMaterial.HasProperty("_BaseMap")) sphereMaterial.SetTexture("_BaseMap", tex);
        }

        void ToggleNight()
        {
            if (transitioning || currentRoom == null) return;
            nightMode = !nightMode;
            RefreshTopButtons();
            if (!string.IsNullOrEmpty(currentRoom.data.nightImageFile)) StartCoroutine(SwapPhotoRoutine());
            else ShowHint(nightMode ? "Night: rooms with a night photo show it." : "Day", 2.5f);
        }

        IEnumerator SwapPhotoRoutine()
        {
            transitioning = true;
            fade.raycastTarget = true;
            yield return Fade(0f, 1f, 0.2f);
            Texture2D tex = currentRoom != null ? LoadRoomPhoto(currentRoom) : null;
            if (tex != null) ShowPhoto(tex);
            yield return Fade(1f, 0f, 0.2f);
            fade.raycastTarget = false;
            transitioning = false;
        }

        void SetNightPhoto(Room room, string pickedPath)
        {
            try
            {
                string ext = Path.GetExtension(pickedPath);
                if (string.IsNullOrEmpty(ext)) ext = ".jpg";
                string file = room.data.id + "_night_" + ProjectStore.NewId().Substring(0, 6) + ext.ToLowerInvariant();
                string path = ProjectStore.FileOf(project, file);
                File.Copy(pickedPath, path, true);
                Texture2D test = LoadTexture(path, 256);
                if (test == null) { File.Delete(path); ShowHint("Could not open that image. Try a JPG or PNG.", 4f); return; }
                Destroy(test);
                sessionFiles.Add(path);
                room.data.nightImageFile = file;
                MarkDirty();
                RefreshTopButtons();
                if (room == currentRoom && nightMode) StartCoroutine(SwapPhotoRoutine());
                ShowHint("Night photo added to <b>" + room.data.name + "</b>. Use the sun / moon button to switch.", 3.5f);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                ShowHint("Could not add the night photo.", 4f);
            }
        }

        void RemoveNightPhoto(Room room)
        {
            room.data.nightImageFile = null;
            MarkDirty();
            RefreshTopButtons();
            if (room == currentRoom && nightMode) StartCoroutine(SwapPhotoRoutine());
        }

        void RefreshTopButtons()
        {
            if (topBar == null) return;
            bool viewing = mode == Mode.Viewing;
            bool anyNight = project != null && rooms.Exists(r => !string.IsNullOrEmpty(r.data.nightImageFile));
            dayNightButton.SetActive(viewing && anyNight);
            vrButton.SetActive(viewing && project != null && currentRoom != null && VrAvailable);
            vrButtonIcon.sprite = vrMode ? screenIcon : vrIcon;
            sunImage.color = new Color(1, 1, 1, nightMode ? 0.35f : 1f);
            moonImage.color = new Color(1, 1, 1, nightMode ? 1f : 0.35f);
        }

        void ShowSizeDialog(Room r)
        {
            const float cellH = 270f;
            RectTransform box = BeginDialog("Size", 900, 130f + cellH + 30f + 152f);
            var row = NewRect("Sizes", box);
            row.anchorMin = new Vector2(0, 1);
            row.anchorMax = new Vector2(1, 1);
            row.offsetMin = new Vector2(40, -130f - cellH);
            row.offsetMax = new Vector2(-40, -130f);
            var hlg = row.gameObject.AddComponent<HorizontalLayoutGroup>();
            hlg.spacing = 16;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = true;
            hlg.childForceExpandHeight = true;
            float current = r.data.size > 0f ? r.data.size : 1f;
            Color roomColor = ParseHex(r.data.color, AccentColor);
            for (int i = 0; i < BubbleSizes.Length; i++)
            {
                float v = BubbleSizes[i];
                bool selected = Mathf.Abs(current - v) < 0.01f;
                var cell = NewRect(BubbleSizeNames[i], row);
                var hit = cell.gameObject.AddComponent<Image>();
                Round(hit, 28f);
                hit.color = selected ? new Color(1, 1, 1, 0.08f) : new Color(1, 1, 1, 0f);
                var btn = cell.gameObject.AddComponent<Button>();
                btn.targetGraphic = hit;
                btn.onClick.AddListener(() =>
                {
                    r.data.size = v;
                    MarkDirty();
                    RebuildLayout();
                    ShowSizeDialog(r);
                });

                float d = 100f * v;
                var area = NewRect("Area", cell);
                area.anchorMin = new Vector2(0, 0);
                area.anchorMax = new Vector2(1, 1);
                area.offsetMin = new Vector2(0, 56);
                area.offsetMax = Vector2.zero;
                if (selected)
                {
                    var ring = NewRect("Ring", area).gameObject.AddComponent<Image>();
                    ring.rectTransform.anchorMin = ring.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
                    ring.rectTransform.sizeDelta = new Vector2(d + 14f, d + 14f);
                    ring.sprite = circleSprite;
                    ring.color = Color.white;
                    ring.raycastTarget = false;
                }
                var circle = NewRect("Circle", area).gameObject.AddComponent<Image>();
                circle.rectTransform.anchorMin = circle.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
                circle.rectTransform.sizeDelta = new Vector2(d, d);
                circle.sprite = circleSprite;
                circle.color = selected ? roomColor : NeutralColor;
                circle.raycastTarget = false;

                var label = NewText(cell, BubbleSizeNames[i], 28, TextAlignmentOptions.Center, true);
                label.color = selected ? TextColor : MutedTextColor;
                label.raycastTarget = false;
                var lrt = label.rectTransform;
                lrt.anchorMin = new Vector2(0, 0);
                lrt.anchorMax = new Vector2(1, 0);
                lrt.pivot = new Vector2(0.5f, 0);
                lrt.sizeDelta = new Vector2(0, 48);
                lrt.anchoredPosition = new Vector2(0, 6);
            }
            AddButtonRow(box, new SheetAction("Done", AccentColor, CloseDialog));
            EndDialog();
        }

        void ShowColorDialog(Room r)
        {
            const int cols = 5;
            const float sw = 120f, gap = 36f;
            int rowsCount = (BubbleColors.Length + cols - 1) / cols;
            float gridH = rowsCount * sw + (rowsCount - 1) * gap;
            RectTransform box = BeginDialog("Color", 900, 130f + gridH + 40f + 152f);
            var grid = NewRect("Colors", box);
            grid.anchorMin = grid.anchorMax = new Vector2(0.5f, 1);
            grid.pivot = new Vector2(0.5f, 1);
            grid.sizeDelta = new Vector2(cols * sw + (cols - 1) * gap, gridH);
            grid.anchoredPosition = new Vector2(0, -130);
            var g = grid.gameObject.AddComponent<GridLayoutGroup>();
            g.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
            g.constraintCount = cols;
            g.cellSize = new Vector2(sw, sw);
            g.spacing = new Vector2(gap, gap);
            string current = string.IsNullOrEmpty(r.data.color) ? BubbleColors[0] : r.data.color;
            foreach (string hex in BubbleColors)
            {
                string h = hex;
                var cell = NewRect("Swatch " + hex, grid);
                if (string.Equals(h, current, StringComparison.OrdinalIgnoreCase))
                {
                    var ring = NewRect("Ring", cell).gameObject.AddComponent<Image>();
                    Stretch(ring.rectTransform, -8f);
                    ring.sprite = circleSprite;
                    ring.color = Color.white;
                    ring.raycastTarget = false;
                }
                var img = NewRect("Color", cell).gameObject.AddComponent<Image>();
                Stretch(img.rectTransform);
                img.sprite = circleSprite;
                img.color = ParseHex(h, AccentColor);
                var btn = img.gameObject.AddComponent<Button>();
                btn.targetGraphic = img;
                btn.onClick.AddListener(() =>
                {
                    r.data.color = h == BubbleColors[0] ? "" : h;
                    MarkDirty();
                    CloseDialog();
                    RebuildLayout();
                });
            }
            AddButtonRow(box, new SheetAction("Cancel", NeutralColor, CloseDialog));
            EndDialog();
        }

        void OnLayoutAddRoom()
        {
            if (!CanEdit) return;
            Room r = CreateEmptyRoom(layoutFloorId);
            var occupied = new List<Vector2>();
            foreach (Bubble b in bubbles) occupied.Add(b.rect.anchoredPosition);
            Vector2 center = ScreenToLayout(new Vector2(Screen.width, Screen.height) / 2f);
            PlaceRoom(r, FreeSpot(occupied, center, 0f), occupied);
            RefreshRoomList();
            RebuildLayout();
            ShowHint("Added <b>" + r.data.name + "</b>. Tap it to add a 360° photo.", 3f);
        }

        void OnDestroy()
        {
            if (layoutGridTexture != null) Destroy(layoutGridTexture);
            if (radialTexture != null) Destroy(radialTexture);
            if (currentTexture != null) Destroy(currentTexture);
            foreach (Room r in rooms) if (r.thumbnail != null) Destroy(r.thumbnail);
            foreach (Texture2D t in homeThumbs) if (t != null) Destroy(t);
            if (newProjectThumb != null) Destroy(newProjectThumb);
            if (sphereMaterial != null) Destroy(sphereMaterial);
        }
    }
}
