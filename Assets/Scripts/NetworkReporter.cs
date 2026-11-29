using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace ARMonsterHunter
{
    /// <summary>
    /// Cấu hình gửi telemetry lên Adafruit IO hoặc Backend Docker trung gian.
    /// CẢNH BÁO BẢO MẬT: Mặc định TẮT. Không đưa adafruitIoKey vào bản phát hành công khai;
    /// khi phát hành thật hãy bật useBackendProxy = true và trỏ về Backend Docker.
    /// </summary>
    [Serializable]
    public class NetworkConfig
    {
        [Header("Công tắc Offline / Online")]
        public bool enabled = false; // Mặc định TẮT

        [Header("Chế độ Backend an toàn (khuyến nghị)")]
        public bool useBackendProxy = false;
        public string backendUrl = "http://localhost:8080/api/events";
        public string backendGameApiKey = "";

        [Header("Adafruit IO trực tiếp (CHỈ DÙNG TEST NỘI BỘ)")]
        public string adafruitUsername = "";
        public string adafruitIoKey = "";

        [Header("Throttle & Retry")]
        [Range(1, 30)]
        public int maxDataPointsPerMinute = 30;
        public float batchIntervalSeconds = 2.5f;
        public int maxRetryCount = 3;
    }

    /// <summary>
    /// BƯỚC 4: Gửi sự kiện/snapshot game lên Adafruit IO (hoặc Backend Docker) qua UnityWebRequest.
    /// Có hàng đợi gom batch, throttle <= 30 điểm/phút, retry exponential backoff và công tắc tắt offline.
    /// </summary>
    public class NetworkReporter : MonoBehaviour
    {
        public static NetworkReporter Instance { get; private set; }

        public NetworkConfig config = new NetworkConfig();

        // Tên các feed chuẩn
        public const string FeedPlayerHp = "player-hp";
        public const string FeedScore = "score";
        public const string FeedWave = "wave";
        public const string FeedMonstersKilled = "monsters-killed";
        public const string FeedLastGesture = "last-gesture";
        public const string FeedGameState = "game-state";

        // Hàng đợi gom snapshot theo feed (coalescing: giữ giá trị mới nhất trong mỗi batch)
        private readonly Dictionary<string, string> pendingBatch = new Dictionary<string, string>();
        private readonly Queue<KeyValuePair<string, string>> sendQueue = new Queue<KeyValuePair<string, string>>();
        private readonly Queue<float> sentTimestamps = new Queue<float>();

        private float nextFlushTime;
        private bool isSending;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void AutoBootstrap()
        {
            if (FindFirstObjectByType<NetworkReporter>() != null) return;
            var go = new GameObject("NetworkReporter");
            go.AddComponent<NetworkReporter>();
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
        }

        private void Start()
        {
            SubscribeEvents();
        }

        private void OnDestroy()
        {
            UnsubscribeEvents();
        }

        private void SubscribeEvents()
        {
            if (GameManager.Instance != null)
            {
                GameManager.Instance.OnStateChanged += OnStateChanged;
                GameManager.Instance.OnHpChanged += OnHpChanged;
                GameManager.Instance.OnScoreChanged += OnScoreChanged;
                GameManager.Instance.OnWaveChanged += OnWaveChanged;
                GameManager.Instance.OnMonsterKilledCountChanged += OnMonstersKilledChanged;
            }
            if (GestureController.Instance != null)
            {
                GestureController.Instance.OnGestureExecuted += OnGestureExecuted;
            }
        }

        private void UnsubscribeEvents()
        {
            if (GameManager.Instance != null)
            {
                GameManager.Instance.OnStateChanged -= OnStateChanged;
                GameManager.Instance.OnHpChanged -= OnHpChanged;
                GameManager.Instance.OnScoreChanged -= OnScoreChanged;
                GameManager.Instance.OnWaveChanged -= OnWaveChanged;
                GameManager.Instance.OnMonsterKilledCountChanged -= OnMonstersKilledChanged;
            }
            if (GestureController.Instance != null)
            {
                GestureController.Instance.OnGestureExecuted -= OnGestureExecuted;
            }
        }

        private void OnStateChanged(GameState state) => EnqueueFeed(FeedGameState, state.ToString());
        private void OnHpChanged(int hp) => EnqueueFeed(FeedPlayerHp, hp.ToString());
        private void OnScoreChanged(int score) => EnqueueFeed(FeedScore, score.ToString());
        private void OnWaveChanged(int wave) => EnqueueFeed(FeedWave, wave.ToString());
        private void OnMonstersKilledChanged(int count) => EnqueueFeed(FeedMonstersKilled, count.ToString());
        private void OnGestureExecuted(string gesture) => EnqueueFeed(FeedLastGesture, gesture);

        public void SetOnlineEnabled(bool on)
        {
            config.enabled = on;
            if (!on)
            {
                pendingBatch.Clear();
                sendQueue.Clear();
            }
        }

        public void EnqueueFeed(string feedKey, string value)
        {
            if (!config.enabled) return;
            pendingBatch[feedKey] = value;
        }

        private void Update()
        {
            if (!config.enabled) return;

            if (Time.unscaledTime >= nextFlushTime && pendingBatch.Count > 0)
            {
                nextFlushTime = Time.unscaledTime + Mathf.Max(0.5f, config.batchIntervalSeconds);
                FlushBatchToQueue();
            }

            if (!isSending && sendQueue.Count > 0 && CanSendNow())
            {
                StartCoroutine(ProcessQueueCoroutine());
            }
        }

        private void FlushBatchToQueue()
        {
            if (config.useBackendProxy)
            {
                // Khi dùng Backend Docker, gom cả batch thành 1 payload JSON gửi 1 request
                string json = BuildBackendBatchJson(pendingBatch);
                pendingBatch.Clear();
                sendQueue.Enqueue(new KeyValuePair<string, string>("__batch__", json));
            }
            else
            {
                foreach (var kv in pendingBatch)
                {
                    sendQueue.Enqueue(kv);
                }
                pendingBatch.Clear();
            }
        }

        private bool CanSendNow()
        {
            float cutoff = Time.unscaledTime - 60f;
            while (sentTimestamps.Count > 0 && sentTimestamps.Peek() < cutoff)
            {
                sentTimestamps.Dequeue();
            }
            return sentTimestamps.Count < config.maxDataPointsPerMinute;
        }

        private IEnumerator ProcessQueueCoroutine()
        {
            isSending = true;

            while (config.enabled && sendQueue.Count > 0)
            {
                if (!CanSendNow())
                {
                    yield return new WaitForSecondsRealtime(1.0f);
                    continue;
                }

                var item = sendQueue.Dequeue();
                yield return SendWithRetryCoroutine(item.Key, item.Value);
            }

            isSending = false;
        }

        private IEnumerator SendWithRetryCoroutine(string feedKey, string valueOrJson)
        {
            string url;
            string bodyJson;
            string headerName;
            string headerVal;

            if (config.useBackendProxy)
            {
                if (string.IsNullOrEmpty(config.backendUrl)) yield break;
                url = config.backendUrl;
                bodyJson = valueOrJson;
                headerName = "X-Game-Key";
                headerVal = config.backendGameApiKey;
            }
            else
            {
                if (string.IsNullOrEmpty(config.adafruitUsername) || string.IsNullOrEmpty(config.adafruitIoKey))
                {
                    Debug.LogWarning("[NetworkReporter] Thiếu adafruitUsername hoặc adafruitIoKey.");
                    yield break;
                }
                url = $"https://io.adafruit.com/api/v2/{config.adafruitUsername}/feeds/{feedKey}/data";
                bodyJson = $"{{\"value\":\"{EscapeJson(valueOrJson)}\"}}";
                headerName = "X-AIO-Key";
                headerVal = config.adafruitIoKey;
            }

            for (int attempt = 0; attempt <= config.maxRetryCount; attempt++)
            {
                if (!config.enabled) yield break;

                using (var req = new UnityWebRequest(url, "POST"))
                {
                    byte[] raw = Encoding.UTF8.GetBytes(bodyJson);
                    req.uploadHandler = new UploadHandlerRaw(raw);
                    req.downloadHandler = new DownloadHandlerBuffer();
                    req.SetRequestHeader("Content-Type", "application/json");
                    if (!string.IsNullOrEmpty(headerVal))
                    {
                        req.SetRequestHeader(headerName, headerVal);
                    }
                    req.timeout = 8;

                    yield return req.SendWebRequest();

                    if (req.result == UnityWebRequest.Result.Success)
                    {
                        sentTimestamps.Enqueue(Time.unscaledTime);
                        yield break;
                    }

                    // Không retry nếu lỗi 4xx (trừ 429 Too Many Requests)
                    if (req.responseCode >= 400 && req.responseCode < 500 && req.responseCode != 429)
                    {
                        Debug.LogWarning($"[NetworkReporter] Lỗi client {req.responseCode}: {req.error}");
                        yield break;
                    }

                    if (attempt < config.maxRetryCount)
                    {
                        float backoff = Mathf.Pow(2f, attempt); // 1s, 2s, 4s
                        yield return new WaitForSecondsRealtime(backoff);
                    }
                    else
                    {
                        Debug.LogWarning($"[NetworkReporter] Gửi thất bại sau {config.maxRetryCount} lần retry: {req.error}");
                    }
                }
            }
        }

        private static string BuildBackendBatchJson(Dictionary<string, string> batch)
        {
            var sb = new StringBuilder();
            sb.Append("{\"events\":{");
            bool first = true;
            foreach (var kv in batch)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(EscapeJson(kv.Key)).Append("\":\"")
                  .Append(EscapeJson(kv.Value)).Append('"');
            }
            sb.Append("}}");
            return sb.ToString();
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }
    }
}
