using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.Collections;
using UnityEngine;
using UnityEngine.UI;
using Mediapipe;
using Mediapipe.Tasks.Core;
using Mediapipe.Tasks.Vision.Core;
using Mediapipe.Tasks.Vision.HandLandmarker;
using Mediapipe.Unity;
using Color = UnityEngine.Color;
using Rect = UnityEngine.Rect;
using Debug = UnityEngine.Debug;

namespace ARMonsterHunter
{
    /// <summary>
    /// Dữ liệu một bàn tay sau khi lọc mượt (21 landmark chuẩn MediaPipe).
    /// Tọa độ X, Y chuẩn hóa theo màn hình Unity: (0,0) = góc dưới-trái, (1,1) = góc trên-phải (đã lật gương).
    /// </summary>
    public class TrackedHandData
    {
        public bool isTracked;
        public bool isLeft;
        public bool isSimulated;
        public float lastSeenTime;
        public float handScale;      // |landmark[0] - landmark[9]| theo không gian màn hình 2D
        public Vector3 palmCenter;   // Tâm lòng bàn tay (TB các điểm 0, 5, 9, 13, 17)
        public readonly Vector3[] landmarks = new Vector3[21];

        // Nội bộ dùng cho nội suy giữa các frame camera
        internal readonly Vector3[] targetLandmarks = new Vector3[21];
        internal readonly OneEuroFilter3D[] filters = new OneEuroFilter3D[21];

        public TrackedHandData()
        {
            for (int i = 0; i < 21; i++)
            {
                filters[i] = new OneEuroFilter3D(minCutoff: 1.5f, beta: 0.05f, dCutoff: 1.0f);
            }
        }

        public void Reset()
        {
            isTracked = false;
            isSimulated = false;
            handScale = 0f;
            palmCenter = Vector3.zero;
            for (int i = 0; i < 21; i++)
            {
                landmarks[i] = Vector3.zero;
                targetLandmarks[i] = Vector3.zero;
                filters[i].Reset();
            }
        }
    }

    /// <summary>
    /// Bộ lọc One Euro Filter cho tín hiệu 1D giúp giảm rung tay nhưng vẫn phản hồi nhanh khi vung tay.
    /// </summary>
    public class OneEuroFilter
    {
        private float minCutoff;
        private float beta;
        private float dCutoff;
        private bool hasPrev;
        private float prevX;
        private float prevDx;
        private float prevTime;

        public OneEuroFilter(float minCutoff = 1.5f, float beta = 0.05f, float dCutoff = 1.0f)
        {
            this.minCutoff = minCutoff;
            this.beta = beta;
            this.dCutoff = dCutoff;
        }

        public void Reset()
        {
            hasPrev = false;
            prevX = 0f;
            prevDx = 0f;
            prevTime = 0f;
        }

        private static float Alpha(float cutoff, float dt)
        {
            float tau = 1.0f / (2.0f * Mathf.PI * Mathf.Max(0.0001f, cutoff));
            return 1.0f / (1.0f + tau / Mathf.Max(0.0001f, dt));
        }

        public float Filter(float x, float timestamp)
        {
            if (!hasPrev)
            {
                hasPrev = true;
                prevX = x;
                prevDx = 0f;
                prevTime = timestamp;
                return x;
            }

            float dt = Mathf.Max(0.0001f, timestamp - prevTime);
            float dx = (x - prevX) / dt;
            float aD = Alpha(dCutoff, dt);
            float edx = aD * dx + (1f - aD) * prevDx;

            float cutoff = minCutoff + beta * Mathf.Abs(edx);
            float a = Alpha(cutoff, dt);
            float filtered = a * x + (1f - a) * prevX;

            prevX = filtered;
            prevDx = edx;
            prevTime = timestamp;
            return filtered;
        }
    }

    /// <summary>
    /// Bộ lọc One Euro Filter 3D cho từng landmark (X, Y, Z).
    /// </summary>
    public class OneEuroFilter3D
    {
        private readonly OneEuroFilter fx;
        private readonly OneEuroFilter fy;
        private readonly OneEuroFilter fz;

        public OneEuroFilter3D(float minCutoff = 1.5f, float beta = 0.05f, float dCutoff = 1.0f)
        {
            fx = new OneEuroFilter(minCutoff, beta, dCutoff);
            fy = new OneEuroFilter(minCutoff, beta, dCutoff);
            fz = new OneEuroFilter(minCutoff, beta, dCutoff);
        }

        public void Reset()
        {
            fx.Reset();
            fy.Reset();
            fz.Reset();
        }

