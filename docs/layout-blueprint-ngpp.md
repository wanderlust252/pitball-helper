# Sơ đồ đề xuất cải thiện Layout (BALL x PIT — NG++ / DLC NG+)

> **Lưu ý cơ chế:** Trong BALL x PIT, harvester luôn phóng từ **mép dưới hướng lên trên**. Xem sơ đồ lưới màu trực quan tại [`layout-blueprint.html`](../layout-blueprint.html).

## Luồng di chuyển khi thu hoạch chủ động (Từ mép dưới lên)

```mermaid
flowchart BT
    A["Mép dưới: Điểm phóng Harvester"] -->|"Bắn hướng lên trên"| B["Hàng đầu: Wheat (Lúa mì) lấp kín"]
    B -->|"Lướt xuyên qua Wheat giữ nguyên đà"| C["Cụm Stone / Forest / Mines ở giữa-trên"]
    C -->|"Dội qua lại hoặc xuyên nếu có Piercing"| D["Nửa trên: Khu nhà Aura (Veteran's Hut / Captain's Quarters / Iron Fortress)"]
```

## Tóm tắt thay đổi chính
1. **Đặt Wheat (Lúa mì) ở hàng dưới / luồng bắn chính** và lấp kín các ô trống chết ở giữa-trái để bóng lướt qua mượt mà trước khi va vào Đá/Rừng.
2. **Cân bằng lại tỷ lệ tài nguyên NG++:** Hướng tới **Wheat ~40% : Wood ~33% : Stone ~26%** (thu gọn bớt khối Rừng quá lớn bên phải để tăng Đá/Wheat).
3. **Nửa trên giữ 3 cụm Aura:** *Veteran's Hut* (Houses), *Captain's Quarters* (Stat), và *Iron Fortress* (Infinite Stat).
