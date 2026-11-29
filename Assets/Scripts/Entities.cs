using System.Collections.Generic;
using UnityEngine;

namespace ARMonsterHunter
{
    public enum MonsterType { Gobbler, Spitter }
    public enum ThrowableType { Crate, Rock, Orb }

    /// <summary>
    /// Tiện ích chuẩn hóa prefab từ Resources: tự gắn Collider vừa bounds Renderer, chuẩn hóa kích thước,
    /// và kiểm tra parameter của Animator trước khi set để không lỗi nếu prefab thiếu Animator/param.
    /// </summary>
    public static class PrefabHelper
    {
        public static GameObject InstantiateOrFallback(string resourcePath, PrimitiveType fallbackType, Color fallbackColor, Vector3 targetSize, Transform parent)
        {
            GameObject prefab = Resources.Load<GameObject>(resourcePath);
            GameObject go;

            if (prefab != null)
            {
                go = Object.Instantiate(prefab, parent);
                NormalizeScale(go, targetSize);
            }
            else
            {
                go = GameObject.CreatePrimitive(fallbackType);
                go.transform.SetParent(parent, false);
                go.transform.localScale = targetSize;
                var mr = go.GetComponent<MeshRenderer>();
                if (mr != null) mr.material.color = fallbackColor;
            }

            EnsureFitCollider(go);
            return go;
        }

        public static void NormalizeScale(GameObject go, Vector3 targetSize)
        {
            var smrs = go.GetComponentsInChildren<SkinnedMeshRenderer>();
            for (int i = 0; i < smrs.Length; i++) smrs[i].updateWhenOffscreen = true;

            var renderers = go.GetComponentsInChildren<Renderer>();
            if (renderers.Length == 0) return;

            Bounds bounds = renderers[0].bounds;
            for (int i = 1; i < renderers.Length; i++) bounds.Encapsulate(renderers[i].bounds);

            float maxDim = Mathf.Max(bounds.size.x, bounds.size.y, bounds.size.z);
            float targetMax = Mathf.Max(targetSize.x, targetSize.y, targetSize.z);
            if (maxDim > 0.0001f)
            {
                float ratio = targetMax / maxDim;
                go.transform.localScale *= ratio;
            }
        }

        public static void EnsureFitCollider(GameObject go)
        {
            if (go.GetComponentInChildren<Collider>() != null) return;

            var renderers = go.GetComponentsInChildren<Renderer>();
            var box = go.AddComponent<BoxCollider>();
            if (renderers.Length == 0) return;

            Bounds worldBounds = renderers[0].bounds;
            for (int i = 1; i < renderers.Length; i++) worldBounds.Encapsulate(renderers[i].bounds);

            box.center = go.transform.InverseTransformPoint(worldBounds.center);
            Vector3 lossy = go.transform.lossyScale;
            box.size = new Vector3(
                worldBounds.size.x / Mathf.Max(0.001f, Mathf.Abs(lossy.x)),
                worldBounds.size.y / Mathf.Max(0.001f, Mathf.Abs(lossy.y)),
                worldBounds.size.z / Mathf.Max(0.001f, Mathf.Abs(lossy.z))
            );
        }

        public static void TrySetAnimatorTrigger(Animator anim, string paramName)
        {
            if (anim == null || !anim.isActiveAndEnabled || anim.runtimeAnimatorController == null) return;
            for (int i = 0; i < anim.parameterCount; i++)
            {
                var p = anim.GetParameter(i);
                if (p.name == paramName && p.type == AnimatorControllerParameterType.Trigger)
                {
                    anim.SetTrigger(paramName);
                    return;
                }
            }
        }