        public Vector3 Filter(Vector3 v, float timestamp)
        {
            return new Vector3(
                fx.Filter(v.x, timestamp),
                fy.Filter(v.y, timestamp),
                fz.Filter(v.z, timestamp)
            );
        }
    }

    /// <summary>
    /// BƯỚC 1: Quản lý camera trước (luôn mirror), MediaPipe Hand Landmarker (2 tay, GPU -> fallback CPU),
    /// One Euro Filter, vẽ khung xương debug và chế độ giả lập bằng chuột/bàn phím trong Editor.
    /// </summary>
    public class HandTracker : MonoBehaviour
    {
        public static HandTracker Instance { get; private set; }

        [Header("Cấu hình Camera & MediaPipe")]
        public int requestedWidth = 640;
        public int requestedHeight = 480;
        public int requestedFps = 30;
        public bool debugSkeleton = false;
        public bool simulateWithMouse = false;

        [Header("Nội suy giữa các lần detect")]
        [Range(5f, 40f)]
        public float renderInterpolationSpeed = 24f;

        // Trạng thái công khai để GestureController & GameManager đọc
        public readonly TrackedHandData[] Hands = new TrackedHandData[2]
        {
            new TrackedHandData(),
            new TrackedHandData()
        };

        /// <summary>Tay chính ưu tiên (tay đầu tiên đang được track).</summary>
        public TrackedHandData PrimaryHand
        {
            get
            {
                if (Hands[0].isTracked) return Hands[0];
                if (Hands[1].isTracked) return Hands[1];
                return null;
            }
        }

        public bool IsCameraReady { get; private set; }
        public bool IsCurrentCameraFront { get; private set; } = true;
        public string StatusMessage { get; private set; } = "Đang khởi tạo camera...";
        public string ActiveDelegateName { get; private set; } = "Chưa khởi tạo";
        public string StartupHint => "Ngồi/đứng cách camera 50–80cm, để thấy cả hai tay, đủ ánh sáng";

        // Camera & UI nền
        private WebCamTexture webCam;
        private WebCamDevice[] devices;
        private int currentDeviceIndex = -1;
        private Canvas bgCanvas;
        private RawImage bgRawImage;
        private Text statusOverlayText;
        private Camera mainCam;

        // MediaPipe
        private HandLandmarker handLandmarker;
        private HandLandmarkerResult mpResult = default;
        private Stopwatch stopwatch;
        private Texture2D inputTex;
        private Color32[] pixelBuffer;
        private int procWidth;
        private int procHeight;
        private bool mpInitialized;
        private bool mpFailed;
        private float lastDetectTime;
        private float visibleScaleX = 1f;
        private float visibleScaleY = 1f;

        // Debug Skeleton (dùng LineRenderer pool, không cấp phát mỗi frame)
        private Transform debugRoot;
        private readonly LineRenderer[,] boneLines = new LineRenderer[2, 21];
        private readonly Transform[,] jointDots = new Transform[2, 21];
        private Material debugLineMat;
        private Material debugJointMat;

        // Danh sách 21 đoạn nối xương chuẩn MediaPipe Hand
        private static readonly int[,] HandConnections = new int[21, 2]
        {
            {0, 1}, {1, 2}, {2, 3}, {3, 4},       // Ngón cái
            {0, 5}, {5, 6}, {6, 7}, {7, 8},       // Ngón trỏ
            {0, 9}, {9, 10}, {10, 11}, {11, 12},  // Ngón giữa
            {0, 13}, {13, 14}, {14, 15}, {15, 16},// Ngón áp út
            {0, 17}, {17, 18}, {18, 19}, {19, 20},// Ngón út
            {5, 9}                                // Nối ngang lòng bàn tay
        };

        /// <summary>
        /// Tự khởi chạy khi bấm Play kể cả trên scene rỗng (nếu GameManager chưa tạo).
        /// </summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void AutoBootstrapStandalone()
        {
            if (FindFirstObjectByType<HandTracker>() != null) return;

            var go = new GameObject("HandTracker");
            go.AddComponent<HandTracker>();
        }

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            DontDestroyOnLoad(gameObject);

            EnsureCameraAndBackgroundCanvas();
            BuildDebugSkeletonPool();
        }

        private IEnumerator Start()
        {
            stopwatch = Stopwatch.StartNew();

            // 1. Xin quyền Camera trên Android nếu cần
            yield return RequestCameraPermissionCoroutine();

            // 2. Mở camera trước (hoặc fallback chế độ chuột nếu không có camera)
            yield return StartFrontCameraCoroutine();

            // 3. Khởi tạo MediaPipe Hand Landmarker (GPU -> fallback CPU)
            yield return InitMediaPipeCoroutine();
        }

