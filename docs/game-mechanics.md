# BALL x PIT — Cơ chế chuẩn & Lịch sử Update / DLC (Cập nhật 11/2026)

> File này là nguồn tham chiếu sự thật (source of truth) cho project. Mọi đánh giá layout và chiến thuật phải tuân theo các cơ chế đã kiểm chứng bên dưới.

---

## 1. Cơ chế Harvest & Xây dựng thị trấn (New Ballbylon)

- **Kích thước bản đồ tối đa (đọc từ `BaseChunks` trong game):** Lưới **5 × 5 chunks**, mỗi chunk **8 × 6 ô** -> tổng kích thước chuẩn là **40 cột × 30 hàng** (**1.200 ô**; mỗi ô = `1.125` đơn vị thế giới).
- **Điểm phóng Harvester:** Luôn phóng từ **mép dưới cùng (bottom edge)** của bản đồ, nhắm **hướng lên trên** vào thị trấn.
- **Tương tác ô tài nguyên:**
  - **Wheat (Lúa mì):** Nhân vật đi xuyên qua mượt, ít mất đà -> lý tưởng đặt ở hàng đầu/lối vào phía dưới hoặc làm đường dẫn.
  - **Forest (Gỗ) & Stone (Đá):** Là vật cản làm bóng dội lại (trừ khi nhân vật có trait *Wood Piercing* hoặc *Stone Piercing*).
  - **Passive Production & Bán kính thu hoạch:**
    - **Lumberyard & Farm (2×2):** Thu hoạch trong bán kính **2 ô ra mọi phía** (vùng phủ **6×6** = **32 ô tài nguyên**). Đặt cách nhau **4 ô** = 0% chồng lấn.
    - **Stone Mine (2×2):** Bán kính thu hoạch chỉ là **1 ô liền kề ra mọi phía** (vùng phủ **4×4** = **12 ô đá** xung quanh). Đặt cách nhau **2 ô đá** (mỗi mỏ ăn 1 ô) = 0% chồng lấn.
    - Ô tài nguyên chỉ cần **chạm/nằm trong vùng phủ** là được thu tự động. Kết hợp **Market** để quy đổi tài nguyên dư.
- **Kinh tế Endgame (NG+ / NG++):**
  - Gold tích lũy rất nhanh nên không còn là nút thắt chính ở NG++.
  - Các công trình scale chỉ số vô hạn (*Hospital, Capitolium, Grand Museum...*) tiêu thụ chủ yếu **Wheat (~40%) : Wood (~33%) : Stone (~26%)**.
- **3 Cụm Aura trọng tâm ở khu đô thị:**
  1. **Veteran's Hut:** Bao trọn toàn bộ *Houses* (+EXP cho nhân vật).
  2. **Captain's Quarters:** Bao trọn các *Stat Buildings* chính.
  3. **Iron Fortress:** Đặt cạnh/bao quanh các *Infinite Stat Buildings*.

---

## 2. Các bản cập nhật miễn phí lớn trong năm 2026

1. **The Regal Update (01/2026):** Thêm nhân vật, bóng, passive và đường tiến hóa (evolution) mới.
2. **The Shadow Update (04/2026):** Ra mắt cùng bản mobile (iOS/Android). Thêm bóng (*Venom, Time Bomb, Timestop, Warp, X-Ray, Sniper*) và passive (*Sword Breaker, Argent Stopwatch, Arrow of Fate, Full Metal Rapier*).
3. **The Naturalist Update (08/2026):** Bản free update lớn cuối cùng. Thêm 2 nhân vật (*The Ballbearer* — x2 slot bóng nhưng không có passive; *The Hoary Hoarder* — chỉ 2 slot bóng nhưng x2 slot passive), 11 bóng mới (*Lightning Bug, Mosquito Kingdom, Drill, Flesh, Armageddon...*) và 5 passive mới (*Platinum Dumbbell, Inglorious Hammer...*).

---

## 3. DLC "Risen Ballbylon" (11/2026)

- **Bối cảnh & Tiến trình:** Đảo ngược hướng leo tháp (đi LÊN vào tàn tích thành phố bay *Risen Ballbylon* qua 4 chiến trường mới, >40 kẻ địch mới).
- **Tài nguyên mới:** **Crystals** — chỉ dùng để xây và nâng max các công trình/nhà nhân vật mới của DLC. **Lưu ý quan trọng (tình trạng hiện tại):** Khi đã xây & nâng max toàn bộ công trình DLC, **Crystals hiện chưa có endless sink, chưa bán được ở Market và không dùng cho infinite upgrades**, nên trở nên vô dụng; người chơi endgame thường **dẹp bỏ** khu Crystal sau khi max nhà DLC để lấy chỗ cho **Wheat / Wood / Stone**.
- **Công trình mới (20 công trình):** Nổi bật gồm *Crystal Monolith*, *Floating Fortress*, *Fission Chamber*, *Soup Kitchen*, *Circus Tent*, v.v.
- **Nội dung khác:** 8 nhân vật mới (*The Sentinel*, *The Wallbreaker / Stonewaller*, *The Right Hand Man*...), 24 bóng mới (*Beast Ball, Kaiju Ball, Misfortune Ball, Hedgehog Ball...*), 45 passive mới (*Lucky Coin, Eldritch Gauntlet, Vampire's Kiss, Volatile Explosive, Relentless Whip...*).
