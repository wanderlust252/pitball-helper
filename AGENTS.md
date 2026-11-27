# BALL x PIT Helper — Agent Harness

Tài liệu quy tắc bắt buộc cho mọi AI agent làm việc trong project này.

## 1. Bắt buộc đọc trước khi trả lời
Trước khi đưa ra bất kỳ đánh giá, gợi ý layout, build, hoặc cơ chế game nào:
1. Đọc [`docs/game-mechanics.md`](./docs/game-mechanics.md) để nắm chắc cơ chế chuẩn và các bản cập nhật/DLC mới nhất.
2. Nếu câu hỏi liên quan đến patch mới, nhân vật mới, công trình mới hoặc meta chưa có trong `docs/game-mechanics.md`, **bắt buộc phải tra cứu web (`search_web`)** trước rồi mới trả lời — **tuyệt đối không đoán mò**.

## 2. Trạng thái tiến trình của người dùng
- **Game:** BALL x PIT (tên chính thức; user đôi khi gọi là PIT x Ball)
- **Main Game:** `NG++`
- **DLC (`Risen Ballbylon`, 11/2026):** `NG+`

## 3. Các sự thật bất biến (Chống nhầm lẫn)
- **Điểm phóng Harvester:** Luôn phóng từ **mép dưới cùng (bottom edge)** của bản đồ thị trấn, bắn **hướng lên trên**. Không bao giờ có cửa phóng ở giữa hay mép trên.
- **Kinh tế NG++:** Vàng (Gold) thường dư; điểm nghẽn chính ở NG++ là **Wheat (~40%) : Wood (~33%) : Stone (~26%)** để nuôi các nhà tăng chỉ số vô hạn, cộng thêm tài nguyên **Crystals** từ DLC *Risen Ballbylon*.
- **Kiểm chứng ảnh chụp:** Khi đọc screenshot thị trấn, chỉ mô tả những gì thực sự thấy được và đối chiếu đúng hướng phóng từ mép dưới lên.

## 4. Cập nhật kiến thức
Khi có patch mới hoặc người dùng cập nhật tiến trình (ví dụ lên NG+++ hoặc DLC NG++), cập nhật ngay `README.md`, `AGENTS.md` và `docs/game-mechanics.md` rồi commit git.