        private void Update()
        {
            // Phím tắt test trong Editor / Windows
            if (Input.GetKeyDown(KeyCode.C))
            {
                SwitchCamera();
            }
            if (Input.GetKeyDown(KeyCode.D))
            {
                SetDebugVisible(!debugSkeleton);
            }
            if (Input.GetKeyDown(KeyCode.M))
            {
                simulateWithMouse = !simulateWithMouse;
                StatusMessage = simulateWithMouse ? "Chế độ giả lập chuột (M để tắt)" : StartupHint;
            }

            if (IsCameraReady && webCam != null)
            {
                UpdateBackgroundTransformAndAspect();
            }

            // Chạy detection theo frame camera, hoặc giả lập bằng chuột
            if (simulateWithMouse || !IsCameraReady || !mpInitialized)
            {
                if (simulateWithMouse || !IsCameraReady)
                {
                    UpdateSimulatedMouseHand();
                }
            }
            else if (webCam != null && webCam.isPlaying && webCam.didUpdateThisFrame)
            {
                DetectCameraFrame();
            }

            // Render interpolation: nội suy mượt vị trí tay giữa các lần detect
            InterpolateHandsForRender();
            UpdateDebugSkeletonVisuals();
            UpdateStandaloneStatusText();
        }

        private void OnDestroy()
        {
            if (webCam != null)
            {
                webCam.Stop();
                Destroy(webCam);
                webCam = null;
            }

            handLandmarker?.Close();
            handLandmarker = null;

            if (inputTex != null)
            {
                Destroy(inputTex);
                inputTex = null;
            }
        }

        /// <summary>
        /// Cho phép GameManager điều chỉnh độ phân giải input khi FPS thấp (< 24 FPS).
        /// </summary>
        public void SetDetectionResolution(int width, int height)
        {
            if (width == procWidth && height == procHeight) return;
            procWidth = Mathf.Clamp(width, 160, 1280);
            procHeight = Mathf.Clamp(height, 120, 720);
            RecreateProcessingBuffers(procWidth, procHeight);
        }

        public void SetDebugVisible(bool visible)
        {
            debugSkeleton = visible;
            if (debugRoot != null) debugRoot.gameObject.SetActive(visible);
        }

        /// <summary>
        /// Đổi sang camera tiếp theo (dùng cho phím C hoặc nút trong Menu).
        /// </summary>
        public void SwitchCamera()
        {
            if (devices == null || devices.Length <= 1)
            {
                StatusMessage = "Chỉ có 1 camera trên thiết bị.";
                return;
            }

            currentDeviceIndex = (currentDeviceIndex + 1) % devices.Length;
            StopAllCoroutines();
            StartCoroutine(StartCameraByIndexCoroutine(currentDeviceIndex));
        }

        #region Khởi tạo Camera & UI nền

