// 360 room viewer for interior designers.
// Setup: create an empty GameObject in the scene, add this component, press Play.
// Everything else (sphere, camera setup, menu, doors) is built in code at runtime.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Events;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;

namespace Viewer360
{
    public class Room
    {
        public string name;
        public string imagePath;   // copy of the picked image inside persistentDataPath
        public Texture2D thumbnail;
        public readonly List<Door> doors = new List<Door>();
    }

    public class Door
    {
        public Vector3 direction;  // unit vector from sphere center
        public Room target;
    }

    public class PanoramaViewer : MonoBehaviour
    {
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
        readonly List<Room> rooms = new List<Room>();
        Room currentRoom;
        Room pendingRoom;        // new room waiting for its forward door to be placed
        Room returnTargetRoom;   // room the return door should lead to
        Mode mode = Mode.Viewing;
        bool transitioning;

        // ---- scene objects ----
        Camera cam;
        Material sphereMaterial;
        Texture2D currentTexture;
        float yaw, pitch;

        // ---- input ----
        bool dragging;
        int dragFingerId = -1;
        Vector2 lastPointer;
        float lastPinchDistance;

        // ---- UI ----
        Canvas canvas;
        GraphicRaycaster raycaster;
        RectTransform safeArea;
        Rect appliedSafeArea;
        RectTransform doorLayer;
        GameObject menuButton;
        GameObject menuPanel;
        Button addButton;
        RectTransform roomListContent;
        GameObject reticle;
        GameObject placementBar;
        TextMeshProUGUI placementText;
        GameObject cancelButton;
        GameObject hintBox;
        TextMeshProUGUI hintText;
        float hintHideTime = -1f;
        GameObject emptyState;
        GameObject renameDialog;
        TMP_InputField renameInput;
        Room renamingRoom;
        Image fade;

        Sprite whiteSprite, roundedSprite, doorSprite;
        readonly List<(Door door, RectTransform marker, Button button)> markers =
            new List<(Door, RectTransform, Button)>();
        readonly List<RaycastResult> raycastResults = new List<RaycastResult>();

        static readonly Color PanelColor = new Color(0.08f, 0.09f, 0.11f, 0.94f);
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
            RefreshUI();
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
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = sphereMaterial;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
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
            if (!transitioning) HandleInput();
            cam.transform.rotation = Quaternion.Euler(pitch, yaw, 0f);

            if (hintHideTime > 0f && Time.unscaledTime > hintHideTime)
            {
                hintHideTime = -1f;
                hintBox.SetActive(false);
            }
        }

