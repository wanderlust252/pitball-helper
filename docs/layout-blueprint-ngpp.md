# Sơ đồ đề xuất cải thiện Layout (BALL x PIT — NG++ / DLC NG+)

Tài liệu này minh họa trực quan phương án tái cấu trúc từ layout hiện tại ([`assets/harvest-setup-ngpp.jpg`](../assets/harvest-setup-ngpp.jpg)) sang mô hình **Aura Center + Gold U-Trap + Narrow Active Corridor + Passive Corners**.

---

## 1. Sơ đồ mặt bằng tổng thể (Top-Down Grid)

```text
+-------------------------------------------------------------------------+
| [School/Scaling]   [Houses] [Houses]     [Stat] [Stat]   [Market/Fort]  |
| [Houses]      [Veteran's Hut] [Houses] [Captain's Qtr] [Stat]  [Other]  |
| [Houses]   [Houses] [Houses]             [Stat] [Stat]   [Non-Aura]     |
+==============================[ CỬA PHÓNG ]==============================+
|                                  |   |                                  |
|   [Stone Mine] [Stone]           |   |           [Lumber] [Forest]      |
|   [Stone]      [Stone]     [Gold]     [Gold]     [Forest] [Forest]      |
|   (KHU PASSIVE ĐÁ)         [Gold]     [Gold]     (RỪNG THU GỌN)         |
|   - Gắn công nhân          [Gold]     [Gold]     - Gắn công nhân        |
|   - Thu tự động               [Gold][Gold]       - Bớt ô chết           |
|                              (GOLD U-TRAP)                              |
|                                    |                                    |
|                            [Wheat][Wheat][Wheat]                        |
|   [Farm] [Wheat]           [Wheat][Wheat][Wheat]   [Farm] [Wheat]       |
|   [Wheat][Wheat]           [Wheat][Wheat][Wheat]   [Wheat][Wheat]       |
|   (PASSIVE LÚA -> MARKET)  (HÀNH LANG ACTIVE)      (PASSIVE LÚA)        |
|                            - Lấp kín, không hở                          |
|                            - Lướt xuyên giữ đà                          |
|                                    v                                    |
|                       [Stone][Forest][Stone][Forest]                    |
|                       (TƯỜNG DỘI / PIERCING CUỐI BÃI)                   |
+-------------------------------------------------------------------------+
```

---

## 2. Luồng di chuyển khi thu hoạch chủ động (Active Harvest Flow)

```mermaid
flowchart TD
    A["Cửa phóng (Launch Lift)"] --> B["Gold U-Trap (Chữ U ngược: 7-8 Gold Mines)"]
    B -->|"Nảy liên hoàn tốc độ cao"| B
    B -->|"Thoát khỏi chữ U"| C["Hành lang Lúa mì (Lấp kín, không ô trống)"]
    C -->|"Lướt xuyên qua Wheat, giữ nguyên đà"| D["Tường Đá & Rừng cuối bãi"]
    D -->|"Dội ngược lại vào hành lang / hoặc xuyên nếu có Piercing"| C
    E["2 Góc Rìa (Stone Mines & Farms + Lumberyards)"] -->|"Chạy ngầm 100% nhờ công nhân"| F["Kho tài nguyên & Market đổi Gold/Stone"]
```

---

## 3. So sánh nhanh: Trước vs. Sau

| Khu vực | Layout hiện tại | Layout đề xuất | Lợi ích chính |
| :--- | :--- | :--- | :--- |
| **Cửa phóng** | Mở rộng ngang, mỏ chia cụm xa nhau | **Gold Mines chữ U ngược** ngay dưới cửa phóng | Bóng nảy dày đặc ngay đầu lượt, farm Gold gấp nhiều lần |
| **Khu Lúa mì** | Nhiều ô trống xen kẽ ở giữa-trái | **Lấp kín** thành hành lang dẫn thẳng xuống | Không lãng phí diện tích, giữ tốc độ bóng |
| **Khối Rừng** | Rất lớn (~1/4 map), dễ thừa Gỗ | **Thu gọn** lại, đẩy phần thừa sang Farm/Stone | Cân bằng tài nguyên NG++, tận dụng Market |
| **Cụm Đá & Xanh** | Đặt thưa cách 1 ô ở 2 bên | Gom gọn ra **2 góc Passive** có công nhân | Không làm loãng đường bay của Active Harvest |
| **Nửa trên** | Xếp khít toàn bộ | Gom **Houses** quanh *Veteran's Hut*, **Stat** quanh *Captain's Quarters*, đẩy nhà không aura ra rìa | Tối đa hóa XP & Stat multiplier |