        private void EnsureCameraAndBackgroundCanvas()
        {
            mainCam = Camera.main;
            if (mainCam == null)
            {
                var camGo = new GameObject("Main Camera");
                camGo.tag = "MainCamera";
                mainCam = camGo.AddComponent<Camera>();
                mainCam.clearFlags = CameraClearFlags.SolidColor;
                mainCam.backgroundColor = new Color(0.06f, 0.08f, 0.12f, 1f);
                mainCam.orthographic = false;
                mainCam.fieldOfView = 60f;
                mainCam.nearClipPlane = 0.1f;
                mainCam.farClipPlane = 100f;
                camGo.transform.position = new Vector3(0f, 1.2f, 0f);
            }

            // Tạo Canvas nền nằm phía sau mọi object 3D (RenderMode.ScreenSpaceCamera, planeDistance xa)
            var canvasGo = new GameObject("CameraBackgroundCanvas");
            canvasGo.transform.SetParent(transform, false);
            bgCanvas = canvasGo.AddComponent<Canvas>();
            bgCanvas.renderMode = RenderMode.ScreenSpaceCamera;
            bgCanvas.worldCamera = mainCam;
            bgCanvas.planeDistance = 80f; // Đặt phía sau quái (quái spawn ở z=25..30)
            bgCanvas.sortingOrder = -100;

            var rawGo = new GameObject("WebcamFeed");
            rawGo.transform.SetParent(canvasGo.transform, false);
            bgRawImage = rawGo.AddComponent<RawImage>();
            bgRawImage.color = Color.white;
            bgRawImage.raycastTarget = false;

            // Chỉ hiện status text nhỏ ở góc trên khi chạy độc lập BƯỚC 1 (GameManager sẽ quản lý HUD riêng ở BƯỚC 3)
            var txtGo = new GameObject("TrackerStatusText");
            txtGo.transform.SetParent(canvasGo.transform, false);
            statusOverlayText = txtGo.AddComponent<Text>();
            statusOverlayText.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            if (statusOverlayText.font == null)
                statusOverlayText.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
            statusOverlayText.fontSize = 20;
            statusOverlayText.color = Color.yellow;
            statusOverlayText.alignment = TextAnchor.UpperLeft;
            statusOverlayText.raycastTarget = false;

            var rt = statusOverlayText.rectTransform;
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(1f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = new Vector2(0f, -12f);
            rt.sizeDelta = new Vector2(-24f, 80f);
        }

        private IEnumerator RequestCameraPermissionCoroutine()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (!UnityEngine.Android.Permission.HasUserAuthorizedPermission(UnityEngine.Android.Permission.Camera))
            {
                StatusMessage = "Đang xin quyền truy cập camera...";
                UnityEngine.Android.Permission.RequestUserPermission(UnityEngine.Android.Permission.Camera);

                float waitTime = 0f;
                while (!UnityEngine.Android.Permission.HasUserAuthorizedPermission(UnityEngine.Android.Permission.Camera) && waitTime < 10f)
                {
                    waitTime += Time.unscaledDeltaTime;
                    yield return null;
                }

                if (!UnityEngine.Android.Permission.HasUserAuthorizedPermission(UnityEngine.Android.Permission.Camera))
                {
                    StatusMessage = "Bị từ chối quyền camera! Hãy cấp quyền trong Cài đặt.";
                    IsCameraReady = false;
                    simulateWithMouse = true;
                    yield break;
                }
            }
#else
            yield return null;
#endif
        }

        private IEnumerator StartFrontCameraCoroutine()
        {
            devices = WebCamTexture.devices;
            if (devices == null || devices.Length == 0)
            {
                StatusMessage = "Không tìm thấy camera. Đã bật chế độ giả lập chuột.";
                IsCameraReady = false;
                simulateWithMouse = true;
                yield break;
            }

            // Trên Android ưu tiên camera SAU (isFrontFacing == false) để quay xuống sàn nhà;
            // Trên Windows laptop ưu tiên camera TRƯỚC (isFrontFacing == true) hoặc webcam mặc định.
#if UNITY_ANDROID && !UNITY_EDITOR
            bool wantFront = false;
#else
            bool wantFront = true;
#endif
            currentDeviceIndex = 0;
            for (int i = 0; i < devices.Length; i++)
            {
                if (devices[i].isFrontFacing == wantFront)
                {
                    currentDeviceIndex = i;
                    break;
                }
            }

            yield return StartCameraByIndexCoroutine(currentDeviceIndex);
        }

        private IEnumerator StartCameraByIndexCoroutine(int index)
        {
            IsCameraReady = false;

            if (webCam != null)
            {
                webCam.Stop();
                Destroy(webCam);
                webCam = null;
            }

            string devName = devices[index].name;
            IsCurrentCameraFront = devices[index].isFrontFacing;
#if !UNITY_ANDROID || UNITY_EDITOR
            // Trên Windows laptop, webcam mặc định thường là cam trước dù một số driver không gắn cờ isFrontFacing
            IsCurrentCameraFront = true;
#endif
            StatusMessage = $"Đang mở camera: {devName}...";
            webCam = new WebCamTexture(devName, requestedWidth, requestedHeight, requestedFps);
            webCam.Play();

            // Chờ camera khởi động tối đa 4 giây (phát hiện lỗi camera bị app khác chiếm)
            float timeout = 4.0f;
            float elapsed = 0f;
            while (elapsed < timeout && (!webCam.isPlaying || webCam.width <= 16))
            {
                elapsed += Time.unscaledDeltaTime;
                yield return null;
            }

            if (!webCam.isPlaying || webCam.width <= 16)
            {
                StatusMessage = "Không thể mở camera (có thể đang bị ứng dụng khác chiếm). Bật giả lập chuột.";
                IsCameraReady = false;
                simulateWithMouse = true;
                yield break;
            }

            bgRawImage.texture = webCam;
            procWidth = webCam.width;
            procHeight = webCam.height;
            RecreateProcessingBuffers(procWidth, procHeight);

            IsCameraReady = true;
            simulateWithMouse = false;
            StatusMessage = StartupHint;
        }

