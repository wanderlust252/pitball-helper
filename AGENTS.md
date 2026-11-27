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

## 4. Tự kiểm chứng (Self-Verification)
Sau mỗi lần chỉnh sửa `layout-blueprint.html`, **bắt buộc chạy**:
```bash
python3 scripts/verify_layout.py
```
Không chấp nhận commit nếu còn lỗi đặt chồng chéo, ô tài nguyên bị bỏ sót (0% coverage), hoặc vùng phủ bị overlap khi vẫn có thể tối ưu.

## 5. Cập nhật kiến thức
Khi có patch mới hoặc người dùng cập nhật tiến trình (ví dụ lên NG+++ hoặc DLC NG++), cập nhật ngay `README.md`, `AGENTS.md` và `docs/game-mechanics.md` rồi commit git.