        void LateUpdate()
        {
            foreach (var m in markers)
            {
                Vector3 world = transform.position + m.door.direction * sphereRadius * 0.9f;
                Vector3 screen = cam.WorldToScreenPoint(world);
                bool visible = screen.z > 0f;
                if (m.marker.gameObject.activeSelf != visible) m.marker.gameObject.SetActive(visible);
                if (!visible) continue;
                RectTransformUtility.ScreenPointToLocalPointInRectangle(doorLayer, screen, null, out Vector2 local);
                m.marker.anchoredPosition = local;
                m.button.interactable = mode == Mode.Viewing && !transitioning;
            }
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
                bool startedOverUI = IsOverOwnUI(a.position) || IsOverOwnUI(b.position);
                if (lastPinchDistance > 0f && !startedOverUI)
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
        // Room flow
        // =====================================================================

        void OnAddPressed()
        {
            if (mode != Mode.Viewing || transitioning) return;
            if (NativeFilePicker.IsFilePickerBusy()) return;
            SetMenuOpen(false);

            string fileType = Application.platform == RuntimePlatform.IPhonePlayer ? "public.image" : "image/*";
            NativeFilePicker.PickFile(path =>
            {
                if (string.IsNullOrEmpty(path)) return;
                Room room = CreateRoomFromFile(path);
                if (room == null) { ShowHint("Could not open that image. Try a JPG or PNG.", 4f); return; }

                if (currentRoom == null)
                {
                    // First room: just show it.
                    rooms.Add(room);
                    StartCoroutine(EnterRoom(room, null));
                }
                else
                {
                    // Next rooms: first place the door in the current room.
                    pendingRoom = room;
                    mode = Mode.PlacingForwardDoor;
                    placementText.text = $"Drag to move the photo until the door icon sits on the door to <b>{room.name}</b>, then tap Place door.";
                    hintBox.SetActive(false);
                    RefreshUI();
                }
            }, fileType);
        }

        void OnPlaceDoorPressed()
        {
            Vector3 dir = cam.transform.forward.normalized;

            if (mode == Mode.PlacingForwardDoor && pendingRoom != null)
            {
                Room newRoom = pendingRoom;
                pendingRoom = null;
                rooms.Add(newRoom);
                currentRoom.doors.Add(new Door { direction = dir, target = newRoom });
                mode = Mode.Viewing;
                RebuildMarkers();
                RefreshRoomList();
                RefreshUI();
                ShowHint($"Tap the door to go to <b>{newRoom.name}</b>.", -1f);
            }
            else if (mode == Mode.PlacingReturnDoor && returnTargetRoom != null)
            {
                currentRoom.doors.Add(new Door { direction = dir, target = returnTargetRoom });
                returnTargetRoom = null;
                mode = Mode.Viewing;
                RebuildMarkers();
                RefreshUI();
                ShowHint("Door saved. Drag to look around.", 3f);
            }
        }

        void OnCancelPlacementPressed()
        {
            if (mode != Mode.PlacingForwardDoor) return;
            DeleteRoomData(pendingRoom);
            pendingRoom = null;
            mode = Mode.Viewing;
            RefreshUI();
        }

        void GoThroughDoor(Door door)
        {
            if (mode != Mode.Viewing || transitioning) return;
            StartCoroutine(EnterRoom(door.target, currentRoom));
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

            Texture2D tex = LoadTexture(room.imagePath, Mathf.Min(maxTextureSize, SystemInfo.maxTextureSize));
            if (tex == null)
            {
                ShowHint($"Could not load {room.name}.", 4f);
            }
            else
            {
                if (currentTexture != null) Destroy(currentTexture);
                currentTexture = tex;
                sphereMaterial.mainTexture = tex;
                if (sphereMaterial.HasProperty("_BaseMap")) sphereMaterial.SetTexture("_BaseMap", tex);
                currentRoom = room;
            }

            pitch = 0f;
            if (cameFrom == null) yaw = 0f; // jumping from the list starts facing forward
            cam.fieldOfView = defaultFov;
            hintBox.SetActive(false);

            // Came through a door and the new room has no way back yet: place the return door now.
            if (cameFrom != null && currentRoom == room && !room.doors.Exists(d => d.target == cameFrom))
            {
                returnTargetRoom = cameFrom;
                mode = Mode.PlacingReturnDoor;
                placementText.text = $"Now place the door back to <b>{cameFrom.name}</b>: drag until the door icon sits on it, then tap Place door.";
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

        Room CreateRoomFromFile(string pickedPath)
        {
            try
            {
                string dir = Path.Combine(Application.persistentDataPath, "Rooms");
                Directory.CreateDirectory(dir);
                string ext = Path.GetExtension(pickedPath);
                if (string.IsNullOrEmpty(ext)) ext = ".jpg";
                string copy = Path.Combine(dir, Guid.NewGuid().ToString("N") + ext);
                File.Copy(pickedPath, copy, true);

                // Load once at small size just to make the thumbnail, then free it.
                Texture2D full = LoadTexture(copy, 2048);
                if (full == null) { File.Delete(copy); return null; }
                Texture2D thumb = Resize(full, 320, 160, false);
                Destroy(full);

                return new Room
                {
                    name = "Room " + (rooms.Count + 1),
                    imagePath = copy,
                    thumbnail = thumb,
                };
            }
            catch (Exception e)
            {
                Debug.LogError("[PanoramaViewer] Failed to import image: " + e);
                return null;
            }
        }

        void DeleteRoomData(Room room)
        {
            if (room == null) return;
            if (room.thumbnail != null) Destroy(room.thumbnail);
            try { if (File.Exists(room.imagePath)) File.Delete(room.imagePath); } catch { /* ignore */ }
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
                Texture2D small = Resize(tex, Mathf.RoundToInt(tex.width * scale), Mathf.RoundToInt(tex.height * scale), true);
                Destroy(tex);
                tex = small;
            }

            tex.wrapModeU = TextureWrapMode.Repeat;
            tex.wrapModeV = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Trilinear;
            tex.anisoLevel = 4;
            return tex;
        }

        static Texture2D Resize(Texture2D source, int width, int height, bool mipmaps)
        {
            var rt = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            rt.filterMode = FilterMode.Bilinear;
            var previous = RenderTexture.active;
            Graphics.Blit(source, rt);
            RenderTexture.active = rt;
            var result = new Texture2D(width, height, TextureFormat.RGBA32, mipmaps);
            result.ReadPixels(new Rect(0, 0, width, height), 0, 0);
            result.Apply(mipmaps);
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(rt);
            return result;
        }

        // =====================================================================
        // UI
        // =====================================================================

        void RefreshUI()
        {
            bool placing = mode != Mode.Viewing;
            menuButton.SetActive(!placing);
            if (placing) SetMenuOpen(false);
            reticle.SetActive(placing);
            placementBar.SetActive(placing);
            cancelButton.SetActive(mode == Mode.PlacingForwardDoor);
            emptyState.SetActive(rooms.Count == 0 && pendingRoom == null);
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

        void RebuildMarkers()
        {
            foreach (var m in markers) Destroy(m.marker.gameObject);
            markers.Clear();
            if (currentRoom == null) return;

            foreach (Door door in currentRoom.doors)
            {
                var rt = NewRect("Door → " + door.target.name, doorLayer);
                rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0.5f);
                rt.sizeDelta = new Vector2(150, 150);
                var img = rt.gameObject.AddComponent<Image>();
                img.sprite = doorSprite;
                var button = rt.gameObject.AddComponent<Button>();
                button.targetGraphic = img;
                Door captured = door;
                button.onClick.AddListener(() => GoThroughDoor(captured));

                var label = NewText(rt, door.target.name, 30, TextAlignmentOptions.Center);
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

                markers.Add((door, rt, button));
            }
        }

        void RefreshRoomList()
        {
            if (roomListContent == null) return;
            for (int i = roomListContent.childCount - 1; i >= 0; i--)
                Destroy(roomListContent.GetChild(i).gameObject);

            addButton.interactable = mode == Mode.Viewing;

            if (rooms.Count == 0)
            {
                var empty = NewText(roomListContent, "No rooms yet. Tap Add to import a 360° photo.", 32, TextAlignmentOptions.Center);
                empty.color = new Color(1, 1, 1, 0.6f);
                empty.gameObject.AddComponent<LayoutElement>().preferredHeight = 140;
                return;
            }

            foreach (Room room in rooms)
            {
                Room captured = room;
                var row = NewRect(room.name, roomListContent);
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

                var label = NewText(row, room.name, 38, TextAlignmentOptions.MidlineLeft);
                label.raycastTarget = false;
                var lrt = label.rectTransform;
                lrt.anchorMin = new Vector2(0, 0);
                lrt.anchorMax = new Vector2(1, 1);
                lrt.offsetMin = new Vector2(275, 0);
                lrt.offsetMax = new Vector2(-150, 0);

                var edit = MakeButton(row, "Edit", new Color(0, 0, 0, 0.35f), () => OpenRenameDialog(captured));
                edit.GetComponentInChildren<TextMeshProUGUI>().fontSize = 32;
                var ert = (RectTransform)edit.transform;
                ert.anchorMin = ert.anchorMax = new Vector2(1, 0.5f);
                ert.pivot = new Vector2(1, 0.5f);
                ert.sizeDelta = new Vector2(120, 90);
                ert.anchoredPosition = new Vector2(-15, 0);
            }
        }

        // =====================================================================
        // Rename
        // =====================================================================

        void OpenRenameDialog(Room room)
        {
            renamingRoom = room;
            renameDialog.SetActive(true);
            renameInput.text = room.name;
            renameInput.Select();
            renameInput.ActivateInputField();
        }

        void SaveRename()
        {
            if (renamingRoom != null)
            {
                string newName = renameInput.text.Trim();
                if (newName.Length > 0) renamingRoom.name = newName;
            }
            CloseRenameDialog();
            RefreshRoomList();
            RebuildMarkers(); // door labels show room names
        }

        void CloseRenameDialog()
        {
            renamingRoom = null;
            renameInput.DeactivateInputField();
            renameDialog.SetActive(false);
        }

        void BuildUI()
        {
            var canvasGo = new GameObject("Viewer UI");
            canvasGo.transform.SetParent(transform, false);
            canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 100;
            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1080, 1920);
            scaler.matchWidthOrHeight = 0.5f;
            raycaster = canvasGo.AddComponent<GraphicRaycaster>();
            var root = (RectTransform)canvasGo.transform;

            // Door markers live on a full-screen layer under everything else.
            doorLayer = NewRect("Doors", root);
            Stretch(doorLayer);

            safeArea = NewRect("Safe Area", root);
            Stretch(safeArea);

            // --- Menu button (top right) ---
            var menuRt = NewRect("Menu Button", safeArea);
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
            var panel = NewRect("Menu Panel", safeArea);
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

            var title = NewText(panel, "Rooms", 46, TextAlignmentOptions.MidlineLeft);
            title.fontStyle = FontStyles.Bold;
            var titleRt = title.rectTransform;
            titleRt.anchorMin = new Vector2(0, 1);
            titleRt.anchorMax = new Vector2(1, 1);
            titleRt.pivot = new Vector2(0.5f, 1);
            titleRt.offsetMin = new Vector2(30, -100);
            titleRt.offsetMax = new Vector2(-30, -20);

            addButton = MakeButton(panel, "+  Add room", AccentColor, OnAddPressed);
            var addRt = (RectTransform)addButton.transform;
            addRt.anchorMin = new Vector2(0, 1);
            addRt.anchorMax = new Vector2(1, 1);
            addRt.pivot = new Vector2(0.5f, 1);
            addRt.offsetMin = new Vector2(25, -225);
            addRt.offsetMax = new Vector2(-25, -110);

            // Scrollable room list
            var scrollRt = NewRect("Room List", panel);
            scrollRt.anchorMin = new Vector2(0, 0);
            scrollRt.anchorMax = new Vector2(1, 1);
            scrollRt.offsetMin = new Vector2(25, 25);
            scrollRt.offsetMax = new Vector2(-25, -250);
            var scrollImg = scrollRt.gameObject.AddComponent<Image>();
            scrollImg.color = new Color(0, 0, 0, 0.001f); // catches drags so the list scrolls
            var scroll = scrollRt.gameObject.AddComponent<ScrollRect>();
            scroll.horizontal = false;
            scroll.movementType = ScrollRect.MovementType.Clamped;
            var viewport = NewRect("Viewport", scrollRt);
            Stretch(viewport);
            viewport.gameObject.AddComponent<RectMask2D>();
            roomListContent = NewRect("Content", viewport);
            roomListContent.anchorMin = new Vector2(0, 1);
            roomListContent.anchorMax = new Vector2(1, 1);
            roomListContent.pivot = new Vector2(0.5f, 1);
            roomListContent.sizeDelta = Vector2.zero;
            var vlg = roomListContent.gameObject.AddComponent<VerticalLayoutGroup>();
            vlg.spacing = 16;
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;
            roomListContent.gameObject.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            scroll.viewport = viewport;
            scroll.content = roomListContent;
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
            var bar2 = NewRect("Placement Bar", safeArea);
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
            ptRt.pivot = new Vector2(0.5f, 1);
            ptRt.offsetMin = new Vector2(30, -190);
            ptRt.offsetMax = new Vector2(-30, -20);

            var place = MakeButton(bar2, "Place door", AccentColor, OnPlaceDoorPressed);
            var placeRt = (RectTransform)place.transform;
            placeRt.anchorMin = new Vector2(0.5f, 0);
            placeRt.anchorMax = new Vector2(1, 0);
            placeRt.pivot = new Vector2(0.5f, 0);
            placeRt.offsetMin = new Vector2(10, 30);
            placeRt.offsetMax = new Vector2(-30, 150);

            var cancel = MakeButton(bar2, "Cancel", DangerColor, OnCancelPlacementPressed);
            var cancelRt = (RectTransform)cancel.transform;
            cancelRt.anchorMin = new Vector2(0, 0);
            cancelRt.anchorMax = new Vector2(0.5f, 0);
            cancelRt.pivot = new Vector2(0.5f, 0);
            cancelRt.offsetMin = new Vector2(30, 30);
            cancelRt.offsetMax = new Vector2(-10, 150);
            cancelButton = cancel.gameObject;

            // --- Hint box (top center) ---
            var hint = NewRect("Hint", safeArea);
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

            // --- Empty state ---
            var empty = NewText(safeArea, "Open the menu (top right) and tap <b>Add room</b> to import your first 360° photo.", 42, TextAlignmentOptions.Center);
            empty.raycastTarget = false;
            var emptyRt = empty.rectTransform;
            emptyRt.anchorMin = emptyRt.anchorMax = new Vector2(0.5f, 0.5f);
            emptyRt.sizeDelta = new Vector2(800, 300);
            emptyState = empty.gameObject;

            BuildRenameDialog(root);

            // --- Fade overlay (on top of everything) ---
            var fadeRt = NewRect("Fade", root);
            Stretch(fadeRt);
            fade = fadeRt.gameObject.AddComponent<Image>();
            fade.color = new Color(0, 0, 0, 0);
            fade.raycastTarget = false;
        }

        void BuildRenameDialog(RectTransform root)
        {
            // Full-screen dim layer: blocks taps and drags behind the dialog.
            var dim = NewRect("Rename Dialog", root);
            Stretch(dim);
            dim.gameObject.SetActive(false); // build inactive so the input field initialises after setup
            var dimImg = dim.gameObject.AddComponent<Image>();
            dimImg.color = new Color(0, 0, 0, 0.6f);
            renameDialog = dim.gameObject;

            var box = NewRect("Box", dim);
            box.anchorMin = box.anchorMax = new Vector2(0.5f, 0.65f);
            box.sizeDelta = new Vector2(900, 470);
            var boxImg = box.gameObject.AddComponent<Image>();
            boxImg.sprite = roundedSprite;
            boxImg.type = Image.Type.Sliced;
            boxImg.color = PanelColor;

            var title = NewText(box, "Room name", 44, TextAlignmentOptions.MidlineLeft);
            title.fontStyle = FontStyles.Bold;
            var titleRt = title.rectTransform;
            titleRt.anchorMin = new Vector2(0, 1);
            titleRt.anchorMax = new Vector2(1, 1);
            titleRt.offsetMin = new Vector2(40, -110);
            titleRt.offsetMax = new Vector2(-40, -30);

            // Input field
            var inputRt = NewRect("Name Input", box);
            inputRt.anchorMin = new Vector2(0, 1);
            inputRt.anchorMax = new Vector2(1, 1);
            inputRt.offsetMin = new Vector2(40, -250);
            inputRt.offsetMax = new Vector2(-40, -130);
            var inputBg = inputRt.gameObject.AddComponent<Image>();
            inputBg.sprite = roundedSprite;
            inputBg.type = Image.Type.Sliced;
            inputBg.color = new Color(1, 1, 1, 0.12f);

            var textArea = NewRect("Text Area", inputRt);
            Stretch(textArea);
            textArea.offsetMin = new Vector2(25, 10);
            textArea.offsetMax = new Vector2(-25, -10);
            textArea.gameObject.AddComponent<RectMask2D>();

            var placeholder = NewText(textArea, "Type a name", 42, TextAlignmentOptions.MidlineLeft);
            placeholder.color = new Color(1, 1, 1, 0.4f);
            placeholder.textWrappingMode = TextWrappingModes.NoWrap;
            placeholder.raycastTarget = false;
            Stretch(placeholder.rectTransform);

            var inputText = NewText(textArea, "", 42, TextAlignmentOptions.MidlineLeft);
            inputText.textWrappingMode = TextWrappingModes.NoWrap;
            inputText.overflowMode = TextOverflowModes.Overflow;
            Stretch(inputText.rectTransform);

            renameInput = inputRt.gameObject.AddComponent<TMP_InputField>();
            renameInput.textViewport = textArea;
            renameInput.textComponent = inputText;
            renameInput.placeholder = placeholder;
            renameInput.targetGraphic = inputBg;
            renameInput.fontAsset = inputText.font;
            renameInput.pointSize = 42;
            renameInput.characterLimit = 40;
            renameInput.lineType = TMP_InputField.LineType.SingleLine;
            renameInput.caretWidth = 3;
            renameInput.customCaretColor = true;
            renameInput.caretColor = Color.white;
            renameInput.selectionColor = new Color(AccentColor.r, AccentColor.g, AccentColor.b, 0.5f);
            renameInput.onSubmit.AddListener(_ => SaveRename());

            // Buttons
            var cancel = MakeButton(box, "Cancel", NeutralColor, CloseRenameDialog);
            var cancelRt = (RectTransform)cancel.transform;
            cancelRt.anchorMin = new Vector2(0, 0);
            cancelRt.anchorMax = new Vector2(0.5f, 0);
            cancelRt.pivot = new Vector2(0.5f, 0);
            cancelRt.offsetMin = new Vector2(40, 40);
            cancelRt.offsetMax = new Vector2(-10, 160);

            var save = MakeButton(box, "Save", AccentColor, SaveRename);
            var saveRt = (RectTransform)save.transform;
            saveRt.anchorMin = new Vector2(0.5f, 0);
            saveRt.anchorMax = new Vector2(1, 0);
            saveRt.pivot = new Vector2(0.5f, 0);
            saveRt.offsetMin = new Vector2(10, 40);
            saveRt.offsetMax = new Vector2(-40, 160);
        }

        void UpdateSafeArea()
        {
            Rect area = Screen.safeArea;
            if (area == appliedSafeArea || Screen.width == 0 || Screen.height == 0) return;
            appliedSafeArea = area;
            safeArea.anchorMin = new Vector2(area.xMin / Screen.width, area.yMin / Screen.height);
            safeArea.anchorMax = new Vector2(area.xMax / Screen.width, area.yMax / Screen.height);
            safeArea.offsetMin = safeArea.offsetMax = Vector2.zero;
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
            btn.onClick.AddListener(onClick);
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
            var ring = new Color(1f, 1f, 1f, 1f);
            var bgCol = new Color(0.06f, 0.07f, 0.09f, 0.75f);
            for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                var p = new Vector2(x + 0.5f, y + 0.5f);
                float dist = Vector2.Distance(p, c);
                Color col = Color.clear;
                if (dist < 124f) col = dist > 114f ? ring : bgCol;
                // Door frame
                if (x >= 82 && x < 174 && y >= 50 && y < 206) col = ring;
                // Door panel
                if (x >= 94 && x < 162 && y >= 50 && y < 194) col = AccentColor;
                // Knob
                if (Vector2.Distance(p, new Vector2(148, 122)) < 8f) col = ring;
                // Soft edge of the circle
                if (dist >= 124f) col = new Color(1f, 1f, 1f, Mathf.Clamp01(125f - dist));
                door.SetPixel(x, y, col);
            }
            door.Apply(true);
            doorSprite = Sprite.Create(door, new Rect(0, 0, S, S), new Vector2(0.5f, 0.5f));
        }

        void OnDestroy()
        {
            if (currentTexture != null) Destroy(currentTexture);
            foreach (var r in rooms) if (r.thumbnail != null) Destroy(r.thumbnail);
            if (sphereMaterial != null) Destroy(sphereMaterial);
        }
    }
}