        private void RecreateProcessingBuffers(int w, int h)
        {
            if (inputTex != null) Destroy(inputTex);
            inputTex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            pixelBuffer = new Color32[w * h];
        }

        /// <summary>
        /// Xử lý xoay (videoRotationAngle), lật dọc (videoVerticallyMirrored) trên Android,
        /// LUÔN lật gương ngang (mirror) và fit tỉ lệ màn hình không bị méo.
        /// </summary>
        private void UpdateBackgroundTransformAndAspect()
        {
            if (bgRawImage == null || webCam == null || webCam.width <= 16) return;

            int rotAngle = webCam.videoRotationAngle;
            bool vMirrored = webCam.videoVerticallyMirrored;

            // Xoay RectTransform theo góc của camera Android
            RectTransform rt = bgRawImage.rectTransform;
            rt.localEulerAngles = new Vector3(0f, 0f, -rotAngle);

            // UV rect: camera trước luôn mirror ngang (x=1, width=-1); camera sau không mirror (x=0, width=1)
            float uvX = IsCurrentCameraFront ? 1f : 0f;
            float uvW = IsCurrentCameraFront ? -1f : 1f;
            float uvY = vMirrored ? 1f : 0f;
            float uvH = vMirrored ? -1f : 1f;
            bgRawImage.uvRect = new Rect(uvX, uvY, uvW, uvH);

            // Tính tỉ lệ khung hình sau khi xoay (90/270 độ thì đổi rộng <-> cao)
            bool swapWH = (rotAngle == 90 || rotAngle == 270);
            float camW = swapWH ? webCam.height : webCam.width;
            float camH = swapWH ? webCam.width : webCam.height;
            float camAspect = camW / Mathf.Max(1f, camH);

            RectTransform canvasRt = bgCanvas.GetComponent<RectTransform>();
            float screenW = canvasRt.rect.width;
            float screenH = canvasRt.rect.height;
            if (screenW <= 1f || screenH <= 1f) return;

            float screenAspect = screenW / screenH;

            // EnvelopeParent: phủ kín màn hình mà không bị méo hình
            float fitW, fitH;
            if (screenAspect > camAspect)
            {
                fitW = screenW;
                fitH = screenW / camAspect;
                visibleScaleX = 1f;
                visibleScaleY = screenAspect / camAspect;
            }
            else
            {
                fitH = screenH;
                fitW = screenH * camAspect;
                visibleScaleX = camAspect / screenAspect;
                visibleScaleY = 1f;
            }

            if (swapWH)
            {
                rt.sizeDelta = new Vector2(fitH, fitW);
            }
            else
            {
                rt.sizeDelta = new Vector2(fitW, fitH);
            }
            rt.anchoredPosition = Vector2.zero;
        }

        #endregion

        #region Khởi tạo & Chạy MediaPipe Hand Landmarker

        private string resolvedModelPath = "hand_landmarker.task";

        private IEnumerator InitMediaPipeCoroutine()
        {
            StatusMessage = "Đang nạp model nhận diện bàn tay...";

#if UNITY_ANDROID && !UNITY_EDITOR
            // Trên Android APK, StreamingAssets nằm trong file nén nên dùng StreamingAssetsResourceManager để giải nén an toàn
            IResourceManager resourceManager = new StreamingAssetsResourceManager();
            yield return resourceManager.PrepareAssetAsync("hand_landmarker.task");
            resolvedModelPath = "hand_landmarker.task";
#else
            resolvedModelPath = System.IO.Path.Combine(Application.streamingAssetsPath, "hand_landmarker.task");
            yield return null;
#endif

            // Thử GPU trước, nếu lỗi (một số GPU Android/laptop không hỗ trợ delegate) thì fallback CPU
            bool created = TryCreateHandLandmarker(BaseOptions.Delegate.GPU);
            if (!created)
            {
                Debug.LogWarning("[HandTracker] GPU delegate thất bại, chuyển sang CPU delegate.");
                created = TryCreateHandLandmarker(BaseOptions.Delegate.CPU);
            }

            if (!created)
            {
                mpFailed = true;
                mpInitialized = false;
                StatusMessage = "Lỗi khởi tạo MediaPipe Hand Landmarker. Dùng chế độ giả lập chuột.";
                simulateWithMouse = true;
            }
            else
            {
                mpInitialized = true;
                StatusMessage = IsCameraReady ? StartupHint : StatusMessage;
            }
        }