        public static void TrySetAnimatorBool(Animator anim, string paramName, bool value)
        {
            if (anim == null || !anim.isActiveAndEnabled || anim.runtimeAnimatorController == null) return;
            for (int i = 0; i < anim.parameterCount; i++)
            {
                var p = anim.GetParameter(i);
                if (p.name == paramName && p.type == AnimatorControllerParameterType.Bool)
                {
                    anim.SetBool(paramName, value);
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Quái vật (Gobbler cận chiến / Spitter tầm xa), hỗ trợ object pooling & hiệu ứng choáng/đẩy lùi.
    /// </summary>
    public class Monster : MonoBehaviour
    {
        public MonsterType monsterType;
        public int maxHp = 30;
        public int currentHp;
        public float moveSpeed = 1.5f;
        public int scoreValue = 10;

        private float stunUntil;
        private float nextFireTime;
        private float nextSlashHitTime;
        private bool isTelegraphing;
        private float telegraphEndTime;
        private Animator anim;
        private Renderer[] renderers;
        private readonly List<Color> baseColors = new List<Color>();

        public static readonly List<Monster> ActiveMonsters = new List<Monster>();

        public void InitVisuals(MonsterType type)
        {
            monsterType = type;
            anim = GetComponentInChildren<Animator>();
            renderers = GetComponentsInChildren<Renderer>();
            baseColors.Clear();
            for (int i = 0; i < renderers.Length; i++)
            {
                var mat = renderers[i].material;
                baseColors.Add(mat != null && mat.HasProperty("_Color") ? mat.color : Color.white);
            }
        }

        public void Activate(Vector3 spawnPos, float speedMultiplier)
        {
            transform.position = spawnPos;
            transform.rotation = Quaternion.LookRotation(Vector3.back); // Quay mặt về phía người chơi (z=0)

            if (monsterType == MonsterType.Gobbler)
            {
                maxHp = 30;
                moveSpeed = 1.5f * speedMultiplier;
                scoreValue = 10;
            }
            else
            {
                maxHp = 20;
                moveSpeed = 1.5f * speedMultiplier;
                scoreValue = 20;
            }

            currentHp = maxHp;
            stunUntil = 0f;
            nextSlashHitTime = 0f;
            isTelegraphing = false;
            nextFireTime = Time.time + Random.Range(1.5f, 2.5f);
            SetTintColor(false, Color.white);

            gameObject.SetActive(true);
            if (!ActiveMonsters.Contains(this)) ActiveMonsters.Add(this);
            PrefabHelper.TrySetAnimatorBool(anim, "Walk", true);
        }

        public void Deactivate()
        {
            ActiveMonsters.Remove(this);
            gameObject.SetActive(false);
        }

        private void Update()
        {
            if (GameManager.Instance == null || GameManager.Instance.CurrentState != GameState.Playing) return;

            if (Time.time < stunUntil)
            {
                // Đang bị choáng bởi Trường lực
                return;
            }

            if (monsterType == MonsterType.Gobbler)
            {
                // Tiến thẳng vào người chơi (z = 0); khi lại gần (z <= 6) sẽ bắn đạn tấn công
                Vector3 dir = (new Vector3(0f, transform.position.y, 0f) - transform.position).normalized;
                transform.position += dir * moveSpeed * Time.deltaTime;

                if (transform.position.z <= 6.5f && transform.position.z >= 1.6f)
                {
                    UpdateRangedAttack(2.2f);
                }

                if (transform.position.z < 1.5f)
                {
                    PrefabHelper.TrySetAnimatorTrigger(anim, "Attack");
                    GameManager.Instance.DamagePlayer(10);
                    GameManager.Instance.ReturnMonsterToPool(this);
                }
            }
            else // Spitter
            {
                if (transform.position.z > 12f)
                {
                    Vector3 dir = (new Vector3(transform.position.x * 0.5f, transform.position.y, 12f) - transform.position).normalized;
                    transform.position += dir * moveSpeed * Time.deltaTime;
                    PrefabHelper.TrySetAnimatorBool(anim, "Walk", true);
                }
                else
                {
                    PrefabHelper.TrySetAnimatorBool(anim, "Walk", false);
                    UpdateRangedAttack(2.5f);
                }
            }
        }

        private void UpdateRangedAttack(float cooldown)
        {
            if (!isTelegraphing && Time.time >= nextFireTime)
            {
                isTelegraphing = true;
                telegraphEndTime = Time.time + 0.6f; // Phát sáng báo trước 0.6s
                SetTintColor(true, new Color(1f, 0.9f, 0.2f));
            }
            else if (isTelegraphing)
            {
                if (Time.time >= telegraphEndTime)
                {
                    isTelegraphing = false;
                    nextFireTime = Time.time + cooldown;
                    SetTintColor(false, Color.white);
                    PrefabHelper.TrySetAnimatorTrigger(anim, "Attack");

                    Vector3 muzzle = transform.position + Vector3.up * 0.7f + Vector3.back * 0.5f;
                    GameManager.Instance.SpawnProjectile(muzzle);
                }
            }
        }

        public bool CanBeSlashed() => gameObject.activeInHierarchy && Time.time >= nextSlashHitTime;

        public void TakeSlashDamage(int amount, float hitCooldown)
        {
            if (!CanBeSlashed()) return;
            nextSlashHitTime = Time.time + hitCooldown;
            TakeDamage(amount);
        }

        public void TakeDamage(int amount)
        {
            if (!gameObject.activeInHierarchy) return;
            currentHp -= amount;
            PrefabHelper.TrySetAnimatorTrigger(anim, "Hit");
            GameManager.Instance.SpawnHitEffect(transform.position + Vector3.up * 0.7f);

            if (currentHp <= 0)
            {
                PrefabHelper.TrySetAnimatorTrigger(anim, "Die");
                GameManager.Instance.OnMonsterKilled(this);
                GameManager.Instance.ReturnMonsterToPool(this);
            }
        }

        public void ApplyForcePush(float pushDistance, float stunDuration)
        {
            Vector3 p = transform.position;
            p.z = Mathf.Min(30f, p.z + pushDistance);
            transform.position = p;
            stunUntil = Mathf.Max(stunUntil, Time.time + stunDuration);
            isTelegraphing = false;
            SetTintColor(true, new Color(0.4f, 0.85f, 1f));
        }

        private void SetTintColor(bool overrideColor, Color tint)
        {
            if (renderers == null) return;
            for (int i = 0; i < renderers.Length && i < baseColors.Count; i++)
            {
                var mat = renderers[i].material;
                if (mat != null && mat.HasProperty("_Color"))
                {
                    mat.color = overrideColor ? tint : baseColors[i];
                }
            }
        }
    }

    /// <summary>
    /// Đạn của Spitter (tốc độ 6, bị Tường chặn trừ 1 máu, trúng người chơi gây 8 sát thương).
    /// </summary>
    public class Projectile : MonoBehaviour
    {
        public float speed = 6f;
        public int damage = 8;
        private Vector3 moveDir;

        public void Activate(Vector3 startPos)
        {
            transform.position = startPos;
            Vector3 target = new Vector3(0f, 1.0f, 0f);
            moveDir = (target - startPos).normalized;
            gameObject.SetActive(true);
        }

        public void Deactivate()
        {
            gameObject.SetActive(false);
        }

        private void Update()
        {
            if (GameManager.Instance == null || GameManager.Instance.CurrentState != GameState.Playing) return;

            transform.position += moveDir * speed * Time.deltaTime;

            if (transform.position.z < 1.2f)
            {
                GameManager.Instance.DamagePlayer(damage);
                GameManager.Instance.ReturnProjectileToPool(this);
            }
        }

        private void OnTriggerEnter(Collider other)
        {
            var wall = other.GetComponentInParent<Wall>();
            if (wall != null)
            {
                wall.TakeDamage(1);
                GameManager.Instance.SpawnHitEffect(transform.position);
                GameManager.Instance.ReturnProjectileToPool(this);
            }
        }
    }

    /// <summary>
    /// Đồ vật ném được (Crate 15 dmg, Rock 25 dmg nặng hơn, Orb 20 dmg + nổ lan bán kính 2).
    /// </summary>
    public class Throwable : MonoBehaviour
    {
        public ThrowableType itemType;
        public int baseDamage = 15;
        public float explosionRadius = 0f;

        private Rigidbody rb;
        private Renderer[] renderers;
        private readonly List<Color> baseColors = new List<Color>();
        private bool wasThrown;
        private float thrownTime;

        public void InitVisuals(ThrowableType type)
        {
            itemType = type;
            rb = GetComponent<Rigidbody>();
            if (rb == null) rb = gameObject.AddComponent<Rigidbody>();

            renderers = GetComponentsInChildren<Renderer>();
            baseColors.Clear();
            for (int i = 0; i < renderers.Length; i++)
            {
                var mat = renderers[i].material;
                baseColors.Add(mat != null && mat.HasProperty("_Color") ? mat.color : Color.white);
            }

            switch (type)
            {
                case ThrowableType.Crate:
                    baseDamage = 15;
                    explosionRadius = 0f;
                    rb.mass = 1.0f;
                    rb.linearDamping = 0.05f;
                    break;
                case ThrowableType.Rock:
                    baseDamage = 50; // Ném trúng quái là hạ gục ngay (Gobbler 30 HP, Spitter 20 HP)
                    explosionRadius = 0f;
                    rb.mass = 1.6f;
                    rb.linearDamping = 0.2f;
                    rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
                    break;
                case ThrowableType.Orb:
                    baseDamage = 20;
                    explosionRadius = 2.0f;
                    rb.mass = 0.9f;
                    rb.linearDamping = 0.05f;
                    break;
            }
        }

        public void Activate(Vector3 spawnPos)
        {
            transform.position = spawnPos;
            transform.rotation = Quaternion.identity;
            wasThrown = false;

            // Cho vật phẩm rơi xuống sàn nhà tự nhiên để người chơi nhặt
            rb.isKinematic = false;
            rb.useGravity = true;
            rb.linearVelocity = Vector3.zero;
            rb.angularVelocity = Vector3.zero;
            SetHighlight(false);

            gameObject.SetActive(true);
            if (GestureController.Instance != null)
                GestureController.Instance.RegisterThrowable(rb);
        }

        public void Deactivate()
        {
            if (GestureController.Instance != null && rb != null)
                GestureController.Instance.UnregisterThrowable(rb);
            gameObject.SetActive(false);
        }

        // Các hàm callback từ GestureController qua SendMessage
        private void OnHighlighted(bool highlighted) => SetHighlight(highlighted);

        private void OnGrabbed()
        {
            wasThrown = false;
            SetHighlight(false);
            GameManager.Instance?.PlaySfxGrab();
        }

        public bool TryConsumeAsEquipment()
        {
            if (itemType == ThrowableType.Orb)
            {
                GameManager.Instance?.GrantSword(15f);
                GameManager.Instance?.PlaySfxGrab();
                GameManager.Instance?.SpawnHitEffect(transform.position, isExplosion: true);
                GameManager.Instance?.ReturnThrowableToPool(this);
                return true;
            }
            if (itemType == ThrowableType.Crate)
            {
                GameManager.Instance?.GrantWallCharge(1);
                GameManager.Instance?.PlaySfxGrab();
                GameManager.Instance?.SpawnHitEffect(transform.position, isExplosion: false);
                GameManager.Instance?.ReturnThrowableToPool(this);
                return true;
            }
            if (itemType == ThrowableType.Rock)
            {
                GameManager.Instance?.GrantRockCharge(1);
                GameManager.Instance?.PlaySfxGrab();
                GameManager.Instance?.SpawnHitEffect(transform.position, isExplosion: false);
                GameManager.Instance?.ReturnThrowableToPool(this);
                return true;
            }
            return false;
        }

        private void OnThrown(Vector3 velocity)
        {
            wasThrown = true;
            thrownTime = Time.time;
            GameManager.Instance?.PlaySfxThrow();
        }

        private void OnDropped()
        {
            wasThrown = false;
            rb.isKinematic = true;
            rb.useGravity = false;
        }

        private void Update()
        {
            if (!wasThrown) return;

            // Thu hồi nếu bay quá xa hoặc quá 4s sau khi ném
            if (transform.position.z > 35f || transform.position.y < -4f || Time.time - thrownTime > 4f)
            {
                GameManager.Instance?.ReturnThrowableToPool(this);
            }
        }

        private void OnCollisionEnter(Collision collision)
        {
            if (!wasThrown) return;

            float impactSpeed = collision.relativeVelocity.magnitude;
            float speedFactor = Mathf.Clamp(impactSpeed / 14f, 0.6f, 1.5f);
            int finalDamage = Mathf.RoundToInt(baseDamage * speedFactor);

            var hitMonster = collision.collider.GetComponentInParent<Monster>();
            if (hitMonster != null)
            {
                int rockOrItemDmg = itemType == ThrowableType.Rock ? Mathf.Max(50, finalDamage) : finalDamage;
                if (explosionRadius > 0.1f)
                {
                    ExplodeOrb(transform.position, rockOrItemDmg);
                }
                else
                {
                    hitMonster.TakeDamage(rockOrItemDmg);
                }
                GameManager.Instance?.PlaySfxHit();
                GameManager.Instance?.ReturnThrowableToPool(this);
                return;
            }

            // Orb nổ lan ngay cả khi chạm đất gần quái
            if (explosionRadius > 0.1f && Time.time - thrownTime > 0.15f)
            {
                ExplodeOrb(transform.position, finalDamage);
                GameManager.Instance?.PlaySfxHit();
                GameManager.Instance?.ReturnThrowableToPool(this);
            }
        }

        private void ExplodeOrb(Vector3 center, int dmg)
        {
            GameManager.Instance?.SpawnHitEffect(center, isExplosion: true);
            for (int i = Monster.ActiveMonsters.Count - 1; i >= 0; i--)
            {
                var m = Monster.ActiveMonsters[i];
                if (m != null && Vector3.Distance(center, m.transform.position) <= explosionRadius)
                {
                    m.TakeDamage(dmg);
                }
            }
        }

        private void SetHighlight(bool on)
        {
            if (renderers == null) return;
            for (int i = 0; i < renderers.Length && i < baseColors.Count; i++)
            {
                var mat = renderers[i].material;
                if (mat != null && mat.HasProperty("_Color"))
                {
                    mat.color = on ? Color.Lerp(baseColors[i], Color.yellow, 0.55f) : baseColors[i];
                }
            }
        }
    }

    /// <summary>
    /// Tường chắn tạo bằng cử chỉ kéo tay lên: máu 5, tồn tại tối đa 6s.
    /// </summary>
    public class Wall : MonoBehaviour
    {
        public int hp = 5;
        private float expireTime;

        public void Activate(Vector3 pos)
        {
            transform.position = pos;
            hp = 5;
            expireTime = Time.time + 6f;
            gameObject.SetActive(true);
        }

        private void Update()
        {
            if (Time.time >= expireTime)
            {
                gameObject.SetActive(false);
            }
        }

        public void TakeDamage(int dmg)
        {
            hp -= dmg;
            if (hp <= 0)
            {
                gameObject.SetActive(false);
            }
        }
    }

    /// <summary>
    /// Trường lực đẩy lùi 5 đơn vị + choáng 1.5s trong bán kính 4, không gây sát thương.
    /// </summary>
    public class ForceWave : MonoBehaviour
    {
        public float radius = 4f;
        public float pushDistance = 5f;
        public float stunDuration = 1.5f;

        private float startTime;
        private const float VisualDuration = 0.45f;

        public void Trigger(Vector3 origin)
        {
            transform.position = origin;
            transform.localScale = Vector3.one * 0.5f;
            startTime = Time.time;
            gameObject.SetActive(true);

            // Đẩy lùi toàn bộ quái trong bán kính 4 quanh vùng tác động (hoặc gần người chơi)
            for (int i = Monster.ActiveMonsters.Count - 1; i >= 0; i--)
            {
                Monster m = Monster.ActiveMonsters[i];
                if (m != null && Vector3.Distance(origin, m.transform.position) <= radius)
                {
                    m.ApplyForcePush(pushDistance, stunDuration);
                }
            }
        }

        private void Update()
        {
            float t = (Time.time - startTime) / VisualDuration;
            if (t >= 1f)
            {
                gameObject.SetActive(false);
                return;
            }
            float s = Mathf.Lerp(0.5f, radius * 2f, t);
            transform.localScale = new Vector3(s, s * 0.5f, s);
        }
    }

    /// <summary>
    /// Trái tim rơi ra khi hạ quái: chạm tay/con trỏ vào để thu thập và cộng điểm.
    /// </summary>
    public class HeartPickup : MonoBehaviour
    {
        public static readonly List<HeartPickup> ActiveHearts = new List<HeartPickup>();

        public int scoreValue = 15;
        private float expireTime;
        private Vector3 basePos;
        private float spawnTime;

        public void Activate(Vector3 pos, int points = 15)
        {
            // Đưa trái tim vào ngay vùng nhìn trước mặt (kể cả màn hình dọc 9:16) để người chơi luôn thấy và chạm được
            basePos = new Vector3(
                Mathf.Clamp(pos.x, -1.3f, 1.3f),
                Mathf.Clamp(pos.y + 1.0f, 1.0f, 1.5f),
                Mathf.Clamp(pos.z, 4.2f, 7.5f)
            );
            transform.position = basePos;
            scoreValue = points;
            spawnTime = Time.time;
            expireTime = Time.time + 10f;

            gameObject.SetActive(true);
            if (!ActiveHearts.Contains(this)) ActiveHearts.Add(this);
        }

        public void Deactivate()
        {
            ActiveHearts.Remove(this);
            gameObject.SetActive(false);
        }

        private void Update()
        {
            if (GameManager.Instance == null || GameManager.Instance.CurrentState != GameState.Playing) return;

            if (Time.time >= expireTime)
            {
                GameManager.Instance.ReturnHeartToPool(this);
                return;
            }

            // Trôi nhẹ về phía trước + xoay tròn + nhấp nhô
            basePos.z = Mathf.Max(3.5f, basePos.z - 1.2f * Time.deltaTime);
            float bob = Mathf.Sin((Time.time - spawnTime) * 4f) * 0.15f;
            transform.position = new Vector3(basePos.x, basePos.y + bob, basePos.z);
            transform.Rotate(Vector3.up, 120f * Time.deltaTime, Space.World);
        }

        public void PullTowards(Vector3 targetWorldPos, float pullSpeed)
        {
            if (!gameObject.activeInHierarchy) return;
            basePos = Vector3.MoveTowards(basePos, targetWorldPos, pullSpeed * Time.deltaTime);
            transform.position = basePos;
        }

        public void Collect()
        {
            if (!gameObject.activeInHierarchy) return;
            GameManager.Instance?.AddScore(scoreValue);
            GameManager.Instance?.PlaySfxHeart();
            GameManager.Instance?.SpawnHitEffect(transform.position, isExplosion: true);
            GameManager.Instance?.ReturnHeartToPool(this);
        }
    }
}
