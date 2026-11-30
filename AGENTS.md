# BALL x PIT Helper — Agent Harness

Tài liệu quy tắc bắt buộc cho mọi AI agent làm việc trong project này.

## 1. Bắt buộc đọc trước khi trả lời
Trước khi đưa ra bất kỳ đánh giá, gợi ý layout, build, hoặc cơ chế game nào:
1. Đọc [`docs/game-mechanics.md`](./docs/game-mechanics.md) để nắm chắc cơ chế chuẩn và các bản cập nhật/DLC mới nhất.
2. Nếu câu hỏi liên quan đến patch mới, nhân vật mới, công trình mới hoặc meta chưa có trong `docs/game-mechanics.md`, **bắt buộc phải tra cứu web (`search_web`)** trước rồi mới trả lời — **tuyệt đối không đoán mò**.
3. **Đối chiếu & sync data game từ file save thực tế:** Khi kiểm tra, đánh giá hoặc cập nhật layout thị trấn, **bắt buộc chạy `python3 scripts/read_save.py`** để lấy kích thước lưới, tên `BuildingType` từ `Assembly-CSharp.dll` và tọa độ công trình thật từ `meta1.yankai` — **tuyệt đối không tự đếm/đoán mò qua ảnh chụp** khi có sẵn data game:
   - **Sync data game vào `layout-blueprint.html` (cập nhật mode `current`):** `python3 scripts/read_save.py --sync-html` (sau đó chạy `python3 scripts/verify_layout.py`).
   - Các cờ hữu ích khác: `--buildings`, `--map`, `--json <path>`.

## 2. Trạng thái tiến trình của người dùng
- **Game:** BALL x PIT (tên chính thức; user đôi khi gọi là PIT x Ball)
- **Main Game:** `NG++`
- **DLC (`Risen Ballbylon`, 11/2026):** `NG+`

## 3. Các sự thật bất biến (Chống nhầm lẫn)
- **Kích thước lưới tối đa:** **40 cột × 30 hàng** (`5 × 5` chunks, mỗi chunk `8 × 6` ô; `1.125` đơn vị thế giới/ô).
- **Điểm phóng Harvester:** Luôn phóng từ **mép dưới cùng (bottom edge)** của bản đồ thị trấn, bắn **hướng lên trên**. Không bao giờ có cửa phóng ở giữa hay mép trên.
- **Kinh tế NG++:** Vàng (Gold) thường dư; điểm nghẽn chính ở NG++ là **Wheat (~40%) : Wood (~33%) : Stone (~26%)** để nuôi các nhà tăng chỉ số vô hạn, cộng thêm tài nguyên **Crystals** từ DLC *Risen Ballbylon*.
- **Kiểm chứng ảnh chụp:** Khi đọc screenshot thị trấn, chỉ mô tả những gì thực sự thấy được và đối chiếu đúng hướng phóng từ mép dưới lên.

## 4. Bản đồ Script & Lệnh chạy sẵn (Không cần phân tích lại)
Khi người dùng yêu cầu các tác vụ liên quan đến file save hoặc layout, chạy thẳng script tương ứng dưới đây thay vì đọc/phân tích lại source code:

| Tác vụ / Yêu cầu | Lệnh chạy | Ghi chú |
|---|---|---|
| **Đọc save / xem map / liệt kê công trình** | `python3 scripts/read_save.py [--map] [--buildings] [--filter <tên>] [--json <path>]` | Đọc `meta1.yankai` + `Assembly-CSharp.dll` |
| **Sync save thực tế vào `layout-blueprint.html`** | `python3 scripts/read_save.py --sync-html` | Cập nhật mode `current`, sau đó chạy `verify_layout.py` |
| **Reset lạm phát Market (`MarketResources`)** | `python3 scripts/reset_market.py` | Tự backup sang `meta1.yankai.bak`; thêm `--dry-run` để xem trước |
| **Áp dụng layout tối ưu từ HTML vào save** | `python3 scripts/apply_layout.py --apply [--allow-missing]` | Mặc định (không `--apply`) chỉ dry-run/preview; **game phải đóng**; thêm `--allow-missing` để bỏ qua & giữ chỗ trống cho công trình còn thiếu trong save; có `--restore <bak>` để khôi phục |
| **Kiểm tra hợp lệ `layout-blueprint.html`** | `python3 scripts/verify_layout.py` | Kiểm tra đặt chồng chéo, bỏ sót tài nguyên, overlap vùng phủ |

> **Lưu ý Sandbox:** Các lệnh đọc/ghi `meta1.yankai` tại `/Users/bom/Library/Application Support/Kenny Sun/BALL x PIT/meta1.yankai` nằm ngoài workspace nên cần quyền truy cập ngoài sandbox (nếu chạy trong sandbox bị `PermissionError`, chạy lại với `BypassSandbox=true`).

## 5. Tự kiểm chứng (Self-Verification)
Sau mỗi lần chỉnh sửa `layout-blueprint.html`, **bắt buộc chạy**:
```bash
python3 scripts/verify_layout.py
```
Không chấp nhận commit nếu còn lỗi đặt chồng chéo, ô tài nguyên bị bỏ sót (0% coverage), hoặc vùng phủ bị overlap khi vẫn có thể tối ưu.