        private bool TryCreateHandLandmarker(BaseOptions.Delegate delegateType)
        {
            try
            {
                var baseOptions = new BaseOptions(
                    delegateCase: delegateType,
                    modelAssetPath: resolvedModelPath
                );

                var options = new HandLandmarkerOptions(
                    baseOptions: baseOptions,
                    runningMode: RunningMode.VIDEO,
                    numHands: 2,
                    minHandDetectionConfidence: 0.5f,
                    minHandPresenceConfidence: 0.5f,
                    minTrackingConfidence: 0.5f
                );

                if (delegateType == BaseOptions.Delegate.GPU && GpuManager.GpuResources != null)
                {
                    handLandmarker = HandLandmarker.CreateFromOptions(options, GpuManager.GpuResources);
                }
                else
                {
                    handLandmarker = HandLandmarker.CreateFromOptions(options);
                }

                ActiveDelegateName = delegateType.ToString();
                return handLandmarker != null;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[HandTracker] Không tạo được HandLandmarker với {delegateType}: {ex.Message}");
                handLandmarker?.Close();
                handLandmarker = null;
                return false;
            }
        }

        private void DetectCameraFrame()
        {
            if (handLandmarker == null || mpFailed) return;

            // Lấy pixel từ WebCamTexture vào buffer cấp phát sẵn (không GC alloc)
            if (pixelBuffer == null || pixelBuffer.Length != webCam.width * webCam.height)
            {
                RecreateProcessingBuffers(webCam.width, webCam.height);
            }

            pixelBuffer = webCam.GetPixels32(pixelBuffer);
            inputTex.SetPixels32(pixelBuffer);
            inputTex.Apply(false);

            NativeArray<byte> rawBytes = inputTex.GetRawTextureData<byte>();
            using var mpImage = new Mediapipe.Image(
                ImageFormat.Types.Format.Srgba,
                inputTex.width,
                inputTex.height,
                inputTex.width * 4,
                rawBytes
            );

            // Xử lý góc xoay cho MediaPipe trên Android
            int rotation = webCam.videoRotationAngle;
            var imageOptions = new ImageProcessingOptions(rotationDegrees: rotation);
            long timestampMs = stopwatch.ElapsedMilliseconds;

            bool detected = handLandmarker.TryDetectForVideo(mpImage, timestampMs, imageOptions, ref mpResult);
            float now = Time.time;

            if (!detected || mpResult.handLandmarks == null || mpResult.handLandmarks.Count == 0)
            {
                // Giữ trạng thái mất dấu nếu quá 0.3s
                for (int h = 0; h < 2; h++)
                {
                    if (Hands[h].isTracked && now - Hands[h].lastSeenTime > 0.3f)
                    {
                        Hands[h].Reset();
                    }
                }
                return;
            }

            int count = Mathf.Min(2, mpResult.handLandmarks.Count);
            for (int h = 0; h < 2; h++)
            {
                if (h >= count)
                {
                    if (Hands[h].isTracked && now - Hands[h].lastSeenTime > 0.3f)
                    {
                        Hands[h].Reset();
                    }
                    continue;
                }

                var lmList = mpResult.handLandmarks[h].landmarks;
                if (lmList == null || lmList.Count < 21) continue;

                TrackedHandData hand = Hands[h];
                hand.isTracked = true;
                hand.isSimulated = false;
                hand.lastSeenTime = now;

                if (mpResult.handedness != null && h < mpResult.handedness.Count &&
                    mpResult.handedness[h].categories != null && mpResult.handedness[h].categories.Count > 0)
                {
                    // Do hình đã mirror nên nhãn Left/Right đảo ngược theo góc nhìn gương
                    string cat = mpResult.handedness[h].categories[0].categoryName;
                    hand.isLeft = cat == "Right";
                }

                for (int i = 0; i < 21; i++)
                {
                    var lm = lmList[i];
                    // Texture2D.GetPixels32() đọc từ dưới lên trên (bottom-up) nên lm.y đã cùng chiều Y của Unity Viewport (0=dưới, 1=trên).
                    // Camera trước lật gương ngang: mx = 1 - lm.x; camera sau giữ nguyên: mx = lm.x.
                    float mx = IsCurrentCameraFront ? (1f - lm.x) : lm.x;
                    float my = webCam.videoVerticallyMirrored ? (1f - lm.y) : lm.y;
                    float sx = (mx - 0.5f) * visibleScaleX + 0.5f;
                    float sy = (my - 0.5f) * visibleScaleY + 0.5f;
                    Vector3 rawPos = new Vector3(sx, sy, lm.z);

                    // Áp dụng One Euro Filter
                    hand.targetLandmarks[i] = hand.filters[i].Filter(rawPos, now);
                }
            }

            lastDetectTime = now;
        }

        #endregion

