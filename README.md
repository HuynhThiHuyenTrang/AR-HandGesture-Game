# AR Monster Hunter (Unity 6 / 2022.3+ Built-in RP)

Game AR bắn quái điều khiển bằng cử chỉ bàn tay (MediaPipe Hand Landmarker), hỗ trợ **Windows laptop** và **Android**.

## 1. Cấu trúc 5 file C# (`Assets/Scripts/`)
- `HandTracker.cs`: Mở webcam trước (luôn lật gương), xử lý xoay/tỉ lệ trên Android, chạy MediaPipe Hand Landmarker (2 tay, GPU → fallback CPU), lọc mượt bằng One Euro Filter, vẽ khung xương debug (`D`), chế độ giả lập chuột (`M`), đổi camera (`C`).
- `GestureController.cs`: Nhận diện 5 cử chỉ (Chọn, Nắm=Nhặt, Mở=Ném + quỹ đạo parabol nét đứt, Kéo lên=Tường chắn, Đẩy tới=Trường lực) với ngưỡng nằm trong `GestureConfig` (ScriptableObject-free).
- `Entities.cs`: `Monster` (Gobbler/Spitter), `Projectile`, `Throwable` (Crate/Rock/Orb), `Wall`, `ForceWave`, tự chuẩn hóa scale + gắn `Collider` + kiểm tra `Animator` an toàn.
- `GameManager.cs`: Tự dựng toàn bộ scene & uGUI bằng code (`[RuntimeInitializeOnLoadMethod]`), 5 state (`Menu`, `Calibrate`, `Playing`, `Paused`, `GameOver`), wave spawner, object pooling, âm thanh tổng hợp, camera shake, flash đỏ, tự giảm chất lượng nếu `FPS < 24` liên tục `3s`.
- `NetworkReporter.cs`: Gửi telemetry lên Adafruit IO hoặc Backend Docker (batching, throttle `<= 30` điểm/phút, retry backoff, mặc định **TẮT**).

> **Cảnh báo bảo mật (`NetworkReporter`):** Không để `adafruitIoKey` trực tiếp trong bản build phát hành công khai (APK/EXE có thể bị dịch ngược để lấy key). Khi phát hành thật, hãy bật `useBackendProxy = true` và gửi qua Backend Docker trung gian.

---

## 2. Cấu trúc Asset & Prefab (`Assets/Resources/`)
Code tự động nạp prefab theo tên cố định; nếu chưa có sẽ tự dùng hình khối nguyên thủy:
- `Assets/Resources/Monsters/Gobbler.prefab` (quái cận chiến)
- `Assets/Resources/Monsters/Spitter.prefab` (quái tầm xa)
- `Assets/Resources/Items/Crate.prefab`
- `Assets/Resources/Items/Rock.prefab`
- `Assets/Resources/Items/Orb.prefab`
- `Assets/Resources/FX/Wall.prefab` (tùy chọn)
- `Assets/Resources/FX/ForceWave.prefab` (tùy chọn)
- `Assets/Resources/FX/Hit.prefab` (tùy chọn)

Model nhận diện tay bắt buộc đặt tại:
- `Assets/StreamingAssets/hand_landmarker.task`

---

## 3. Hướng dẫn Build

### A. Build Windows (`.exe`)
1. Vào **File → Build Profiles (hoặc Build Settings)** → chọn **Windows, Mac, Linux** (`Architecture: x86_64`).
2. Thêm scene hiện tại (hoặc tạo 1 scene rỗng `Main.unity` rồi **Add Open Scenes**).
3. Trong **Player Settings → Other Settings**: Scripting Backend có thể dùng `Mono` hoặc `IL2CPP`.
4. Bấm **Build** và chạy `.exe`.

### B. Build Android (`.apk` / `.aab`)
1. Vào **File → Build Profiles → Android** → bấm **Switch Platform**.
2. Mở **Player Settings → Android → Other Settings**:
   - **Scripting Backend:** `IL2CPP`
   - **Target Architectures:** chỉ tick **ARM64** (bỏ ARMv7).
   - **Minimum API Level:** `API 24` trở lên (khuyến nghị `API 26`).
   - **Internet Access:** `Require` (nếu bật `NetworkReporter`).
3. Quyền Camera: `HandTracker.cs` tự xin quyền lúc runtime qua `Permission.RequestUserPermission(Permission.Camera)`.
4. Kiểm tra thư viện C++ trên Android (`MediaPipeUnityPlugin v0.16.x`): đảm bảo `libstdc++_shared.so` (đi kèm trong plugin) được giữ lại trong APK.
5. Bấm **Build And Run** với thiết bị Android đã bật USB Debugging.

---

## 4. Danh sách lỗi thường gặp & cách xử lý

1. **Native library MediaPipe không load (`DllNotFoundException`):**
   - *Nguyên nhân:* Thiếu kiến trúc `x86_64` (Windows) hoặc `ARM64` (Android), hoặc thiếu `libstdc++_shared.so` trên Android.
   - *Khắc phục:* Kiểm tra lại `Target Architectures = ARM64` + `IL2CPP` trên Android; trên Windows đảm bảo target `x86_64` và plugin `com.github.homuler.mediapipe` đã import đầy đủ.
2. **Camera bị lật/xoay sai trên một số máy Android:**
   - *Nguyên nhân:* Cảm biến camera trước trên một số hãng xoay `90°` hoặc `270°` kèm `videoVerticallyMirrored`.
   - *Khắc phục:* `HandTracker.cs` đã đọc `webCam.videoRotationAngle` và `webCam.videoVerticallyMirrored` mỗi frame. Nếu gặp thiết bị đặc biệt bị ngược, thử đổi webcam bằng nút **ĐỔI CAMERA** hoặc kiểm tra lại dấu `-rotAngle` trong `UpdateBackgroundTransformAndAspect()`.
3. **GPU delegate lỗi trên một số máy Android / laptop:**
   - *Nguyên nhân:* Driver OpenGL ES / Vulkan không hỗ trợ MediaPipe GPU delegate.
   - *Khắc phục:* `HandTracker.cs` tự bắt ngoại lệ khi tạo GPU delegate và tự động chuyển sang **CPU delegate** (`ActiveDelegateName = "CPU"`).
4. **Prefab tải từ Asset Store bị màu hồng (Magenta):**
   - *Nguyên nhân:* Prefab dùng shader của **URP** hoặc **HDRP** trong khi project đang chạy **Built-in Render Pipeline**.
   - *Khắc phục:* Chọn các Material của prefab đó → đổi **Shader** về `Standard` (hoặc `Mobile/Diffuse` cho Android), rồi gán lại Texture Albedo/Normal nếu cần.
5. **Lỗi `hand_landmarker.task` không tìm thấy khi chạy APK Android:**
   - *Nguyên nhân:* File trong `StreamingAssets` bị nén trong APK nên `System.IO.File` không đọc trực tiếp được.
   - *Khắc phục:* `HandTracker.cs` đã dùng `StreamingAssetsResourceManager.PrepareAssetAsync` trên Android để giải nén sang `persistentDataPath`. Hãy đảm bảo file nằm đúng tại `Assets/StreamingAssets/hand_landmarker.task` trước khi build.