## 6. Mod AI cho The Radical (`tools/RadicalSmartAI/`)
- **Kiến trúc:** Mono.Cecil patcher (`/opt/homebrew/bin/dotnet`, .NET SDK) patch idempotent trực tiếp từ `Assembly-CSharp.dll.bak` → `Assembly-CSharp.dll` tại `/Users/vtit/Library/Application Support/Steam/steamapps/common/BALLxPIT/Balls.app/Contents/Resources/Data/Managed/`, trỏ sang `SmartRadicalAI.dll` + `RadicalItemTiers.ini`. **Không dùng BepInEx.**
- **Ràng buộc ABI bắt buộc:** Game chạy Mono .NET 4.x (`mscorlib.dll`, `System.dll`, `System.Core.dll`) và **không có `netstandard.dll`**. `SmartRadicalAI.csproj` bắt buộc giữ `<TargetFramework>net472</TargetFramework>`, `<NoStdLib>true</NoStdLib>`, `<DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences>`, link trực tiếp các DLL trong `Managed/` (lưu ý Unity strip một số property như `Collider.bounds` → dùng `Transform.position`/`lossyScale` hoặc kiểm tra IL trước).
- **7 patch hiện hành trong `Patcher/Program.cs`:**
  1. `BallUtl.PickBestAimDir` → `RadicalBrain.PickBestAimDir` (tính volley damage thực, bỏ qua tank `<60% HP`/khiên, ưu tiên Boss/killable, quét 96 góc + hysteresis).
  2. `LevelUpUI.<_RunAutopicker>d__*.MoveNext` → `ItemPicker.ChooseBestUpgradeIndex` (ưu tiên Evolution/synergy, cân bằng Công/Thủ/Hồi máu, hot-reload `RadicalItemTiers.ini`).
  3. `I2.Loc.LocalizationManager.TryGetTranslation` → `RadicalNamePatch.PatchTranslation` (đổi tên thành **`The Radical Custom`**).
  4. `Player.RunMoveAI` (tại điểm hội tụ `IL_06b3` trước `Mathf.Approximately`, bao phủ cả nhánh nhặt pickup lẫn combat) → `MoveBrain.AdjustTargetPos` (**Space-Time Pocket Dodge v4**: 80+ túi an toàn 2 đoạn Move-then-Hold, 2 tốc độ chạy/bắn `MoveSpeed` & `MoveSpeedWhileShooting`, đọc trực tiếp `PoolMgr.ArrowPool` + 3D `DmgCol`, `XfmColBot/Top` của cặp nhân vật, vòng cấm đấm 360° đúng `GridHeight * 0.5f + 1.5f`, bỏ qua `IsHarmlessPiece` gồm `Gemspring`/`Gold`/`IVBag`/`Decoy`/`Dynamite`/`IsAlly`).
  5. `CannonballObj.Run` → `MoveBrain.RegisterCannonball` (ghi tâm nổ, bán kính và `impactElapsed = ElapsedTime + 0.75s + max(0.5s, previewLen)`).
  6. `EnemyLaserObj.Init` → `MoveBrain.RegisterLaser` (ghi trục tia, bề rộng và `fireElapsed = ElapsedTime + previewLen`).
  7. `Player.Damage` → `MoveBrain.OnPlayerDamaged` (ghi telemetry `[SmartRadicalAI] HIT ...` vào `Player.log`).
- **Lệnh dùng nhanh (đóng game trước khi `--apply`/`--restore`):**
  - Build + Apply:
    ```bash
    /opt/homebrew/bin/dotnet build tools/RadicalSmartAI/SmartRadicalAI/SmartRadicalAI.csproj -c Release && \
    /opt/homebrew/bin/dotnet run --project tools/RadicalSmartAI/Patcher/Patcher.csproj -- --apply \
      tools/RadicalSmartAI/SmartRadicalAI/bin/Release/net472/SmartRadicalAI.dll \
      tools/RadicalSmartAI/RadicalItemTiers.ini
    ```
  - Khôi phục bản gốc: `/opt/homebrew/bin/dotnet run --project tools/RadicalSmartAI/Patcher/Patcher.csproj -- --restore`
  - Soi IL / Enum (hỗ trợ cả nested coroutine `MoveNext`): `/opt/homebrew/bin/dotnet run --project tools/RadicalSmartAI/Patcher/Patcher.csproj -- --inspect <Type|method:...|il:...|enum:...>`
  - Xem log AI realtime: `tail -f "$HOME/Library/Logs/Kenny Sun/BALL x PIT/Player.log" | grep SmartRadicalAI`

## 7. Cập nhật kiến thức
Khi có patch mới hoặc người dùng cập nhật tiến trình (ví dụ lên NG+++ hoặc DLC NG++), cập nhật ngay `README.md`, `AGENTS.md` và `docs/game-mechanics.md` rồi commit git.