        #region Chế độ giả lập chuột/bàn phím & Nội suy Render

        private void UpdateSimulatedMouseHand()
        {
            float now = Time.time;
            TrackedHandData hand = Hands[0];
            hand.isTracked = true;
            hand.isSimulated = true;
            hand.isLeft = false;
            hand.lastSeenTime = now;
            Hands[1].Reset();

            Vector2 mouseVp = new Vector2(
                Mathf.Clamp01(Input.mousePosition.x / Mathf.Max(1f, Screen.width)),
                Mathf.Clamp01(Input.mousePosition.y / Mathf.Max(1f, Screen.height))
            );

            bool grabbing = Input.GetMouseButton(0);
            float spread = grabbing ? 0.035f : 0.12f; // Nắm -> openness < 0.9; Mở -> openness > 1.4

            // Đặt đầu ngón trỏ (8) đúng vị trí chuột, các khớp còn lại dựng khung tay tương đối
            Vector3 palm = new Vector3(mouseVp.x, Mathf.Clamp01(mouseVp.y - 0.08f), 0f);
            Vector3 wrist = palm + new Vector3(0f, -0.07f, 0f);

            hand.targetLandmarks[0] = wrist;
            hand.targetLandmarks[1] = wrist + new Vector3(-0.03f, 0.03f, 0f);
            hand.targetLandmarks[2] = wrist + new Vector3(-0.05f, 0.06f, 0f);
            hand.targetLandmarks[3] = palm + new Vector3(-spread * 0.8f, 0.01f, 0f);
            hand.targetLandmarks[4] = palm + new Vector3(-spread, 0.02f, 0f);

            // Ngón trỏ (5..8)
            hand.targetLandmarks[5] = palm + new Vector3(-0.02f, 0.04f, 0f);
            hand.targetLandmarks[6] = palm + new Vector3(-0.02f, 0.04f + spread * 0.4f, 0f);
            hand.targetLandmarks[7] = palm + new Vector3(-0.01f, 0.04f + spread * 0.7f, 0f);
            hand.targetLandmarks[8] = new Vector3(mouseVp.x, mouseVp.y, 0f);

            // Ngón giữa (9..12)
            hand.targetLandmarks[9] = palm + new Vector3(0f, 0.045f, 0f);
            hand.targetLandmarks[10] = palm + new Vector3(0f, 0.045f + spread * 0.45f, 0f);
            hand.targetLandmarks[11] = palm + new Vector3(0f, 0.045f + spread * 0.8f, 0f);
            hand.targetLandmarks[12] = palm + new Vector3(0f, 0.045f + spread, 0f);

            // Ngón áp út (13..16)
            hand.targetLandmarks[13] = palm + new Vector3(0.02f, 0.04f, 0f);
            hand.targetLandmarks[14] = palm + new Vector3(0.02f, 0.04f + spread * 0.4f, 0f);
            hand.targetLandmarks[15] = palm + new Vector3(0.02f, 0.04f + spread * 0.7f, 0f);
            hand.targetLandmarks[16] = palm + new Vector3(0.02f, 0.04f + spread * 0.9f, 0f);

            // Ngón út (17..20)
            hand.targetLandmarks[17] = palm + new Vector3(0.04f, 0.03f, 0f);
            hand.targetLandmarks[18] = palm + new Vector3(0.04f, 0.03f + spread * 0.35f, 0f);
            hand.targetLandmarks[19] = palm + new Vector3(0.04f, 0.03f + spread * 0.6f, 0f);
            hand.targetLandmarks[20] = palm + new Vector3(0.04f, 0.03f + spread * 0.75f, 0f);
        }

        private void InterpolateHandsForRender()
        {
            float t = Mathf.Clamp01(Time.deltaTime * renderInterpolationSpeed);

            for (int h = 0; h < 2; h++)
            {
                TrackedHandData hand = Hands[h];
                if (!hand.isTracked) continue;

                for (int i = 0; i < 21; i++)
                {
                    if (hand.landmarks[i] == Vector3.zero)
                        hand.landmarks[i] = hand.targetLandmarks[i];
                    else
                        hand.landmarks[i] = Vector3.Lerp(hand.landmarks[i], hand.targetLandmarks[i], t);
                }

                // Tính handScale = |landmark[0] - landmark[9]|
                hand.handScale = Vector2.Distance(hand.landmarks[0], hand.landmarks[9]);

                // Tâm lòng bàn tay = trung bình các điểm gốc (0, 5, 9, 13, 17)
                hand.palmCenter = (
                    hand.landmarks[0] +
                    hand.landmarks[5] +
                    hand.landmarks[9] +
                    hand.landmarks[13] +
                    hand.landmarks[17]
                ) / 5f;
            }
        }

