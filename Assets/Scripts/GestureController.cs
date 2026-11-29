using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace ARMonsterHunter
{
    /// <summary>
    /// Toàn bộ ngưỡng nhận diện cử chỉ (ScriptableObject-free, có thể chỉnh trực tiếp trong Inspector).
    /// </summary>
    [Serializable]
    public class GestureConfig
    {
        [Header("1. Chọn & Nhặt (Hysteresis + Debounce)")]
        [Tooltip("Hệ số nhân bán kính chọn theo kích thước vật trên màn hình")]
        public float selectRadiusMultiplier = 1.2f;
        [Tooltip("Độ mở bàn tay dưới ngưỡng này -> NẮM")]
        public float grabOpennessThreshold = 0.85f;
        [Tooltip("Độ mở bàn tay trên ngưỡng này -> MỞ")]
        public float releaseOpennessThreshold = 1.12f;
        [Tooltip("Số frame liên tiếp để xác nhận chuyển trạng thái Nắm/Mở")]
        public int stateDebounceFrames = 2;
        [Tooltip("Thời gian lerp vật về lòng bàn tay (giây)")]
        public float grabLerpDuration = 0.15f;
        [Tooltip("Độ sâu Z trước camera khi đang cầm vật")]
        public float holdDepth = 2.2f;

        [Header("2. Ném & Quỹ đạo dự đoán")]
        [Tooltip("Hệ số nhân vận tốc ném")]
        public float throwMultiplier = 18f;
        [Tooltip("Vận tốc tiến tối thiểu theo trục +Z")]
        public float minForwardSpeed = 10f;
        [Tooltip("Vận tốc tiến tối đa theo trục +Z")]
        public float maxForwardSpeed = 28f;
        [Tooltip("Số frame cuối dùng để tính vận tốc ném trung bình")]
        public int velocityWindowFrames = 5;

        [Header("3. Xòe bàn tay / Kéo tay lên = Tường")]
        [Tooltip("Độ mở bàn tay tối thiểu để kích hoạt Tường khi xòe tay")]
        public float openPalmWallThreshold = 1.25f;
        [Tooltip("Thời gian giữ xòe bàn tay (giây) để dựng Tường")]
        public float openPalmHoldSeconds = 0.35f;
        [Tooltip("Tốc độ đi lên tối thiểu (chiều cao màn hình / giây)")]
        public float wallMinSpeedY = 1.2f;
        [Tooltip("Số frame liên tục đi lên")]
        public int wallMinFrames = 3;
        [Tooltip("Quãng đường đi lên tối thiểu (tỉ lệ chiều cao màn hình)")]
        public float wallMinDistanceY = 0.25f;
        [Tooltip("Độ sâu Z đặt tường")]
        public float wallSpawnDepth = 6f;
        [Tooltip("Cooldown kỹ năng Tường (giây)")]
        public float wallCooldown = 4f;

        [Header("4. Đẩy tay tới = Trường lực")]
        [Tooltip("Tốc độ tăng tương đối handScale: (dScale/dt)/scale > ngưỡng")]
        public float pushScaleRateThreshold = 1.0f;
        [Tooltip("Mức tăng tổng cộng tối thiểu trong cửa sổ thời gian (0.35 = 35%)")]
        public float pushMinScaleGain = 0.35f;
        [Tooltip("Cửa sổ thời gian kiểm tra đẩy tay (giây)")]
        public float pushWindowSeconds = 0.3f;
        [Tooltip("Cooldown kỹ năng Trường lực (giây)")]
        public float forceWaveCooldown = 3f;

        [Header("5. Mất dấu tay")]
        public float handLostTimeout = 0.3f;

        [Header("6. Chém quái & Thu trái tim")]
        [Tooltip("Tốc độ vung đầu ngón trỏ tối thiểu (tỉ lệ màn hình/giây) để tính là chém")]
        public float slashMinSpeed = 0.85f;
        [Tooltip("Sát thương mỗi nhát chém")]
        public int slashDamage = 15;
        [Tooltip("Thời gian hồi giữa 2 lần chém cùng 1 quái")]
        public float slashHitCooldown = 0.25f;
        [Tooltip("Bán kính chém trúng quái trên màn hình")]
        public float slashHitRadius = 0.14f;
        [Tooltip("Bán kính chạm tay để thu trái tim trên màn hình")]
        public float heartCollectRadius = 0.13f;
        [Tooltip("Ngưỡng khoảng cách chụm ngón cái (4) & trỏ (8) / handScale để hút trái tim")]
        public float pinchThreshold = 0.62f;
        [Tooltip("Tốc độ trái tim bay hút về tay khi chụm ngón")]
        public float heartPullSpeed = 14f;
    }

    public enum HandPoseState
    {
        Open,
        Closed
    }

    /// <summary>
    /// BƯỚC 2: Nhận diện 5 cử chỉ tay (Chọn, Nắm=Nhặt, Mở=Ném, Kéo lên=Tường, Đẩy tới=Trường lực),
    /// vẽ quỹ đạo parabol nét đứt + vòng tròn đích và hiển thị debug text.
    /// </summary>
    public class GestureController : MonoBehaviour
    {
        public static GestureController Instance { get; private set; }

        public GestureConfig config = new GestureConfig();

        // Sự kiện để GameManager (BƯỚC 3) lắng nghe và spawn Tường / Trường lực / log NetworkReporter
        public event Action<Vector3> OnWallGesture;
        public event Action<Vector3> OnForceWaveGesture;
        public event Action<string> OnGestureExecuted;

        // Danh sách đồ vật có thể nhặt (GameManager / Throwable tự đăng ký, hoặc tự tìm khi chạy độc lập)
        private readonly List<Rigidbody> registeredThrowables = new List<Rigidbody>();

        // Trạng thái tay & cử chỉ
        public HandPoseState CurrentPose { get; private set; } = HandPoseState.Open;
        public float CurrentOpenness { get; private set; }
        public string LastGestureName { get; private set; } = "Chờ cử chỉ";
        public bool IsHandVisible { get; private set; }
        public float WallCooldownRemaining => Mathf.Max(0f, wallReadyTime - Time.time);
        public float ForceWaveCooldownRemaining => Mathf.Max(0f, forceWaveReadyTime - Time.time);

        private int debounceCounter;
        private HandPoseState pendingPose = HandPoseState.Open;

        // Nhặt & Ném
        private Rigidbody highlightedBody;
        private Rigidbody lastHighlightedForHover;
        private float hoverStartTime;
        private Rigidbody grabbedBody;
        private float grabStartTime;
        private Vector3 grabStartPos;
        private readonly Vector2[] palmVelBuffer = new Vector2[8];
        private int palmVelCount;
        private int palmVelHead;
        private Vector3 prevPalmVp;
        private bool hasPrevPalm;

        // Cử chỉ Kéo lên / Xòe tay = Tường
        private bool trackingUpward;
        private float upwardStartY;
        private int upwardFrames;
        private float wallReadyTime;
        private float openPalmHoldTimer;
        private float lastThrowTime;

        // Cử chỉ Đẩy tới = Trường lực
        private struct ScaleSample { public float time; public float scale; }
        private readonly ScaleSample[] scaleHistory = new ScaleSample[16];
        private int scaleHistCount;
        private float forceWaveReadyTime;

        // Mất dấu tay
        private float lastHandSeenTime;
        private bool debugVisible = true;

        // Quỹ đạo parabol nét đứt & vòng tròn đích
        private LineRenderer trajectoryLine;
        private LineRenderer targetRingLine;
        private readonly Vector3[] trajPoints = new Vector3[24];
        private readonly Vector3[] ringPoints = new Vector3[25];

        // Vệt chém (Slash Trail) & Kiếm cầm trên tay
        private LineRenderer slashTrailLine;
        private readonly Vector3[] slashTrailPoints = new Vector3[8];
        private Vector2 prevIndexTipVp;
        private bool hasPrevIndexTip;
        private GameObject heldSwordVisual;
        private Vector3 grabbedOriginalScale = Vector3.one;

        // Debug UI khi chạy độc lập BƯỚC 2
        private Text debugText;
        private Camera mainCam;

        // Các đầu ngón tay chuẩn MediaPipe: Cái(4), Trỏ(8), Giữa(12), Áp út(16), Út(20)
        private static readonly int[] FingerTips = { 4, 8, 12, 16, 20 };

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void AutoBootstrapStandalone()
        {
            if (FindFirstObjectByType<GestureController>() != null) return;
            var go = new GameObject("GestureController");
            go.AddComponent<GestureController>();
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

            mainCam = Camera.main;
            CreateTrajectoryVisuals();
            CreateHeldSwordVisual();
            CreateStandaloneDebugUI();
        }

        private void Start()
        {
            // Nếu đang test độc lập BƯỚC 2 (chưa có GameManager), tạo vài khối đồ vật mẫu để thử nhặt/ném
            if (GameObject.Find("GameManager") == null)
            {
                SpawnStandaloneTestObjects();
            }
            else
            {
                // Khi chạy game hoàn chỉnh, ẩn debug text mặc định cho gọn mắt (bấm D để bật lại)
                debugVisible = false;
                if (debugText != null) debugText.gameObject.SetActive(false);
            }
        }

        private void Update()
        {
            if (mainCam == null) mainCam = Camera.main;

            if (Input.GetKeyDown(KeyCode.D))
            {
                debugVisible = !debugVisible;
                if (debugText != null) debugText.gameObject.SetActive(debugVisible);
            }

            // Phím tắt test trong Editor: W = Tường, Space = Trường lực
            if (Input.GetKeyDown(KeyCode.W))
            {
                float xVp = HandTracker.Instance != null && HandTracker.Instance.PrimaryHand != null
                    ? HandTracker.Instance.PrimaryHand.palmCenter.x
                    : 0.5f;
                TryTriggerWall(xVp);
            }
            if (Input.GetKeyDown(KeyCode.Space))
            {
                TryTriggerForceWave();
            }

            TrackedHandData hand = HandTracker.Instance != null ? HandTracker.Instance.PrimaryHand : null;

            if (hand == null || !hand.isTracked)
            {
                if (heldSwordVisual != null) heldSwordVisual.SetActive(false);
                if (IsHandVisible && Time.time - lastHandSeenTime > config.handLostTimeout)
                {
                    IsHandVisible = false;
                    ReleaseGrabbedObject(throwIt: false, Vector3.zero);
                    ResetGestureTrackers();
                }
                else if (Time.time - lastHandSeenTime > config.handLostTimeout)
                {
                    IsHandVisible = false;
                }

                UpdateTrajectoryVisuals(false, Vector3.zero, Vector3.zero);
                UpdateDebugUI(null);
                return;
            }

            IsHandVisible = true;
            lastHandSeenTime = Time.time;

            // 1. Tính openness & cập nhật trạng thái NẮM / MỞ (có hysteresis + debounce)
            HandPoseState prevPose = CurrentPose;
            UpdateHandPose(hand);
            bool justClosedThisFrame = (CurrentPose == HandPoseState.Closed && prevPose == HandPoseState.Open);

            // 2. Cập nhật lịch sử vận tốc lòng bàn tay
            UpdatePalmVelocity(hand.palmCenter);

            // 3. Nếu đang cầm vật -> di chuyển theo lòng bàn tay & vẽ quỹ đạo; nếu Mở -> Ném
            if (grabbedBody != null)
            {
                if (heldSwordVisual != null) heldSwordVisual.SetActive(false);
                UpdateGrabbedObject(hand);

                Vector3 throwVel = ComputeThrowVelocity();
                UpdateTrajectoryVisuals(true, grabbedBody.position, throwVel);

                if (CurrentPose == HandPoseState.Open)
                {
                    lastThrowTime = Time.time;
                    ReleaseGrabbedObject(throwIt: true, throwVel);
                    LastGestureName = "Ném đồ vật";
                    OnGestureExecuted?.Invoke("Throw");
                }
            }
            else
            {
                UpdateTrajectoryVisuals(false, Vector3.zero, Vector3.zero);

                // 4. Chọn (highlight) đồ vật bằng đầu ngón trỏ (landmark 8) hoặc lòng bàn tay
                UpdateSelectionHighlight(hand);

                // 4b. Chém quái khi vung tay nhanh & Thu trái tim khi chạm vào
                UpdateSlashAndHeartCollect(hand);

                // Nhặt khi: (1) có cú NẮM mới trên vật, HOẶC (2) chạm giữ tay trên vật 0.2s để dễ thu thập
                if (highlightedBody != null)
                {
                    if (justClosedThisFrame || (highlightedBody == lastHighlightedForHover && Time.time - hoverStartTime >= 0.22f))
                    {
                        StartGrab(highlightedBody);
                        OnGestureExecuted?.Invoke("Grab");
                    }
                }
                else if (justClosedThisFrame && GameManager.Instance != null && GameManager.Instance.RockCharges > 0 && mainCam != null)
                {
                    Vector3 handWorld = mainCam.ViewportToWorldPoint(new Vector3(hand.palmCenter.x, hand.palmCenter.y, config.holdDepth + 0.4f));
                    Throwable rock = GameManager.Instance.PopRockForThrow(handWorld);
                    if (rock != null)
                    {
                        var rb = rock.GetComponent<Rigidbody>();
                        if (rb != null)
                        {
                            grabbedBody = rb;
                            grabStartTime = Time.time;
                            grabStartPos = handWorld;
                            grabbedOriginalScale = rb.transform.localScale;
                            rb.transform.localScale = grabbedOriginalScale * 0.45f;
                            rb.isKinematic = true;
                            rb.useGravity = false;
                            LastGestureName = "Rút Đá chuẩn bị ném";
                        }
                    }
                }
                else if (CurrentPose == HandPoseState.Open && !hand.isSimulated)
                {
                    // 5. Xòe bàn tay hoặc Kéo tay lên = Tường & Đẩy tay tới = Trường lực
                    DetectOpenPalmWall(hand);
                    DetectWallSwipeUp(hand);
                    DetectForcePushForward(hand);
                }
            }

            UpdateDebugUI(hand);
        }

        #region Đăng ký đồ vật & API ngoài

        public void RegisterThrowable(Rigidbody rb)
        {
            if (rb != null && !registeredThrowables.Contains(rb))
                registeredThrowables.Add(rb);
        }

        public void UnregisterThrowable(Rigidbody rb)
        {
            registeredThrowables.Remove(rb);
            if (highlightedBody == rb) highlightedBody = null;
            if (grabbedBody == rb) grabbedBody = null;
        }

        public void ForceReleaseGrabbed()
        {
            ReleaseGrabbedObject(throwIt: false, Vector3.zero);
        }

        #endregion

        #region Tính Openness & Hysteresis

        private void UpdateHandPose(TrackedHandData hand)
        {
            float scale = Mathf.Max(0.02f, hand.handScale);
            float sumDist = 0f;
            for (int i = 0; i < FingerTips.Length; i++)
            {
                sumDist += Vector2.Distance(hand.landmarks[FingerTips[i]], hand.palmCenter);
            }
            CurrentOpenness = (sumDist / FingerTips.Length) / scale;

            HandPoseState desired = CurrentPose;
            if (CurrentPose == HandPoseState.Open && CurrentOpenness < config.grabOpennessThreshold)
            {
                desired = HandPoseState.Closed;
            }
            else if (CurrentPose == HandPoseState.Closed && CurrentOpenness > config.releaseOpennessThreshold)
            {
                desired = HandPoseState.Open;
            }

            if (desired != CurrentPose)
            {
                if (desired == pendingPose)
                {
                    debounceCounter++;
                    if (debounceCounter >= config.stateDebounceFrames)
                    {
                        CurrentPose = desired;
                        debounceCounter = 0;
                    }
                }
                else
                {
                    pendingPose = desired;
                    debounceCounter = 1;
                }
            }
            else
            {
                pendingPose = CurrentPose;
                debounceCounter = 0;
            }
        }

        private void UpdatePalmVelocity(Vector3 palmVp)
        {
            float dt = Mathf.Max(0.001f, Time.deltaTime);
            if (!hasPrevPalm)
            {
                prevPalmVp = palmVp;
                hasPrevPalm = true;
                return;
            }

            Vector2 vel = new Vector2((palmVp.x - prevPalmVp.x) / dt, (palmVp.y - prevPalmVp.y) / dt);
            prevPalmVp = palmVp;

            palmVelBuffer[palmVelHead] = vel;
            palmVelHead = (palmVelHead + 1) % palmVelBuffer.Length;
            if (palmVelCount < palmVelBuffer.Length) palmVelCount++;
        }

        private Vector2 GetAveragePalmVelocity(int window)
        {
            int count = Mathf.Min(window, palmVelCount);
            if (count <= 0) return Vector2.zero;

            Vector2 sum = Vector2.zero;
            for (int i = 0; i < count; i++)
            {
                int idx = (palmVelHead - 1 - i + palmVelBuffer.Length) % palmVelBuffer.Length;
                sum += palmVelBuffer[idx];
            }
            return sum / count;
        }

        #endregion

        #region 1. Chọn - 2. Nhặt - 3. Ném

        private void UpdateSelectionHighlight(TrackedHandData hand)
        {
            if (mainCam == null) return;

            Rigidbody best = FindNearestThrowable(hand);

            if (highlightedBody != best)
            {
                if (highlightedBody != null)
                    highlightedBody.SendMessage("OnHighlighted", false, SendMessageOptions.DontRequireReceiver);

                highlightedBody = best;

                if (highlightedBody != null)
                    highlightedBody.SendMessage("OnHighlighted", true, SendMessageOptions.DontRequireReceiver);

                lastHighlightedForHover = highlightedBody;
                hoverStartTime = Time.time;
            }
        }

        private Rigidbody FindNearestThrowable(TrackedHandData hand)
        {
            if (mainCam == null || hand == null) return null;

            Vector2 tipVp = hand.landmarks[8];
            Vector2 palmVp = hand.palmCenter;

            Rigidbody best = null;
            float bestDist = float.MaxValue;

            for (int i = registeredThrowables.Count - 1; i >= 0; i--)
            {
                Rigidbody rb = registeredThrowables[i];
                if (rb == null || !rb.gameObject.activeInHierarchy) continue;

                var col = rb.GetComponentInChildren<Collider>();
                Vector3 centerWorld = col != null ? col.bounds.center : rb.position;
                Vector3 objVp = mainCam.WorldToViewportPoint(centerWorld);
                if (objVp.z <= 0.1f) continue;

                float screenRadius = 0.08f;
                if (col != null)
                {
                    Vector3 edgeWorld = centerWorld + mainCam.transform.right * col.bounds.extents.magnitude;
                    Vector3 edgeVp = mainCam.WorldToViewportPoint(edgeWorld);
                    screenRadius = Mathf.Clamp(Vector2.Distance(objVp, edgeVp), 0.06f, 0.25f);
                }

                float selectRadius = Mathf.Clamp(screenRadius * config.selectRadiusMultiplier, 0.13f, 0.28f);
                Vector2 obj2 = new Vector2(objVp.x, objVp.y);
                float dist = Mathf.Min(Vector2.Distance(tipVp, obj2), Vector2.Distance(palmVp, obj2));

                if (dist <= selectRadius && dist < bestDist)
                {
                    bestDist = dist;
                    best = rb;
                }
            }

            return best;
        }

        private void StartGrab(Rigidbody rb)
        {
            if (highlightedBody != null)
            {
                highlightedBody.SendMessage("OnHighlighted", false, SendMessageOptions.DontRequireReceiver);
                highlightedBody = null;
            }

            // Kiếm (Orb) -> cộng dồn 15s; Hộp gỗ (Crate) -> +1 Tường; Đá (Rock) -> +1 Đá vào túi
            var throwable = rb.GetComponent<Throwable>();
            if (throwable != null && throwable.TryConsumeAsEquipment())
            {
                LastGestureName = throwable.itemType == ThrowableType.Orb
                    ? "Đã thu Kiếm! (+15s)"
                    : (throwable.itemType == ThrowableType.Crate ? "Đã thu Hộp gỗ! (+1 Tường)" : "Đã thu Đá! (+1 Đá)");
                return;
            }

            grabbedBody = rb;
            grabStartTime = Time.time;
            grabStartPos = rb.position;
            grabbedOriginalScale = rb.transform.localScale;
            // Thu gọn nhẹ khi cầm trong tay để giữ đúng hình dạng mà không che khuất quái
            rb.transform.localScale = grabbedOriginalScale * 0.5f;

            rb.isKinematic = true;
            rb.useGravity = false;
            rb.SendMessage("OnGrabbed", SendMessageOptions.DontRequireReceiver);
        }

        private void UpdateGrabbedObject(TrackedHandData hand)
        {
            if (mainCam == null || grabbedBody == null) return;

            Vector3 targetWorld = mainCam.ViewportToWorldPoint(
                new Vector3(hand.palmCenter.x, Mathf.Clamp01(hand.palmCenter.y - 0.04f), config.holdDepth + 0.4f)
            );

            float t = Mathf.Clamp01((Time.time - grabStartTime) / Mathf.Max(0.01f, config.grabLerpDuration));
            Vector3 desired = Vector3.Lerp(grabStartPos, targetWorld, t);
            grabbedBody.transform.position = Vector3.Lerp(grabbedBody.transform.position, desired, Time.deltaTime * 22f);
        }

        private Vector3 ComputeThrowVelocity()
        {
            Vector2 avgVpVel = GetAveragePalmVelocity(config.velocityWindowFrames);

            // Hướng chính luôn tiến vào +Z (vào sâu), vuốt lên cao (avgVpVel.y > 0) thì cung ném cao hơn
            float vx = avgVpVel.x * config.throwMultiplier * 0.45f;
            float vy = Mathf.Clamp(avgVpVel.y * config.throwMultiplier * 0.65f + 4.5f, 1.5f, 16f);
            float vz = Mathf.Clamp(
                config.minForwardSpeed + Mathf.Max(0f, avgVpVel.y) * config.throwMultiplier * 0.6f,
                config.minForwardSpeed,
                config.maxForwardSpeed
            );

            return new Vector3(vx, vy, vz);
        }

        private void ReleaseGrabbedObject(bool throwIt, Vector3 velocity)
        {
            if (grabbedBody == null) return;

            Rigidbody rb = grabbedBody;
            grabbedBody = null;
            rb.transform.localScale = grabbedOriginalScale;

            rb.isKinematic = false;
            rb.useGravity = true;

            if (throwIt)
            {
                rb.linearVelocity = velocity;
                rb.angularVelocity = new Vector3(UnityEngine.Random.Range(-4f, 4f), UnityEngine.Random.Range(-4f, 4f), 0f);
                rb.SendMessage("OnThrown", velocity, SendMessageOptions.DontRequireReceiver);
            }
            else
            {
                rb.linearVelocity = Vector3.zero;
                rb.SendMessage("OnDropped", SendMessageOptions.DontRequireReceiver);
            }
        }

        #endregion

        #region 4. Kéo tay lên = Tường & 5. Đẩy tay tới = Trường lực

        private void DetectOpenPalmWall(TrackedHandData hand)
        {
            // Không kích hoạt ngay sau khi vừa mở tay để ném vật
            if (Time.time - lastThrowTime < 0.6f || Time.time < wallReadyTime)
            {
                openPalmHoldTimer = 0f;
                return;
            }

            if (CurrentOpenness >= config.openPalmWallThreshold)
            {
                openPalmHoldTimer += Time.deltaTime;
                if (openPalmHoldTimer >= config.openPalmHoldSeconds)
                {
                    openPalmHoldTimer = 0f;
                    TryTriggerWall(hand.palmCenter.x);
                }
            }
            else
            {
                openPalmHoldTimer = 0f;
            }
        }

        private void DetectWallSwipeUp(TrackedHandData hand)
        {
            float vy = palmVelCount > 0 ? palmVelBuffer[(palmVelHead - 1 + palmVelBuffer.Length) % palmVelBuffer.Length].y : 0f;
            float curY = hand.palmCenter.y;

            if (vy > config.wallMinSpeedY)
            {
                if (!trackingUpward)
                {
                    // Chỉ tính khi xuất phát từ nửa dưới màn hình
                    if (curY < 0.5f)
                    {
                        trackingUpward = true;
                        upwardStartY = curY;
                        upwardFrames = 1;
                    }
                }
                else
                {
                    upwardFrames++;
                    float distY = curY - upwardStartY;
                    if (upwardFrames >= config.wallMinFrames && distY >= config.wallMinDistanceY)
                    {
                        trackingUpward = false;
                        upwardFrames = 0;
                        TryTriggerWall(hand.palmCenter.x);
                    }
                }
            }
            else
            {
                trackingUpward = false;
                upwardFrames = 0;
            }
        }

        private void DetectForcePushForward(TrackedHandData hand)
        {
            float now = Time.time;
            float curScale = hand.handScale;
            if (curScale <= 0.01f) return;

            // Ghi mẫu scale theo thời gian (ring buffer)
            for (int i = scaleHistCount - 1; i >= 0; i--)
            {
                if (now - scaleHistory[i].time > config.pushWindowSeconds)
                {
                    // Loại bỏ mẫu cũ hơn 0.3s
                    for (int j = 0; j < scaleHistCount - i - 1; j++)
                        scaleHistory[j] = scaleHistory[i + 1 + j];
                    scaleHistCount -= (i + 1);
                    break;
                }
            }

            if (scaleHistCount >= scaleHistory.Length)
            {
                for (int j = 0; j < scaleHistory.Length - 1; j++)
                    scaleHistory[j] = scaleHistory[j + 1];
                scaleHistCount = scaleHistory.Length - 1;
            }

            scaleHistory[scaleHistCount++] = new ScaleSample { time = now, scale = curScale };

            if (scaleHistCount >= 2)
            {
                ScaleSample oldest = scaleHistory[0];
                float dt = now - oldest.time;
                if (dt > 0.04f && oldest.scale > 0.01f)
                {
                    float relGain = (curScale - oldest.scale) / oldest.scale;
                    float rate = relGain / dt;

                    if (rate > config.pushScaleRateThreshold && relGain >= config.pushMinScaleGain)
                    {
                        scaleHistCount = 0;
                        TryTriggerForceWave();
                    }
                }
            }
        }

        public bool TryTriggerWall(float viewportX)
        {
            if (Time.time < wallReadyTime) return false;
            if (GameManager.Instance != null && !GameManager.Instance.ConsumeWallCharge())
            {
                LastGestureName = "Cần lấy Hộp gỗ để dựng Tường!";
                return false;
            }
            wallReadyTime = Time.time + config.wallCooldown;

            Vector3 worldPos = mainCam != null
                ? mainCam.ViewportToWorldPoint(new Vector3(Mathf.Clamp01(viewportX), 0.35f, config.wallSpawnDepth))
                : new Vector3(0f, 1.2f, config.wallSpawnDepth);
            worldPos.y = 1.2f;
            worldPos.z = config.wallSpawnDepth;

            LastGestureName = "Tạo Tường chắn";
            OnGestureExecuted?.Invoke("Wall");

            if (OnWallGesture != null)
            {
                OnWallGesture.Invoke(worldPos);
            }
            else
            {
                // Chế độ chạy độc lập BƯỚC 2: tạo tường tạm thời để test trực quan
                SpawnStandaloneWall(worldPos);
            }
            return true;
        }

        public bool TryTriggerForceWave()
        {
            if (Time.time < forceWaveReadyTime) return false;
            forceWaveReadyTime = Time.time + config.forceWaveCooldown;

            Vector3 origin = new Vector3(0f, 1.0f, 2.0f);
            LastGestureName = "Trường lực đẩy lùi";
            OnGestureExecuted?.Invoke("ForceWave");

            if (OnForceWaveGesture != null)
            {
                OnForceWaveGesture.Invoke(origin);
            }
            else
            {
                SpawnStandaloneForceWave(origin);
            }
            return true;
        }

        private void ResetGestureTrackers()
        {
            hasPrevPalm = false;
            hasPrevIndexTip = false;
            if (slashTrailLine != null) slashTrailLine.enabled = false;
            palmVelCount = 0;
            trackingUpward = false;
            upwardFrames = 0;
            scaleHistCount = 0;
        }

        private void UpdateSlashAndHeartCollect(TrackedHandData hand)
        {
            if (mainCam == null) return;

            Vector2 tipVp = hand.landmarks[8];
            Vector2 thumbVp = hand.landmarks[4];
            Vector2 palmVp = hand.palmCenter;
            float scale = Mathf.Max(0.02f, hand.handScale);
            float pinchRatio = Vector2.Distance(thumbVp, tipVp) / scale;
            bool isPinching = pinchRatio < config.pinchThreshold || (hand.isSimulated && Input.GetMouseButton(1));
            Vector2 pinchMidVp = (thumbVp + tipVp) * 0.5f;

            // 1. Thu trái tim: chụm ngón trỏ + cái để hút trái tim về tay, hoặc chạm trực tiếp
            Vector3 handPullWorld = mainCam.ViewportToWorldPoint(new Vector3(pinchMidVp.x, pinchMidVp.y, 2.5f));
            for (int i = HeartPickup.ActiveHearts.Count - 1; i >= 0; i--)
            {
                HeartPickup heart = HeartPickup.ActiveHearts[i];
                if (heart == null || !heart.gameObject.activeInHierarchy) continue;

                if (isPinching)
                {
                    heart.PullTowards(handPullWorld, config.heartPullSpeed);
                    if (Vector3.Distance(heart.transform.position, handPullWorld) <= 0.75f)
                    {
                        heart.Collect();
                        LastGestureName = $"Hút trái tim (+{heart.scoreValue}đ)";
                        OnGestureExecuted?.Invoke("CollectHeart");
                        continue;
                    }
                }

                Vector3 hVp = mainCam.WorldToViewportPoint(heart.transform.position);
                if (hVp.z <= 0.1f) continue;

                Vector2 h2 = new Vector2(hVp.x, hVp.y);
                if (Vector2.Distance(tipVp, h2) <= config.heartCollectRadius ||
                    Vector2.Distance(palmVp, h2) <= config.heartCollectRadius)
                {
                    heart.Collect();
                    LastGestureName = $"Thu trái tim (+{heart.scoreValue}đ)";
                    OnGestureExecuted?.Invoke("CollectHeart");
                }
            }

            // 2. Chém quái bằng tốc độ vung đầu ngón trỏ (CHỈ KHI ĐÃ LẤY KIẾM)
            bool canSlash = GameManager.Instance == null || GameManager.Instance.HasSword;
            UpdateHeldSwordVisual(hand, canSlash && GameManager.Instance != null);
            if (!canSlash)
            {
                if (slashTrailLine != null) slashTrailLine.enabled = false;
                hasPrevIndexTip = false;
                return;
            }

            float dt = Mathf.Max(0.001f, Time.deltaTime);
            float tipSpeed = hasPrevIndexTip ? Vector2.Distance(tipVp, prevIndexTipVp) / dt : 0f;
            prevIndexTipVp = tipVp;
            hasPrevIndexTip = true;

            bool isSlashing = tipSpeed >= config.slashMinSpeed;
            UpdateSlashTrail(tipVp, isSlashing);

            if (!isSlashing) return;

            for (int i = Monster.ActiveMonsters.Count - 1; i >= 0; i--)
            {
                Monster m = Monster.ActiveMonsters[i];
                if (m == null || !m.CanBeSlashed()) continue;

                Vector3 mVp = mainCam.WorldToViewportPoint(m.transform.position + Vector3.up * 0.7f);
                if (mVp.z <= 0.1f) continue;

                if (Vector2.Distance(tipVp, new Vector2(mVp.x, mVp.y)) <= config.slashHitRadius)
                {
                    m.TakeSlashDamage(config.slashDamage, config.slashHitCooldown);
                    GameManager.Instance?.PlaySfxHit();
                    LastGestureName = "Chém quái";
                    OnGestureExecuted?.Invoke("Slash");
                }
            }
        }

        private void UpdateSlashTrail(Vector2 tipVp, bool isSlashing)
        {
            if (slashTrailLine == null || mainCam == null) return;

            Vector3 worldTip = mainCam.ViewportToWorldPoint(new Vector3(tipVp.x, tipVp.y, 2.0f));
            for (int i = slashTrailPoints.Length - 1; i > 0; i--)
            {
                slashTrailPoints[i] = slashTrailPoints[i - 1];
            }
            slashTrailPoints[0] = worldTip;

            slashTrailLine.enabled = isSlashing;
            if (isSlashing)
            {
                slashTrailLine.SetPositions(slashTrailPoints);
            }
        }

        #endregion

        #region Vẽ Quỹ đạo Parabol nét đứt & Vòng tròn đích

        private void CreateTrajectoryVisuals()
        {
            Shader spriteShader = Shader.Find("Sprites/Default") ?? Shader.Find("UI/Default");

            // Tạo texture nét đứt 8x1 bằng code (trắng - trong suốt)
            Texture2D dashTex = new Texture2D(8, 1, TextureFormat.RGBA32, false);
            dashTex.wrapMode = TextureWrapMode.Repeat;
            for (int i = 0; i < 8; i++)
            {
                dashTex.SetPixel(i, 0, i < 5 ? Color.white : new Color(1f, 1f, 1f, 0f));
            }
            dashTex.Apply();

            var trajGo = new GameObject("ThrowTrajectory");
            trajGo.transform.SetParent(transform, false);
            trajectoryLine = trajGo.AddComponent<LineRenderer>();
            trajectoryLine.positionCount = trajPoints.Length;
            trajectoryLine.startWidth = 0.08f;
            trajectoryLine.endWidth = 0.04f;
            trajectoryLine.textureMode = LineTextureMode.Tile;
            if (spriteShader != null) trajectoryLine.material = new Material(spriteShader) { mainTexture = dashTex };
            trajectoryLine.startColor = new Color(1f, 0.9f, 0.2f, 0.95f);
            trajectoryLine.endColor = new Color(1f, 0.4f, 0.1f, 0.6f);
            trajectoryLine.enabled = false;

            var ringGo = new GameObject("TargetRing");
            ringGo.transform.SetParent(transform, false);
            targetRingLine = ringGo.AddComponent<LineRenderer>();
            targetRingLine.positionCount = ringPoints.Length;
            targetRingLine.startWidth = 0.07f;
            targetRingLine.endWidth = 0.07f;
            targetRingLine.loop = true;
            if (spriteShader != null) targetRingLine.material = new Material(spriteShader);
            targetRingLine.startColor = new Color(1f, 0.35f, 0.1f, 0.9f);
            targetRingLine.endColor = new Color(1f, 0.35f, 0.1f, 0.9f);
            targetRingLine.enabled = false;

            var slashGo = new GameObject("SlashTrail");
            slashGo.transform.SetParent(transform, false);
            slashTrailLine = slashGo.AddComponent<LineRenderer>();
            slashTrailLine.positionCount = slashTrailPoints.Length;
            slashTrailLine.startWidth = 0.09f;
            slashTrailLine.endWidth = 0.01f;
            if (spriteShader != null) slashTrailLine.material = new Material(spriteShader);
            slashTrailLine.startColor = new Color(0.3f, 1f, 1f, 0.95f);
            slashTrailLine.endColor = new Color(1f, 1f, 1f, 0.1f);
            slashTrailLine.enabled = false;
        }

        private void CreateHeldSwordVisual()
        {
            GameObject swordPrefab = Resources.Load<GameObject>("Items/Orb");
            if (swordPrefab != null)
            {
                heldSwordVisual = Instantiate(swordPrefab, transform);
                heldSwordVisual.name = "HeldSwordVisual";
                foreach (var col in heldSwordVisual.GetComponentsInChildren<Collider>()) Destroy(col);
                foreach (var rb in heldSwordVisual.GetComponentsInChildren<Rigidbody>()) Destroy(rb);
                PrefabHelper.NormalizeScale(heldSwordVisual, Vector3.one * 0.55f);
                heldSwordVisual.SetActive(false);
                return;
            }

            heldSwordVisual = new GameObject("HeldSwordVisual");
            heldSwordVisual.transform.SetParent(transform, false);
            heldSwordVisual.transform.localScale = Vector3.one * 0.42f; // Nhỏ gọn ở tay để không che quái

            Shader unlit = Shader.Find("Unlit/Color") ?? Shader.Find("Sprites/Default");

            var blade = GameObject.CreatePrimitive(PrimitiveType.Cube);
            Destroy(blade.GetComponent<Collider>());
            blade.transform.SetParent(heldSwordVisual.transform, false);
            blade.transform.localPosition = new Vector3(0f, 0.55f, 0f);
            blade.transform.localScale = new Vector3(0.14f, 1.15f, 0.05f);
            if (unlit != null) blade.GetComponent<MeshRenderer>().material = new Material(unlit) { color = new Color(0.75f, 0.95f, 1f) };

            var guard = GameObject.CreatePrimitive(PrimitiveType.Cube);
            Destroy(guard.GetComponent<Collider>());
            guard.transform.SetParent(heldSwordVisual.transform, false);
            guard.transform.localPosition = new Vector3(0f, -0.02f, 0f);
            guard.transform.localScale = new Vector3(0.48f, 0.09f, 0.14f);
            guard.GetComponent<MeshRenderer>().material.color = new Color(1f, 0.8f, 0.2f);

            var grip = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            Destroy(grip.GetComponent<Collider>());
            grip.transform.SetParent(heldSwordVisual.transform, false);
            grip.transform.localPosition = new Vector3(0f, -0.22f, 0f);
            grip.transform.localScale = new Vector3(0.09f, 0.18f, 0.09f);
            grip.GetComponent<MeshRenderer>().material.color = new Color(0.45f, 0.25f, 0.1f);

            heldSwordVisual.SetActive(false);
        }

        private void UpdateHeldSwordVisual(TrackedHandData hand, bool show)
        {
            if (heldSwordVisual == null || mainCam == null) return;
            heldSwordVisual.SetActive(show);
            if (!show) return;

            // Đặt kiếm lệch nhẹ sang mép tay để giữ đúng hình dạng thanh kiếm mà không che quái phía trước
            Vector2 posVp = new Vector2(
                Mathf.Clamp01(hand.landmarks[8].x + 0.05f),
                Mathf.Clamp01(hand.landmarks[8].y - 0.05f)
            );
            heldSwordVisual.transform.position = mainCam.ViewportToWorldPoint(new Vector3(posVp.x, posVp.y, 2.3f));
            heldSwordVisual.transform.rotation = Quaternion.Euler(0f, 0f, -32f);
        }

        private void UpdateTrajectoryVisuals(bool active, Vector3 startPos, Vector3 vel)
        {
            if (trajectoryLine == null || targetRingLine == null) return;

            trajectoryLine.enabled = active;
            targetRingLine.enabled = active;
            if (!active) return;

            Vector3 gravity = Physics.gravity;
            float dt = 0.08f;
            Vector3 hitPoint = startPos;

            for (int i = 0; i < trajPoints.Length; i++)
            {
                float t = i * dt;
                Vector3 p = startPos + vel * t + 0.5f * gravity * (t * t);
                if (p.y <= 0.05f)
                {
                    p.y = 0.05f;
                    hitPoint = p;
                    for (int k = i; k < trajPoints.Length; k++) trajPoints[k] = p;
                    break;
                }
                trajPoints[i] = p;
                hitPoint = p;
            }

            trajectoryLine.SetPositions(trajPoints);

            // Vẽ vòng tròn đích tại điểm chạm
            const float radius = 0.75f;
            for (int i = 0; i < ringPoints.Length; i++)
            {
                float angle = (i / (float)(ringPoints.Length - 1)) * Mathf.PI * 2f;
                ringPoints[i] = new Vector3(
                    hitPoint.x + Mathf.Cos(angle) * radius,
                    hitPoint.y + 0.03f,
                    hitPoint.z + Mathf.Sin(angle) * radius
                );
            }
            targetRingLine.SetPositions(ringPoints);
        }

        #endregion

        #region Debug UI & Chạy độc lập BƯỚC 2

        private void CreateStandaloneDebugUI()
        {
            var canvasGo = new GameObject("GestureDebugCanvas");
            canvasGo.transform.SetParent(transform, false);
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 50;

            var txtGo = new GameObject("GestureDebugText");
            txtGo.transform.SetParent(canvasGo.transform, false);
            debugText = txtGo.AddComponent<Text>();
            debugText.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            if (debugText.font == null)
                debugText.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
            debugText.fontSize = 18;
            debugText.color = Color.cyan;
            debugText.alignment = TextAnchor.LowerLeft;
            debugText.raycastTarget = false;

            var rt = debugText.rectTransform;
            rt.anchorMin = new Vector2(0f, 0f);
            rt.anchorMax = new Vector2(1f, 0f);
            rt.pivot = new Vector2(0.5f, 0f);
            rt.anchoredPosition = new Vector2(0f, 12f);
            rt.sizeDelta = new Vector2(-24f, 90f);
        }

        private void UpdateDebugUI(TrackedHandData hand)
        {
            if (debugText == null || !debugVisible) return;

            if (hand == null || !IsHandVisible)
            {
                debugText.text = $"[Cử chỉ] Không thấy tay | [W] Tường ({WallCooldownRemaining:F1}s) | [Space] Trường lực ({ForceWaveCooldownRemaining:F1}s)";
                return;
            }

            debugText.text =
                $"[Cử chỉ] Trạng thái: {CurrentPose} (Openness: {CurrentOpenness:F2}) | Gần nhất: {LastGestureName}\n" +
                $"Tường CD: {WallCooldownRemaining:F1}s [W] | Trường lực CD: {ForceWaveCooldownRemaining:F1}s [Space] | [D] Ẩn debug";
        }

        private void SpawnStandaloneTestObjects()
        {
            // Tạo mặt sàn vô hình để vật ném rơi lên được
            var floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
            floor.name = "StandaloneTestFloor";
            floor.transform.position = Vector3.zero;
            floor.transform.localScale = new Vector3(5f, 1f, 8f);
            var floorMr = floor.GetComponent<MeshRenderer>();
            floorMr.enabled = false;

            // Tạo 3 vật mẫu ở z = 4.5 để test Chọn / Nhặt / Ném
            Vector3[] positions =
            {
                new Vector3(-1.3f, 1.0f, 4.5f),
                new Vector3(0.0f, 1.0f, 4.5f),
                new Vector3(1.3f, 1.0f, 4.5f)
            };
            Color[] colors = { new Color(0.9f, 0.6f, 0.2f), Color.gray, new Color(0.2f, 0.8f, 1f) };

            for (int i = 0; i < positions.Length; i++)
            {
                var go = GameObject.CreatePrimitive(i == 2 ? PrimitiveType.Sphere : PrimitiveType.Cube);
                go.name = $"TestThrowable_{i}";
                go.transform.position = positions[i];
                go.transform.localScale = Vector3.one * 0.55f;
                go.GetComponent<MeshRenderer>().material.color = colors[i];

                var rb = go.AddComponent<Rigidbody>();
                rb.useGravity = false; // Treo lơ lửng trước mặt người chơi cho đến khi bị ném
                RegisterThrowable(rb);
            }
        }

        private void SpawnStandaloneWall(Vector3 pos)
        {
            var wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
            wall.name = "StandaloneWall";
            wall.transform.position = pos;
            wall.transform.localScale = new Vector3(2.4f, 2.2f, 0.3f);
            wall.GetComponent<MeshRenderer>().material.color = new Color(0.2f, 0.7f, 1f, 0.7f);
            Destroy(wall, 6f);
        }

        private void SpawnStandaloneForceWave(Vector3 origin)
        {
            var wave = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            wave.name = "StandaloneForceWave";
            wave.transform.position = origin;
            wave.transform.localScale = Vector3.one * 4f;
            Destroy(wave.GetComponent<Collider>());
            wave.GetComponent<MeshRenderer>().material.color = new Color(0.4f, 1f, 0.8f, 0.4f);
            Destroy(wave, 0.4f);
        }

        #endregion
    }
}
