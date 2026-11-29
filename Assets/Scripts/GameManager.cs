using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace ARMonsterHunter
{
    public enum GameState
    {
        Menu,
        Calibrate,
        Playing,
        Paused,
        GameOver
    }

    /// <summary>
    /// BƯỚC 3: Quản lý vòng đời game (Menu / Calibrate / Playing / Paused / GameOver),
    /// dựng toàn bộ scene & uGUI bằng code, wave & spawner, object pooling, âm thanh tổng hợp và tối ưu FPS.
    /// </summary>
    public class GameManager : MonoBehaviour
    {
        public static GameManager Instance { get; private set; }

        public GameState CurrentState { get; private set; } = GameState.Menu;
        public int PlayerHp { get; private set; } = 100;
        public int Score { get; private set; }
        public int HighScore { get; private set; }
        public int CurrentWave { get; private set; }
        public int MonstersKilled { get; private set; }
        public float CalibratedHandScale { get; private set; } = 0.2f;
        public int WallCharges { get; private set; }
        public int RockCharges { get; private set; }
        public float SwordTimeRemaining { get; private set; }
        public bool HasSword => SwordTimeRemaining > 0f;
        public float MatchDurationSeconds = 90f;
        public float TimeRemaining { get; private set; }
        public bool IsVictory { get; private set; }

        // Events để NetworkReporter (BƯỚC 4) lắng nghe không cần sửa GameManager
        public event Action<GameState> OnStateChanged;
        public event Action<int> OnHpChanged;
        public event Action<int> OnScoreChanged;
        public event Action<int> OnWaveChanged;
        public event Action<int> OnMonsterKilledCountChanged;

        private const string HighScoreKey = "ARMonsterHunter_HighScore";
        private const int MaxActiveThrowables = 5;

        // Pools
        private readonly Queue<Monster> gobblerPool = new Queue<Monster>();
        private readonly Queue<Monster> spitterPool = new Queue<Monster>();
        private readonly Queue<Projectile> projectilePool = new Queue<Projectile>();
        private readonly Queue<Throwable> cratePool = new Queue<Throwable>();
        private readonly Queue<Throwable> rockPool = new Queue<Throwable>();
        private readonly Queue<Throwable> orbPool = new Queue<Throwable>();
        private readonly List<Throwable> activeThrowables = new List<Throwable>();
        private readonly List<ParticleSystem> fxPool = new List<ParticleSystem>();
        private readonly Queue<HeartPickup> heartPool = new Queue<HeartPickup>();
        private Wall playerWall;
        private ForceWave playerForceWave;

        // Spawner & Wave
        private int waveGobblersLeft;
        private int waveSpittersLeft;
        private float nextSpawnTime;
        private float waveRestUntil;
        private bool inWaveRest;
        private float nextThrowableRespawnTime;

        // Hiệu chỉnh 3s
        private float calibrateTimer;
        private float calibrateScaleSum;
        private int calibrateSamples;

        // Camera shake & Flash đỏ
        private Camera mainCam;
        private Vector3 camBasePos;
        private float shakeTimer;
        private Image redFlashImage;
        private float redFlashAlpha;

        // Âm thanh tổng hợp
        private AudioSource sfxSource;
        private AudioClip sfxGrab, sfxThrow, sfxHit, sfxHurt, sfxSkill, sfxHeart;

        // Hiệu năng tự động
        private float lowFpsDuration;
        private bool qualityReduced;

        // Thông báo thu vật phẩm (Toast)
        private float toastUntil;
        private string toastMessage;
        private Color toastColor = Color.white;

        // uGUI
        private Canvas uiCanvas;
        private GameObject menuPanel, guidePanel, calibratePanel, hudPanel, pausePanel, gameOverPanel;
        private Text hudHpText, hudScoreText, hudTimeText, hudWaveText, hudHandWarningText;
        private Text hudSwordSlotText, hudRockSlotText, hudWallSlotText, hudForceSlotText;
        private Image hudHpFill, hudSwordSlotBg, hudRockSlotBg, hudWallSlotBg, hudForceSlotBg;
        private Text menuHighScoreText, calibrateTimerText, gameOverTitleText, gameOverSummaryText;
        private Font uiFont;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void BootstrapGame()
        {
            if (FindFirstObjectByType<GameManager>() != null) return;

            var gmGo = new GameObject("GameManager");
            gmGo.AddComponent<GameManager>();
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

            HighScore = PlayerPrefs.GetInt(HighScoreKey, 0);
            uiFont = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            if (uiFont == null) uiFont = Resources.GetBuiltinResource<Font>("Arial.ttf");

            EnsureCoreSceneObjects();
            InitAudioClips();
            PrewarmPools();
            BuildUI();
        }

        private void Start()
        {
            if (GestureController.Instance != null)
            {
                GestureController.Instance.OnWallGesture += HandleWallGesture;
                GestureController.Instance.OnForceWaveGesture += HandleForceWaveGesture;
            }

            SetState(GameState.Menu);
        }

        private void OnDestroy()
        {
            if (GestureController.Instance != null)
            {
                GestureController.Instance.OnWallGesture -= HandleWallGesture;
                GestureController.Instance.OnForceWaveGesture -= HandleForceWaveGesture;
            }
        }

        private void Update()
        {
            UpdateCameraShakeAndFlash();
            MonitorPerformance();

            if (Input.GetKeyDown(KeyCode.Escape))
            {
                if (CurrentState == GameState.Playing) SetState(GameState.Paused);
                else if (CurrentState == GameState.Paused) SetState(GameState.Playing);
            }

            switch (CurrentState)
            {
                case GameState.Calibrate:
                    UpdateCalibrate();
                    break;
                case GameState.Playing:
                    if (SwordTimeRemaining > 0f)
                        SwordTimeRemaining = Mathf.Max(0f, SwordTimeRemaining - Time.deltaTime);
                    TimeRemaining = Mathf.Max(0f, TimeRemaining - Time.deltaTime);
                    if (TimeRemaining <= 0f && PlayerHp > 0)
                    {
                        IsVictory = true;
                        SetState(GameState.GameOver);
                        break;
                    }
                    UpdateWaveSpawner();
                    UpdateThrowableRespawn();
                    UpdateHud();
                    break;
            }
        }

        #region Dựng Scene & Audio tổng hợp

        private void EnsureCoreSceneObjects()
        {
            // Đảm bảo HandTracker & GestureController tồn tại
            if (FindFirstObjectByType<HandTracker>() == null)
                new GameObject("HandTracker").AddComponent<HandTracker>();

            if (FindFirstObjectByType<GestureController>() == null)
                new GameObject("GestureController").AddComponent<GestureController>();

            mainCam = Camera.main;
            if (mainCam != null) camBasePos = mainCam.transform.position;

            // Ánh sáng
            if (FindFirstObjectByType<Light>() == null)
            {
                var lightGo = new GameObject("Directional Light");
                var light = lightGo.AddComponent<Light>();
                light.type = LightType.Directional;
                light.intensity = 1.15f;
                lightGo.transform.rotation = Quaternion.Euler(45f, -30f, 0f);
            }

            // Mặt sàn vật lý ở y = 0 (ẩn mặc định để không che hình camera, dùng BoxCollider dày để đồ vật không bao giờ lọt sàn)
            if (GameObject.Find("PhysicsFloor") == null)
            {
                var floor = new GameObject("PhysicsFloor");
                floor.transform.position = new Vector3(0f, -0.5f, 15f);
                var box = floor.AddComponent<BoxCollider>();
                box.size = new Vector3(40f, 1f, 60f);
            }

            // EventSystem cho nút bấm uGUI
            if (FindFirstObjectByType<EventSystem>() == null)
            {
                var esGo = new GameObject("EventSystem");
                esGo.AddComponent<EventSystem>();
                esGo.AddComponent<StandaloneInputModule>();
            }

            sfxSource = gameObject.AddComponent<AudioSource>();
            sfxSource.playOnAwake = false;
        }

        private void InitAudioClips()
        {
            sfxGrab = CreateToneClip("SfxGrab", 520f, 760f, 0.08f, false);
            sfxThrow = CreateToneClip("SfxThrow", 420f, 180f, 0.14f, false);
            sfxHit = CreateToneClip("SfxHit", 180f, 90f, 0.15f, true);
            sfxHurt = CreateToneClip("SfxHurt", 140f, 70f, 0.22f, true);
            sfxSkill = CreateToneClip("SfxSkill", 300f, 880f, 0.25f, false);
            sfxHeart = CreateToneClip("SfxHeart", 660f, 1180f, 0.16f, false);
        }

        private AudioClip CreateToneClip(string clipName, float freqStart, float freqEnd, float duration, bool addNoise)
        {
            const int sampleRate = 22050;
            int samples = Mathf.Max(1, Mathf.RoundToInt(sampleRate * duration));
            float[] data = new float[samples];
            float phase = 0f;

            for (int i = 0; i < samples; i++)
            {
                float t = i / (float)samples;
                float freq = Mathf.Lerp(freqStart, freqEnd, t);
                phase += 2f * Mathf.PI * freq / sampleRate;
                float env = 1f - t;
                float val = Mathf.Sin(phase) * 0.35f;
                if (addNoise) val += UnityEngine.Random.Range(-0.25f, 0.25f);
                data[i] = val * env;
            }

            var clip = AudioClip.Create(clipName, samples, 1, sampleRate, false);
            clip.SetData(data, 0);
            return clip;
        }

        public void PlaySfxGrab() => sfxSource?.PlayOneShot(sfxGrab, 0.6f);
        public void PlaySfxThrow() => sfxSource?.PlayOneShot(sfxThrow, 0.7f);
        public void PlaySfxHit() => sfxSource?.PlayOneShot(sfxHit, 0.8f);
        public void PlaySfxHeart() => sfxSource?.PlayOneShot(sfxHeart, 0.85f);

        #endregion

        #region Object Pooling

        private void PrewarmPools()
        {
            var poolRoot = new GameObject("EntityPools").transform;
            poolRoot.SetParent(transform, false);

            for (int i = 0; i < 12; i++) gobblerPool.Enqueue(CreateMonster(MonsterType.Gobbler, poolRoot));
            for (int i = 0; i < 6; i++) spitterPool.Enqueue(CreateMonster(MonsterType.Spitter, poolRoot));
            for (int i = 0; i < 12; i++) projectilePool.Enqueue(CreateProjectile(poolRoot));
            for (int i = 0; i < 4; i++) cratePool.Enqueue(CreateThrowable(ThrowableType.Crate, poolRoot));
            for (int i = 0; i < 4; i++) rockPool.Enqueue(CreateThrowable(ThrowableType.Rock, poolRoot));
            for (int i = 0; i < 4; i++) orbPool.Enqueue(CreateThrowable(ThrowableType.Orb, poolRoot));
            for (int i = 0; i < 10; i++) heartPool.Enqueue(CreateHeartPickup(poolRoot));

            // Tường chắn (to, màu xanh ngọc nổi bật để dễ nhận biết)
            GameObject wallGo = PrefabHelper.InstantiateOrFallback(
                "FX/Wall", PrimitiveType.Cube, new Color(0.1f, 0.85f, 1f, 0.7f), new Vector3(3.6f, 2.5f, 0.35f), poolRoot
            );
            wallGo.name = "PlayerWall";
            var wallMr = wallGo.GetComponentInChildren<MeshRenderer>();
            if (wallMr != null)
            {
                // Dùng shader trong suốt nếu là cube fallback để nhìn xuyên qua được quái phía sau
                var shader = Shader.Find("Sprites/Default");
                if (shader != null && Resources.Load<GameObject>("FX/Wall") == null)
                {
                    wallMr.material = new Material(shader) { color = new Color(0.1f, 0.85f, 1f, 0.55f) };
                }
            }
            playerWall = wallGo.AddComponent<Wall>();
            wallGo.SetActive(false);

            // Trường lực
            GameObject waveGo = PrefabHelper.InstantiateOrFallback(
                "FX/ForceWave", PrimitiveType.Sphere, new Color(0.4f, 1f, 0.85f, 0.45f), Vector3.one, poolRoot
            );
            waveGo.name = "PlayerForceWave";
            var waveCol = waveGo.GetComponent<Collider>();
            if (waveCol != null) Destroy(waveCol);
            playerForceWave = waveGo.AddComponent<ForceWave>();
            waveGo.SetActive(false);

            // Particle FX Pool
            for (int i = 0; i < 8; i++)
            {
                fxPool.Add(CreateHitParticle(poolRoot));
            }
        }

        private Monster CreateMonster(MonsterType type, Transform parent)
        {
            string path = type == MonsterType.Gobbler ? "Monsters/Gobbler" : "Monsters/Spitter";
            PrimitiveType prim = type == MonsterType.Gobbler ? PrimitiveType.Capsule : PrimitiveType.Cube;
            Color col = type == MonsterType.Gobbler ? new Color(0.9f, 0.25f, 0.2f) : new Color(0.75f, 0.2f, 0.9f);
            Vector3 size = type == MonsterType.Gobbler ? new Vector3(1.6f, 2.2f, 1.6f) : new Vector3(1.7f, 2.4f, 1.7f);

            GameObject go = PrefabHelper.InstantiateOrFallback(path, prim, col, size, parent);
            go.name = type.ToString();
            var m = go.AddComponent<Monster>();
            m.InitVisuals(type);
            go.SetActive(false);
            return m;
        }

        private Projectile CreateProjectile(Transform parent)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            go.name = "SpitterProjectile";
            go.transform.SetParent(parent, false);
            go.transform.localScale = Vector3.one * 0.55f;
            Shader unlit = Shader.Find("Unlit/Color") ?? Shader.Find("Sprites/Default");
            if (unlit != null) go.GetComponent<MeshRenderer>().material = new Material(unlit) { color = new Color(1f, 0.25f, 0.85f) };
            else go.GetComponent<MeshRenderer>().material.color = new Color(1f, 0.3f, 0.9f);
            var col = go.GetComponent<Collider>();
            if (col != null) col.isTrigger = true;
            var rb = go.AddComponent<Rigidbody>();
            rb.isKinematic = true;
            rb.useGravity = false;
            var p = go.AddComponent<Projectile>();
            go.SetActive(false);
            return p;
        }

        private Throwable CreateThrowable(ThrowableType type, Transform parent)
        {
            string path = $"Items/{type}";
            GameObject prefab = Resources.Load<GameObject>(path);
            GameObject go;

            if (prefab != null)
            {
                go = Instantiate(prefab, parent);
                PrefabHelper.NormalizeScale(go, Vector3.one * 0.95f);
                PrefabHelper.EnsureFitCollider(go);
            }
            else
            {
                go = BuildCompositeThrowableVisual(type, parent);
            }

            go.name = type.ToString();
            var t = go.AddComponent<Throwable>();
            t.InitVisuals(type);
            go.SetActive(false);
            return t;
        }

        private GameObject BuildCompositeThrowableVisual(ThrowableType type, Transform parent)
        {
            var root = new GameObject(type.ToString());
            root.transform.SetParent(parent, false);
            var col = root.AddComponent<BoxCollider>();
            col.size = Vector3.one * 0.9f;

            if (type == ThrowableType.Crate)
            {
                // Thùng gỗ: thân nâu + khung viền gỗ đậm
                var body = GameObject.CreatePrimitive(PrimitiveType.Cube);
                Destroy(body.GetComponent<Collider>());
                body.transform.SetParent(root.transform, false);
                body.transform.localScale = Vector3.one * 0.78f;
                body.GetComponent<MeshRenderer>().material.color = new Color(0.72f, 0.45f, 0.2f);

                Color trimColor = new Color(0.42f, 0.24f, 0.1f);
                Vector3[] bandScales = { new Vector3(0.84f, 0.12f, 0.84f), new Vector3(0.84f, 0.84f, 0.12f), new Vector3(0.12f, 0.84f, 0.84f) };
                for (int i = 0; i < bandScales.Length; i++)
                {
                    var band = GameObject.CreatePrimitive(PrimitiveType.Cube);
                    Destroy(band.GetComponent<Collider>());
                    band.transform.SetParent(root.transform, false);
                    band.transform.localScale = bandScales[i];
                    band.GetComponent<MeshRenderer>().material.color = trimColor;
                }
            }
            else if (type == ThrowableType.Rock)
            {
                // Tảng đá: ghép nhiều khối xoay lệch tạo dáng đá tự nhiên
                Color rockMain = new Color(0.5f, 0.52f, 0.55f);
                Color rockDark = new Color(0.36f, 0.38f, 0.42f);

                var main = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                Destroy(main.GetComponent<Collider>());
                main.transform.SetParent(root.transform, false);
                main.transform.localScale = new Vector3(0.95f, 0.72f, 0.85f);
                main.GetComponent<MeshRenderer>().material.color = rockMain;

                var chunk1 = GameObject.CreatePrimitive(PrimitiveType.Cube);
                Destroy(chunk1.GetComponent<Collider>());
                chunk1.transform.SetParent(root.transform, false);
                chunk1.transform.localPosition = new Vector3(0.18f, 0.12f, 0.1f);
                chunk1.transform.localRotation = Quaternion.Euler(25f, 35f, 15f);
                chunk1.transform.localScale = Vector3.one * 0.55f;
                chunk1.GetComponent<MeshRenderer>().material.color = rockDark;

                var chunk2 = GameObject.CreatePrimitive(PrimitiveType.Cube);
                Destroy(chunk2.GetComponent<Collider>());
                chunk2.transform.SetParent(root.transform, false);
                chunk2.transform.localPosition = new Vector3(-0.2f, -0.05f, -0.12f);
                chunk2.transform.localRotation = Quaternion.Euler(-20f, 18f, 40f);
                chunk2.transform.localScale = Vector3.one * 0.48f;
                chunk2.GetComponent<MeshRenderer>().material.color = rockMain;
            }
            else // Orb -> Kiếm
            {
                // Thanh kiếm 3D: lưỡi kiếm bạc dài + chắn kiếm vàng + tay cầm nâu
                Shader unlit = Shader.Find("Unlit/Color") ?? Shader.Find("Sprites/Default");

                var blade = GameObject.CreatePrimitive(PrimitiveType.Cube);
                Destroy(blade.GetComponent<Collider>());
                blade.transform.SetParent(root.transform, false);
                blade.transform.localPosition = new Vector3(0f, 0.35f, 0f);
                blade.transform.localScale = new Vector3(0.14f, 1.15f, 0.05f);
                if (unlit != null) blade.GetComponent<MeshRenderer>().material = new Material(unlit) { color = new Color(0.75f, 0.95f, 1f) };

                var guard = GameObject.CreatePrimitive(PrimitiveType.Cube);
                Destroy(guard.GetComponent<Collider>());
                guard.transform.SetParent(root.transform, false);
                guard.transform.localPosition = new Vector3(0f, -0.22f, 0f);
                guard.transform.localScale = new Vector3(0.48f, 0.09f, 0.14f);
                guard.GetComponent<MeshRenderer>().material.color = new Color(1f, 0.8f, 0.2f);

                var grip = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                Destroy(grip.GetComponent<Collider>());
                grip.transform.SetParent(root.transform, false);
                grip.transform.localPosition = new Vector3(0f, -0.42f, 0f);
                grip.transform.localScale = new Vector3(0.09f, 0.18f, 0.09f);
                grip.GetComponent<MeshRenderer>().material.color = new Color(0.45f, 0.25f, 0.1f);

                // Nghiêng nhẹ thanh kiếm cho dễ nhìn thấy từ camera
                root.transform.localRotation = Quaternion.Euler(0f, 0f, -25f);
            }

            return root;
        }

        private HeartPickup CreateHeartPickup(Transform parent)
        {
            GameObject prefab = Resources.Load<GameObject>("Items/Heart");
            GameObject go;
            if (prefab != null)
            {
                go = Instantiate(prefab, parent);
                PrefabHelper.NormalizeScale(go, Vector3.one * 1.15f);
            }
            else
            {
                // Tạo hình trái tim rõ ràng (kích thước ~1m) để dễ chạm thu thập
                go = new GameObject("HeartPickup");
                go.transform.SetParent(parent, false);
                Color heartColor = new Color(1f, 0.2f, 0.55f);
                Shader unlit = Shader.Find("Unlit/Color");
                if (unlit == null) unlit = Shader.Find("Sprites/Default");
                Material heartMat = unlit != null ? new Material(unlit) { color = heartColor } : null;

                var left = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                Destroy(left.GetComponent<Collider>());
                left.transform.SetParent(go.transform, false);
                left.transform.localPosition = new Vector3(-0.22f, 0.18f, 0f);
                left.transform.localScale = Vector3.one * 0.52f;
                if (heartMat != null) left.GetComponent<MeshRenderer>().sharedMaterial = heartMat;
                else left.GetComponent<MeshRenderer>().material.color = heartColor;

                var right = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                Destroy(right.GetComponent<Collider>());
                right.transform.SetParent(go.transform, false);
                right.transform.localPosition = new Vector3(0.22f, 0.18f, 0f);
                right.transform.localScale = Vector3.one * 0.52f;
                if (heartMat != null) right.GetComponent<MeshRenderer>().sharedMaterial = heartMat;
                else right.GetComponent<MeshRenderer>().material.color = heartColor;

                var bottom = GameObject.CreatePrimitive(PrimitiveType.Cube);
                Destroy(bottom.GetComponent<Collider>());
                bottom.transform.SetParent(go.transform, false);
                bottom.transform.localPosition = new Vector3(0f, -0.06f, 0f);
                bottom.transform.localRotation = Quaternion.Euler(0f, 0f, 45f);
                bottom.transform.localScale = new Vector3(0.48f, 0.48f, 0.36f);
                if (heartMat != null) bottom.GetComponent<MeshRenderer>().sharedMaterial = heartMat;
                else bottom.GetComponent<MeshRenderer>().material.color = heartColor;
            }

            var heart = go.AddComponent<HeartPickup>();
            go.SetActive(false);
            return heart;
        }

        public void SpawnHeart(Vector3 pos, int points = 15)
        {
            HeartPickup h = heartPool.Count > 0 ? heartPool.Dequeue() : CreateHeartPickup(transform);
            h.Activate(pos, points);
        }

        public void ReturnHeartToPool(HeartPickup h)
        {
            h.Deactivate();
            heartPool.Enqueue(h);
        }

        private ParticleSystem CreateHitParticle(Transform parent)
        {
            GameObject prefab = Resources.Load<GameObject>("FX/Hit");
            if (prefab != null)
            {
                var inst = Instantiate(prefab, parent);
                var ps = inst.GetComponentInChildren<ParticleSystem>();
                if (ps != null)
                {
                    inst.SetActive(false);
                    return ps;
                }
            }

            var go = new GameObject("HitParticle");
            go.transform.SetParent(parent, false);
            var sys = go.AddComponent<ParticleSystem>();
            sys.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            var main = sys.main;
            main.playOnAwake = false;
            main.duration = 0.4f;
            main.startLifetime = 0.35f;
            main.startSpeed = 4.5f;
            main.startSize = 0.22f;
            main.maxParticles = 24;
            main.loop = false;

            var emission = sys.emission;
            emission.rateOverTime = 0;
            emission.SetBursts(new[] { new ParticleSystem.Burst(0f, 14) });

            var shape = sys.shape;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = 0.25f;

            var ren = go.GetComponent<ParticleSystemRenderer>();
            Shader pShader = Shader.Find("Particles/Standard Unlit") ?? Shader.Find("Sprites/Default") ?? Shader.Find("UI/Default");
            if (pShader != null) ren.material = new Material(pShader);
            go.SetActive(false);
            return sys;
        }

        public void SpawnProjectile(Vector3 pos)
        {
            Projectile p = projectilePool.Count > 0 ? projectilePool.Dequeue() : CreateProjectile(transform);
            p.Activate(pos);
        }

        public void ReturnProjectileToPool(Projectile p)
        {
            p.Deactivate();
            projectilePool.Enqueue(p);
        }

        public void ReturnMonsterToPool(Monster m)
        {
            m.Deactivate();
            if (m.monsterType == MonsterType.Gobbler) gobblerPool.Enqueue(m);
            else spitterPool.Enqueue(m);
        }

        public void ReturnThrowableToPool(Throwable t)
        {
            activeThrowables.Remove(t);
            t.Deactivate();
            if (t.itemType == ThrowableType.Crate) cratePool.Enqueue(t);
            else if (t.itemType == ThrowableType.Rock) rockPool.Enqueue(t);
            else orbPool.Enqueue(t);
        }

        public void SpawnHitEffect(Vector3 pos, bool isExplosion = false)
        {
            for (int i = 0; i < fxPool.Count; i++)
            {
                var ps = fxPool[i];
                if (!ps.gameObject.activeInHierarchy || !ps.isPlaying)
                {
                    ps.transform.position = pos;
                    var main = ps.main;
                    main.startColor = isExplosion ? new Color(0.2f, 0.9f, 1f) : new Color(1f, 0.55f, 0.1f);
                    main.startSize = isExplosion ? 0.4f : 0.22f;
                    ps.gameObject.SetActive(true);
                    ps.Play();
                    return;
                }
            }
        }

        #endregion

        #region State Machine & Gameplay

        public void SetState(GameState newState)
        {
            CurrentState = newState;
            Time.timeScale = (newState == GameState.Paused) ? 0f : 1f;

            menuPanel.SetActive(newState == GameState.Menu);
            guidePanel.SetActive(false);
            calibratePanel.SetActive(newState == GameState.Calibrate);
            hudPanel.SetActive(newState == GameState.Playing);
            pausePanel.SetActive(newState == GameState.Paused);
            gameOverPanel.SetActive(newState == GameState.GameOver);

            if (newState == GameState.Calibrate)
            {
                calibrateTimer = 3.0f;
                calibrateScaleSum = 0f;
                calibrateSamples = 0;
            }
            else if (newState == GameState.GameOver)
            {
                if (Score > HighScore)
                {
                    HighScore = Score;
                    PlayerPrefs.SetInt(HighScoreKey, HighScore);
                    PlayerPrefs.Save();
                }
                if (gameOverTitleText != null)
                {
                    gameOverTitleText.text = IsVictory ? "CHIẾN THẮNG!" : "THUA CUỘC!";
                    gameOverTitleText.color = IsVictory ? Color.green : new Color(1f, 0.35f, 0.35f);
                }
                string reason = IsVictory ? "Bạn đã sống sót hết giờ!" : "Bạn đã hết máu trước khi hết giờ!";
                gameOverSummaryText.text = $"{reason}\n\nĐiểm: {Score}\nWave đạt được: {CurrentWave}\nĐiểm cao: {HighScore}";
            }

            OnStateChanged?.Invoke(newState);
        }

        public void StartNewGameFlow()
        {
            ResetGameplayData();
            SetState(GameState.Calibrate);
        }

        private void ResetGameplayData()
        {
            GestureController.Instance?.ForceReleaseGrabbed();

            for (int i = Monster.ActiveMonsters.Count - 1; i >= 0; i--)
                ReturnMonsterToPool(Monster.ActiveMonsters[i]);

            for (int i = activeThrowables.Count - 1; i >= 0; i--)
                ReturnThrowableToPool(activeThrowables[i]);

            for (int i = HeartPickup.ActiveHearts.Count - 1; i >= 0; i--)
                ReturnHeartToPool(HeartPickup.ActiveHearts[i]);

            if (playerWall != null) playerWall.gameObject.SetActive(false);

            PlayerHp = 100;
            Score = 0;
            CurrentWave = 0;
            MonstersKilled = 0;
            WallCharges = 0;
            RockCharges = 0;
            SwordTimeRemaining = 0f;
            TimeRemaining = MatchDurationSeconds;
            IsVictory = false;

            OnHpChanged?.Invoke(PlayerHp);
            OnScoreChanged?.Invoke(Score);
            OnWaveChanged?.Invoke(CurrentWave);
            OnMonsterKilledCountChanged?.Invoke(MonstersKilled);
        }

        private void UpdateCalibrate()
        {
            calibrateTimer -= Time.unscaledDeltaTime;
            var hand = HandTracker.Instance?.PrimaryHand;
            if (hand != null && hand.isTracked && hand.handScale > 0.02f)
            {
                calibrateScaleSum += hand.handScale;
                calibrateSamples++;
            }

            calibrateTimerText.text =
                $"HIỆU CHỈNH BÀN TAY ({Mathf.CeilToInt(Mathf.Max(0f, calibrateTimer))}s)\n\n" +
                "Giơ bàn tay mở trước camera ở khoảng cách 50–80cm";

            if (calibrateTimer <= 0f)
            {
                if (calibrateSamples > 0)
                    CalibratedHandScale = calibrateScaleSum / calibrateSamples;

                StartNextWave();
                SetState(GameState.Playing);
            }
        }

        private void StartNextWave()
        {
            CurrentWave++;
            waveGobblersLeft = 3 + 2 * CurrentWave;
            waveSpittersLeft = CurrentWave >= 2 ? Mathf.FloorToInt(CurrentWave / 2f) : 0;
            inWaveRest = false;
            nextSpawnTime = Time.time + 0.5f;
            OnWaveChanged?.Invoke(CurrentWave);
        }

        private void UpdateWaveSpawner()
        {
            if (inWaveRest)
            {
                if (Time.time >= waveRestUntil) StartNextWave();
                return;
            }

            if (waveGobblersLeft <= 0 && waveSpittersLeft <= 0)
            {
                if (Monster.ActiveMonsters.Count == 0)
                {
                    inWaveRest = true;
                    waveRestUntil = Time.time + 3.0f; // Nghỉ 3s giữa các wave
                }
                return;
            }

            if (Time.time >= nextSpawnTime)
            {
                float speedMult = 1f + 0.05f * CurrentWave;
                bool spawnSpitter = waveSpittersLeft > 0 && (waveGobblersLeft <= 0 || UnityEngine.Random.value < 0.3f);

                if (spawnSpitter)
                {
                    waveSpittersLeft--;
                    Monster m = spitterPool.Count > 0 ? spitterPool.Dequeue() : CreateMonster(MonsterType.Spitter, transform);
                    m.Activate(GetRandomMonsterSpawnPos(), speedMult);
                }
                else if (waveGobblersLeft > 0)
                {
                    waveGobblersLeft--;
                    Monster m = gobblerPool.Count > 0 ? gobblerPool.Dequeue() : CreateMonster(MonsterType.Gobbler, transform);
                    m.Activate(GetRandomMonsterSpawnPos(), speedMult);
                }

                // Spawn rải đều theo thời gian
                nextSpawnTime = Time.time + Mathf.Max(0.75f, 1.8f - CurrentWave * 0.08f);
            }
        }

        private Vector3 GetRandomMonsterSpawnPos()
        {
            // Spawn trên mặt sàn (y = 0) từ hai bên và giữa ở z = 25..30
            float[] lanes = { -5f, -2.5f, 0f, 2.5f, 5f };
            float x = lanes[UnityEngine.Random.Range(0, lanes.Length)] + UnityEngine.Random.Range(-0.6f, 0.6f);
            float z = UnityEngine.Random.Range(25f, 30f);
            return new Vector3(x, 0.0f, z);
        }

        private void UpdateThrowableRespawn()
        {
            if (activeThrowables.Count >= MaxActiveThrowables) return;
            if (Time.time < nextThrowableRespawnTime) return;

            nextThrowableRespawnTime = Time.time + 3.0f; // Respawn mỗi 3s nếu thiếu
            while (activeThrowables.Count < MaxActiveThrowables)
            {
                SpawnOneThrowable();
            }
        }

        private void SpawnOneThrowable()
        {
            int r = UnityEngine.Random.Range(0, 3);
            Throwable t;
            if (r == 0) t = cratePool.Count > 0 ? cratePool.Dequeue() : CreateThrowable(ThrowableType.Crate, transform);
            else if (r == 1) t = rockPool.Count > 0 ? rockPool.Dequeue() : CreateThrowable(ThrowableType.Rock, transform);
            else t = orbPool.Count > 0 ? orbPool.Dequeue() : CreateThrowable(ThrowableType.Orb, transform);

            // Spawn ở độ cao y = 2.0f và x gọn trong khung hình (kể cả màn hình dọc 9:16) để rơi xuống sàn ngay trước mặt
            float side = UnityEngine.Random.value < 0.5f ? -1f : 1f;
            float x = side * UnityEngine.Random.Range(0.55f, 1.15f);
            float y = UnityEngine.Random.Range(1.6f, 2.2f);
            float z = UnityEngine.Random.Range(4.2f, 5.8f);

            t.Activate(new Vector3(x, y, z));
            activeThrowables.Add(t);
        }

        public void DamagePlayer(int dmg)
        {
            if (CurrentState != GameState.Playing) return;

            PlayerHp = Mathf.Max(0, PlayerHp - dmg);
            OnHpChanged?.Invoke(PlayerHp);

            shakeTimer = 0.22f;
            redFlashAlpha = 0.5f;
            sfxSource?.PlayOneShot(sfxHurt, 0.9f);

            if (PlayerHp <= 0)
            {
                IsVictory = false;
                SetState(GameState.GameOver);
            }
        }

        public void ShowToast(string msg, Color color, float duration = 1.6f)
        {
            toastMessage = msg;
            toastColor = color;
            toastUntil = Time.time + duration;
        }

        public void GrantSword(float duration)
        {
            SwordTimeRemaining += duration;
            ShowToast($"ĐÃ THU KIẾM! (+{duration:F0}s)", new Color(0.25f, 0.95f, 1f));
        }

        public void GrantWallCharge(int count = 1)
        {
            WallCharges += count;
            ShowToast($"ĐÃ THU TƯỜNG CHẮN! (x{WallCharges})", new Color(0.3f, 1f, 0.8f));
        }

        public void GrantRockCharge(int count = 1)
        {
            RockCharges += count;
            ShowToast($"ĐÃ THU ĐÁ! (x{RockCharges})", new Color(1f, 0.85f, 0.3f));
        }

        public bool ConsumeWallCharge()
        {
            if (WallCharges <= 0) return false;
            WallCharges--;
            return true;
        }

        public bool ConsumeRockCharge()
        {
            if (RockCharges <= 0) return false;
            RockCharges--;
            return true;
        }

        public Throwable PopRockForThrow(Vector3 spawnPos)
        {
            if (!ConsumeRockCharge()) return null;
            Throwable t = rockPool.Count > 0 ? rockPool.Dequeue() : CreateThrowable(ThrowableType.Rock, transform);
            t.Activate(spawnPos);
            activeThrowables.Add(t);
            return t;
        }

        public void AddScore(int points)
        {
            Score += points;
            OnScoreChanged?.Invoke(Score);
            ShowToast($"+{points} ĐIỂM (TRÁI TIM)!", new Color(1f, 0.45f, 0.78f), 1.3f);
        }

        public void OnMonsterKilled(Monster m)
        {
            Score += m.scoreValue;
            MonstersKilled++;
            OnScoreChanged?.Invoke(Score);
            OnMonsterKilledCountChanged?.Invoke(MonstersKilled);
            SpawnHeart(m.transform.position, 15);
        }

        private void HandleWallGesture(Vector3 pos)
        {
            if (CurrentState != GameState.Playing || playerWall == null) return;
            playerWall.Activate(pos);
            sfxSource?.PlayOneShot(sfxSkill, 0.7f);
        }

        private void HandleForceWaveGesture(Vector3 origin)
        {
            if (CurrentState != GameState.Playing || playerForceWave == null) return;
            // Đặt tâm sóng ở z = 4.5f trước mặt người chơi để đẩy lùi quái đang áp sát
            playerForceWave.Trigger(new Vector3(0f, 1.0f, 4.5f));
            sfxSource?.PlayOneShot(sfxSkill, 0.8f);
        }

        #endregion

        #region Camera Shake, Flash & Hiệu năng

        private void UpdateCameraShakeAndFlash()
        {
            if (mainCam != null)
            {
                if (shakeTimer > 0f)
                {
                    shakeTimer -= Time.unscaledDeltaTime;
                    mainCam.transform.position = camBasePos + UnityEngine.Random.insideUnitSphere * 0.08f;
                }
                else
                {
                    mainCam.transform.position = camBasePos;
                }
            }

            if (redFlashImage != null && redFlashAlpha > 0f)
            {
                redFlashAlpha = Mathf.Max(0f, redFlashAlpha - Time.unscaledDeltaTime * 1.8f);
                redFlashImage.color = new Color(1f, 0f, 0f, redFlashAlpha);
            }
        }

        private void MonitorPerformance()
        {
            if (qualityReduced || CurrentState != GameState.Playing) return;

            float fps = 1f / Mathf.Max(0.0001f, Time.unscaledDeltaTime);
            if (fps < 24f)
            {
                lowFpsDuration += Time.unscaledDeltaTime;
                if (lowFpsDuration >= 3.0f)
                {
                    qualityReduced = true;
                    HandTracker.Instance?.SetDetectionResolution(320, 240);
                    for (int i = 0; i < fxPool.Count; i++)
                    {
                        var main = fxPool[i].main;
                        main.maxParticles = 10;
                    }
                    Debug.Log("[GameManager] FPS < 24 liên tục 3s -> tự động giảm độ phân giải nhận diện & particle.");
                }
            }
            else
            {
                lowFpsDuration = 0f;
            }
        }

        #endregion

        #region Tạo toàn bộ uGUI bằng code

        private void BuildUI()
        {
            var canvasGo = new GameObject("GameUICanvas");
            canvasGo.transform.SetParent(transform, false);
            uiCanvas = canvasGo.AddComponent<Canvas>();
            // Dùng ScreenSpaceCamera để khớp 100% khung hình trên cả Device Simulator, Windows và Android
            uiCanvas.renderMode = mainCam != null ? RenderMode.ScreenSpaceCamera : RenderMode.ScreenSpaceOverlay;
            if (mainCam != null)
            {
                uiCanvas.worldCamera = mainCam;
                uiCanvas.planeDistance = 0.5f;
            }
            uiCanvas.sortingOrder = 100;

            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1080f, 1920f);
            scaler.matchWidthOrHeight = 0.5f;
            canvasGo.AddComponent<GraphicRaycaster>();

            // Flash đỏ toàn màn hình (không chặn raycast)
            var flashGo = new GameObject("RedFlash");
            flashGo.transform.SetParent(uiCanvas.transform, false);
            redFlashImage = flashGo.AddComponent<Image>();
            redFlashImage.color = new Color(1f, 0f, 0f, 0f);
            redFlashImage.raycastTarget = false;
            StretchFull(redFlashImage.rectTransform);

            BuildMenuPanel();
            BuildGuidePanel();
            BuildCalibratePanel();
            BuildHudPanel();
            BuildPausePanel();
            BuildGameOverPanel();
        }

        private void BuildMenuPanel()
        {
            menuPanel = CreatePanel("MenuPanel", new Color(0.03f, 0.05f, 0.1f, 0.78f));
            var card = CreateCard(menuPanel.transform, new Vector2(0f, 0f), new Vector2(780f, 920f), new Color(0.07f, 0.11f, 0.18f, 0.94f));

            CreateText(card.transform, "AR MONSTER\nHUNTER", 62, new Vector2(0f, 300f), new Vector2(720f, 160f), new Color(0.2f, 0.92f, 1f));
            menuHighScoreText = CreateText(card.transform, $"ĐIỂM CAO: {HighScore}", 32, new Vector2(0f, 165f), new Vector2(600f, 55f), new Color(1f, 0.84f, 0.25f));
            CreateText(card.transform, "Đứng cách camera 50–80cm, đủ ánh sáng", 24, new Vector2(0f, 100f), new Vector2(700f, 60f), new Color(0.8f, 0.86f, 0.95f));

            CreateButton(card.transform, "BẮT ĐẦU CHƠI", new Vector2(0f, -20f), new Vector2(460f, 96f), new Color(0.12f, 0.72f, 0.42f), StartNewGameFlow);
            CreateButton(card.transform, "HƯỚNG DẪN CỬ CHỈ", new Vector2(0f, -145f), new Vector2(460f, 82f), new Color(0.18f, 0.48f, 0.85f), () => { menuPanel.SetActive(false); guidePanel.SetActive(true); });
            CreateButton(card.transform, "ĐỔI CAMERA", new Vector2(0f, -260f), new Vector2(460f, 78f), new Color(0.26f, 0.31f, 0.42f), () => HandTracker.Instance?.SwitchCamera());
        }

        private void BuildGuidePanel()
        {
            guidePanel = CreatePanel("GuidePanel", new Color(0.05f, 0.08f, 0.14f, 0.92f));
            CreateText(guidePanel.transform, "HƯỚNG DẪN 5 CỬ CHỈ", 44, new Vector2(0f, 340f), new Vector2(800f, 80f), Color.cyan);
            string guide =
                "1. LẤY KIẾM ĐỂ CHÉM: Nắm vào thanh Kiếm sáng để trang bị (15s), sau đó vung tay chém quái (+điểm & rơi Trái Tim)\n\n" +
                "2. LẤY HỘP GỖ ĐỂ DỰNG TƯỜNG: Nắm vào Hộp gỗ để tích lượt Tường, sau đó xòe rộng bàn tay (hoặc W) để dựng Tường chắn\n\n" +
                "3. THU TRÁI TIM: Chụm ngón trỏ + ngón cái (hoặc giữ chuột phải) để hút trái tim về tay nhận +15 điểm\n\n" +
                "4. NÉM ĐÁ: Nắm Tảng đá rồi mở tay để ném vào quái\n\n" +
                "5. TRƯỜNG LỰC: Tay mở, đẩy nhanh về phía camera (hoặc Space)\n\n" +
                "(Editor test: Chuột = trỏ/giữ để lấy, vẩy nhanh = chém khi có kiếm, W = Tường, Space = Trường lực)";
            CreateText(guidePanel.transform, guide, 28, new Vector2(0f, 20f), new Vector2(860f, 520f), Color.white);
            CreateButton(guidePanel.transform, "QUAY LẠI", new Vector2(0f, -340f), new Vector2(320f, 80f), new Color(0.7f, 0.25f, 0.25f), () => { guidePanel.SetActive(false); menuPanel.SetActive(true); });
        }

        private void BuildCalibratePanel()
        {
            calibratePanel = CreatePanel("CalibratePanel", new Color(0f, 0f, 0f, 0.55f));
            calibrateTimerText = CreateText(calibratePanel.transform, "HIỆU CHỈNH 3s", 38, Vector2.zero, new Vector2(860f, 220f), Color.yellow);
        }

        private void BuildHudPanel()
        {
            hudPanel = new GameObject("HudPanel");
            hudPanel.transform.SetParent(uiCanvas.transform, false);
            StretchFull(hudPanel.AddComponent<RectTransform>());

            // 1. Góc trên-trái: Thanh máu + HP
            var hpCard = CreateAnchoredPill(hudPanel.transform, new Vector2(0f, 1f), new Vector2(20f, -20f), new Vector2(320f, 76f));
            var barBgGo = new GameObject("HpBarBg");
            barBgGo.transform.SetParent(hpCard.transform, false);
            var barBg = barBgGo.AddComponent<Image>();
            barBg.color = new Color(0.15f, 0.18f, 0.24f, 1f);
            var barBgRt = barBg.rectTransform;
            barBgRt.anchoredPosition = new Vector2(0f, -14f);
            barBgRt.sizeDelta = new Vector2(280f, 20f);

            var fillGo = new GameObject("HpBarFill");
            fillGo.transform.SetParent(barBgGo.transform, false);
            hudHpFill = fillGo.AddComponent<Image>();
            hudHpFill.color = new Color(0.18f, 0.88f, 0.45f);
            hudHpFill.type = Image.Type.Filled;
            hudHpFill.fillMethod = Image.FillMethod.Horizontal;
            StretchFull(hudHpFill.rectTransform);
            hudHpText = CreateText(hpCard.transform, "HP 100 / 100", 24, new Vector2(0f, 16f), new Vector2(280f, 32f), Color.white);

            // 2. Giữa-trên: Điểm & Đồng hồ
            var scoreCard = CreateAnchoredPill(hudPanel.transform, new Vector2(0.5f, 1f), new Vector2(0f, -20f), new Vector2(280f, 84f));
            hudScoreText = CreateText(scoreCard.transform, "0", 34, new Vector2(0f, 16f), new Vector2(260f, 40f), new Color(1f, 0.88f, 0.25f));
            hudTimeText = CreateText(scoreCard.transform, "90s", 24, new Vector2(0f, -18f), new Vector2(260f, 30f), Color.white);

            // 3. Góc trên-phải: Wave + Nút Pause
            var waveCard = CreateAnchoredPill(hudPanel.transform, new Vector2(1f, 1f), new Vector2(-106f, -20f), new Vector2(180f, 76f));
            hudWaveText = CreateText(waveCard.transform, "WAVE 1", 26, Vector2.zero, new Vector2(168f, 50f), new Color(0.25f, 0.92f, 1f));

            var pauseBtn = CreateButton(hudPanel.transform, "||", Vector2.zero, new Vector2(76f, 76f), new Color(0.08f, 0.12f, 0.18f, 0.85f), () => SetState(GameState.Paused));
            var pRt = pauseBtn.GetComponent<RectTransform>();
            pRt.anchorMin = pRt.anchorMax = pRt.pivot = new Vector2(1f, 1f);
            pRt.anchoredPosition = new Vector2(-20f, -20f);

            // 4. Thanh kỹ năng/túi đồ sát cạnh dưới (4 ô gọn đẹp)
            hudSwordSlotBg = CreateHotbarSlot(hudPanel.transform, new Vector2(-330f, 22f), new Vector2(205f, 74f), "KIẾM", out hudSwordSlotText);
            hudRockSlotBg = CreateHotbarSlot(hudPanel.transform, new Vector2(-110f, 22f), new Vector2(205f, 74f), "ĐÁ", out hudRockSlotText);
            hudWallSlotBg = CreateHotbarSlot(hudPanel.transform, new Vector2(110f, 22f), new Vector2(205f, 74f), "TƯỜNG", out hudWallSlotText);
            hudForceSlotBg = CreateHotbarSlot(hudPanel.transform, new Vector2(330f, 22f), new Vector2(205f, 74f), "TRƯỜNG LỰC", out hudForceSlotText);

            // 5. Thông báo nổi phía trên thanh hotbar
            hudHandWarningText = CreateEdgeText(hudPanel.transform, "", 30, new Vector2(0f, 115f), new Vector2(0.5f, 0f), TextAnchor.LowerCenter, Color.cyan);
        }

        private void BuildPausePanel()
        {
            pausePanel = CreatePanel("PausePanel", new Color(0f, 0f, 0f, 0.78f));
            CreateText(pausePanel.transform, "TẠM DỪNG", 48, new Vector2(0f, 200f), new Vector2(600f, 90f), Color.white);
            CreateButton(pausePanel.transform, "TIẾP TỤC", new Vector2(0f, 40f), new Vector2(360f, 85f), new Color(0.15f, 0.65f, 0.35f), () => SetState(GameState.Playing));
            CreateButton(pausePanel.transform, "ĐỔI CAMERA", new Vector2(0f, -75f), new Vector2(360f, 80f), new Color(0.25f, 0.45f, 0.75f), () => HandTracker.Instance?.SwitchCamera());
            CreateButton(pausePanel.transform, "VỀ MENU", new Vector2(0f, -190f), new Vector2(360f, 80f), new Color(0.7f, 0.25f, 0.25f), () => SetState(GameState.Menu));
        }

        private void BuildGameOverPanel()
        {
            gameOverPanel = CreatePanel("GameOverPanel", new Color(0.12f, 0.03f, 0.05f, 0.88f));
            gameOverTitleText = CreateText(gameOverPanel.transform, "GAME OVER", 56, new Vector2(0f, 220f), new Vector2(700f, 100f), new Color(1f, 0.35f, 0.35f));
            gameOverSummaryText = CreateText(gameOverPanel.transform, "", 34, new Vector2(0f, 50f), new Vector2(760f, 220f), Color.white);
            CreateButton(gameOverPanel.transform, "CHƠI LẠI", new Vector2(0f, -130f), new Vector2(360f, 90f), new Color(0.15f, 0.65f, 0.35f), StartNewGameFlow);
            CreateButton(gameOverPanel.transform, "VỀ MENU", new Vector2(0f, -245f), new Vector2(360f, 80f), new Color(0.35f, 0.35f, 0.45f), () => SetState(GameState.Menu));
        }

        private void UpdateHud()
        {
            hudHpText.text = $"HP {PlayerHp} / 100";
            if (hudHpFill != null)
            {
                float ratio = Mathf.Clamp01(PlayerHp / 100f);
                hudHpFill.fillAmount = ratio;
                hudHpFill.color = ratio > 0.5f ? new Color(0.18f, 0.88f, 0.45f) : (ratio > 0.25f ? new Color(1f, 0.78f, 0.15f) : new Color(0.95f, 0.22f, 0.22f));
            }

            hudScoreText.text = $"{Score} ĐIỂM";
            if (hudTimeText != null)
            {
                int sec = Mathf.CeilToInt(TimeRemaining);
                hudTimeText.text = $"{sec / 60:00}:{sec % 60:00}";
                hudTimeText.color = sec <= 15 ? new Color(1f, 0.35f, 0.35f) : Color.white;
            }
            hudWaveText.text = inWaveRest ? $"WAVE {CurrentWave} ✓" : $"WAVE {CurrentWave}";

            if (GestureController.Instance != null)
            {
                float fCd = GestureController.Instance.ForceWaveCooldownRemaining;
                bool wallActive = playerWall != null && playerWall.gameObject.activeInHierarchy;

                UpdateSlotVisual(hudSwordSlotBg, hudSwordSlotText, HasSword,
                    HasSword ? $"{SwordTimeRemaining:F0}s" : "Trống", new Color(0.12f, 0.52f, 0.75f, 0.88f));

                UpdateSlotVisual(hudRockSlotBg, hudRockSlotText, RockCharges > 0,
                    $"x{RockCharges}", new Color(0.55f, 0.45f, 0.22f, 0.88f));

                UpdateSlotVisual(hudWallSlotBg, hudWallSlotText, wallActive || WallCharges > 0,
                    wallActive ? $"BẬT ({playerWall.hp}/5)" : $"x{WallCharges}", new Color(0.12f, 0.62f, 0.68f, 0.88f));

                UpdateSlotVisual(hudForceSlotBg, hudForceSlotText, fCd <= 0f,
                    fCd <= 0f ? "SẴN SÀNG" : $"{fCd:F1}s", new Color(0.45f, 0.28f, 0.75f, 0.88f));

                if (Time.time < toastUntil)
                {
                    hudHandWarningText.text = toastMessage;
                    hudHandWarningText.color = toastColor;
                }
                else if (wallActive)
                {
                    hudHandWarningText.text = "TƯỜNG CHẮN ĐANG BẬT!";
                    hudHandWarningText.color = Color.cyan;
                }
                else if (!GestureController.Instance.IsHandVisible)
                {
                    hudHandWarningText.text = "Đưa tay vào khung hình";
                    hudHandWarningText.color = new Color(1f, 0.45f, 0.45f);
                }
                else
                {
                    hudHandWarningText.text = "";
                }
            }
        }

        private static void UpdateSlotVisual(Image bg, Text label, bool active, string value, Color activeColor)
        {
            if (bg != null) bg.color = active ? activeColor : new Color(0.08f, 0.1f, 0.16f, 0.65f);
            if (label != null) label.text = value;
        }

        private GameObject CreateCard(Transform parent, Vector2 pos, Vector2 size, Color bgColor)
        {
            var go = new GameObject("Card");
            go.transform.SetParent(parent, false);
            var img = go.AddComponent<Image>();
            img.color = bgColor;
            var outline = go.AddComponent<Outline>();
            outline.effectColor = new Color(0.25f, 0.75f, 0.95f, 0.45f);
            outline.effectDistance = new Vector2(2f, -2f);
            var rt = img.rectTransform;
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            return go;
        }

        private GameObject CreateAnchoredPill(Transform parent, Vector2 anchor, Vector2 pos, Vector2 size)
        {
            var go = new GameObject("HudPill");
            go.transform.SetParent(parent, false);
            var img = go.AddComponent<Image>();
            img.color = new Color(0.05f, 0.08f, 0.14f, 0.75f);
            var outline = go.AddComponent<Outline>();
            outline.effectColor = new Color(1f, 1f, 1f, 0.15f);
            outline.effectDistance = new Vector2(1.5f, -1.5f);
            var rt = img.rectTransform;
            rt.anchorMin = rt.anchorMax = rt.pivot = anchor;
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;
            return go;
        }

        private Image CreateHotbarSlot(Transform parent, Vector2 pos, Vector2 size, string title, out Text valueText)
        {
            var go = new GameObject($"Slot_{title}");
            go.transform.SetParent(parent, false);
            var img = go.AddComponent<Image>();
            img.color = new Color(0.08f, 0.1f, 0.16f, 0.65f);
            var outline = go.AddComponent<Outline>();
            outline.effectColor = new Color(1f, 1f, 1f, 0.2f);
            outline.effectDistance = new Vector2(1.5f, -1.5f);

            var rt = img.rectTransform;
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0f);
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;

            CreateText(go.transform, title, 18, new Vector2(0f, 17f), new Vector2(size.x - 10f, 26f), new Color(0.8f, 0.88f, 0.96f));
            valueText = CreateText(go.transform, "0", 24, new Vector2(0f, -13f), new Vector2(size.x - 10f, 32f), Color.white);
            return img;
        }

        private GameObject CreatePanel(string name, Color bg)
        {
            var go = new GameObject(name);
            go.transform.SetParent(uiCanvas.transform, false);
            var img = go.AddComponent<Image>();
            img.color = bg;
            StretchFull(img.rectTransform);
            return go;
        }

        private Text CreateText(Transform parent, string content, int size, Vector2 pos, Vector2 boxSize, Color color)
        {
            var go = new GameObject("Text");
            go.transform.SetParent(parent, false);
            var t = go.AddComponent<Text>();
            t.font = uiFont;
            t.text = content;
            t.fontSize = size;
            t.color = color;
            t.alignment = TextAnchor.MiddleCenter;
            t.raycastTarget = false;
            var rt = t.rectTransform;
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
            rt.localScale = Vector3.one;
            rt.anchoredPosition = pos;
            rt.sizeDelta = boxSize;
            return t;
        }

        private Text CreateEdgeText(Transform parent, string content, int size, Vector2 pos, Vector2 anchor, TextAnchor align, Color color)
        {
            var go = new GameObject("EdgeText");
            go.transform.SetParent(parent, false);
            var t = go.AddComponent<Text>();
            t.font = uiFont;
            t.text = content;
            t.fontSize = size;
            t.color = color;
            t.alignment = align;
            t.raycastTarget = false;
            var rt = t.rectTransform;
            rt.anchorMin = rt.anchorMax = rt.pivot = anchor;
            rt.anchoredPosition = pos;
            rt.sizeDelta = new Vector2(460f, 60f);
            return t;
        }

        private Button CreateButton(Transform parent, string label, Vector2 pos, Vector2 size, Color bgColor, UnityEngine.Events.UnityAction onClick)
        {
            var go = new GameObject($"Btn_{label}");
            go.transform.SetParent(parent, false);
            var img = go.AddComponent<Image>();
            img.color = bgColor;
            var btn = go.AddComponent<Button>();
            btn.onClick.AddListener(onClick);

            var rt = img.rectTransform;
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
            rt.localScale = Vector3.one;
            rt.anchoredPosition = pos;
            rt.sizeDelta = size;

            CreateText(go.transform, label, 28, Vector2.zero, size, Color.white);
            return btn;
        }

        private static void StretchFull(RectTransform rt)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.localScale = Vector3.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
        }

        #endregion
    }
}