        #endregion

        #region Vẽ khung xương Debug

        private void BuildDebugSkeletonPool()
        {
            var rootGo = new GameObject("HandDebugSkeleton");
            rootGo.transform.SetParent(transform, false);
            debugRoot = rootGo.transform;

            Shader unlitShader = Shader.Find("Sprites/Default") ?? Shader.Find("UI/Default");
            if (unlitShader != null)
            {
                debugLineMat = new Material(unlitShader);
                debugJointMat = new Material(unlitShader);
            }

            for (int h = 0; h < 2; h++)
            {
                Color handColor = (h == 0) ? new Color(0.2f, 1f, 0.5f, 0.9f) : new Color(0.2f, 0.8f, 1f, 0.9f);

                for (int b = 0; b < 21; b++)
                {
                    var lineGo = new GameObject($"Bone_{h}_{b}");
                    lineGo.transform.SetParent(debugRoot, false);
                    var lr = lineGo.AddComponent<LineRenderer>();
                    lr.positionCount = 2;
                    lr.startWidth = 0.006f;
                    lr.endWidth = 0.006f;
                    lr.material = debugLineMat;
                    lr.startColor = handColor;
                    lr.endColor = handColor;
                    lr.useWorldSpace = true;
                    lr.enabled = false;
                    boneLines[h, b] = lr;
                }

                for (int j = 0; j < 21; j++)
                {
                    var dotGo = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                    dotGo.name = $"Joint_{h}_{j}";
                    dotGo.transform.SetParent(debugRoot, false);
                    Destroy(dotGo.GetComponent<Collider>());
                    dotGo.transform.localScale = Vector3.one * (j == 8 ? 0.025f : 0.015f);
                    var mr = dotGo.GetComponent<MeshRenderer>();
                    mr.sharedMaterial = debugJointMat;
                    mr.material.color = (j == 8) ? Color.yellow : Color.white;
                    dotGo.SetActive(false);
                    jointDots[h, j] = dotGo.transform;
                }
            }
        }

        private void UpdateDebugSkeletonVisuals()
        {
            if (debugRoot == null || mainCam == null) return;
            if (!debugSkeleton) return;

            const float debugDepth = 1.5f;

            for (int h = 0; h < 2; h++)
            {
                TrackedHandData hand = Hands[h];
                bool active = hand.isTracked;

                for (int j = 0; j < 21; j++)
                {
                    jointDots[h, j].gameObject.SetActive(active);
                    if (active)
                    {
                        Vector3 vp = new Vector3(hand.landmarks[j].x, hand.landmarks[j].y, debugDepth);
                        jointDots[h, j].position = mainCam.ViewportToWorldPoint(vp);
                    }
                }

                for (int b = 0; b < 21; b++)
                {
                    LineRenderer lr = boneLines[h, b];
                    lr.enabled = active;
                    if (active)
                    {
                        int aIdx = HandConnections[b, 0];
                        int bIdx = HandConnections[b, 1];
                        Vector3 pA = mainCam.ViewportToWorldPoint(new Vector3(hand.landmarks[aIdx].x, hand.landmarks[aIdx].y, debugDepth));
                        Vector3 pB = mainCam.ViewportToWorldPoint(new Vector3(hand.landmarks[bIdx].x, hand.landmarks[bIdx].y, debugDepth));
                        lr.SetPosition(0, pA);
                        lr.SetPosition(1, pB);
                    }
                }
            }
        }

        private void UpdateStandaloneStatusText()
        {
            if (statusOverlayText == null) return;

            // Nếu GameManager đã tồn tại (từ BƯỚC 3), ẩn text debug đơn giản của HandTracker để tránh đè HUD
            if (Time.frameCount > 5 && GameObject.Find("GameManager") != null)
            {
                statusOverlayText.gameObject.SetActive(false);
                return;
            }

            var p = PrimaryHand;
            string handInfo = p != null
                ? $"Tay: {(p.isSimulated ? "Chuột giả lập" : (p.isLeft ? "Trái" : "Phải"))} | Scale: {p.handScale:F3} | Trỏ: ({p.landmarks[8].x:F2}, {p.landmarks[8].y:F2})"
                : "Không thấy tay";

            statusOverlayText.text = $"{StatusMessage}\nDelegate: {ActiveDelegateName} | [C] Đổi cam | [D] Khung xương | [M] Chuột\n{handInfo}";
        }

        #endregion
    }
}
