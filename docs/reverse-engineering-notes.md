# Giải trình kỹ thuật: Cách đọc mã nguồn & can thiệp file save BALL x PIT

Tài liệu này giải thích **tại sao** chúng ta có thể đọc hiểu được logic bên trong game **BALL x PIT** dù chỉ có bản cài đặt thương mại trên Steam, cũng như **quy trình kỹ thuật** đã áp dụng trong [scripts/read_save.py](../scripts/read_save.py) và [scripts/reset_market.py](../scripts/reset_market.py).

---

## 1. Tại sao họ build ra file mà chúng ta lại đọc hiểu được?

### 1.1. Unity Scripting Backend: Mono (.NET) thay vì IL2CPP
Khi lập trình viên build game bằng **Unity**, có 2 lựa chọn phổ biến cho phần code C#:
- **IL2CPP:** Chuyển code C# sang C++ rồi biên dịch thành mã máy thuần (native machine code). Cách này làm mất hầu hết tên hàm/biến và rất khó đọc ngược.
- **Mono (.NET):** Biên dịch code C# thành mã trung gian **CIL / IL (Common Intermediate Language)** và đóng gói vào file **`Assembly-CSharp.dll`** theo chuẩn **ECMA-335 (.NET Metadata)**.

**BALL x PIT** (bản macOS tại `Balls.app/Contents/Resources/Data/Managed/Assembly-CSharp.dll`) được build bằng **Mono** và **không bật obfuscation** (làm rối tên). Vì cơ chế hoạt động của .NET/Mono cần **metadata** để chạy JIT compiler, reflection và serialize dữ liệu lúc runtime, file DLL bắt buộc phải giữ lại nguyên vẹn:
1. **Tên các class, enum, method, field** (lưu ở dạng chuỗi thuần trong stream `#Strings`).
2. **Giá trị hằng số, chữ ký kiểu** (lưu trong bảng `Constant` và stream `#Blob`).
3. **Bytecode IL của từng hàm** (chuỗi lệnh stack-machine rất gần với C# gốc, dễ dịch ngược hơn mã máy x86/ARM rất nhiều).

Nhờ vậy, những cái tên như `BuildingType`, `ResourceType`, `MarketResources`, `MarketLvl`, `GetSellCost`, `GetBuyCost`, `PassDay`, `SelectItem` vẫn nằm nguyên dạng chữ đọc được trong DLL.

### 1.2. Định dạng file save: OdinSerializer (Binary)
File save `~/Library/Application Support/Kenny Sun/BALL x PIT/meta1.yankai` được ghi bằng **OdinSerializer** (một thư viện serialize phổ biến trong hệ sinh thái Unity):
- Không mã hóa, không nén, và **không có checksum** kiểm tra sửa đổi.
- Lưu dữ liệu theo dạng luồng node có gắn tag kiểu (`0x01` object tham chiếu có tên, `0x08` mảng kiểu nguyên thủy, `0x1F` float32, v.v.).
- Tên các trường dữ liệu (như `"Buildings"`, `"BaseChunks"`, `"MarketResources"`) được ghi trực tiếp bằng chuỗi `utf-16-le` (hoặc `latin1`) ngay trong file save, theo sau là giá trị nhị phân little-endian.

---

## 2. Cách chúng ta đã đọc và phân tích `Assembly-CSharp.dll`

Thay vì cài thêm công cụ decompile ngoài (như ILSpy/dnSpy), ta dùng Python (`struct`) đọc trực tiếp cấu trúc file PE / ECMA-335:

1. **Định vị vùng Metadata (.NET):**
   - Đọc PE Header (`0x3C`) và bảng Section để viết hàm đổi địa chỉ ảo sang vị trí byte trong file (`rva2off`).
   - Từ CLI Header trỏ tới Metadata Root, tách ra các stream chính:
     - `#Strings`: chứa toàn bộ tên symbol (UTF-8 kết thúc bằng `\x00`).
     - `#Blob`: chứa giá trị hằng số và chữ ký kiểu.
     - `#~`: chứa các bảng quan hệ (Metadata Tables).

2. **Trích xuất Enum (`BuildingType`, `ResourceType`):**
   - Duyệt bảng `TypeDef` (bảng `2`) để tìm type cần đọc.
   - Dựa vào dải index trỏ sang bảng `Field` (bảng `4`) và đối chiếu với bảng `Constant` (bảng `11`) để map `{số nguyên -> tên}`.
   - Kết quả:
     - `BuildingType` cho phép biến các `Type` dạng số trong file save thành tên công trình thật (xem [read_save.py](../scripts/read_save.py)).
     - `ResourceType` xác định thứ tự mảng 5 phần tử: `kGold=0`, `kWheat=1`, `kWood=2`, `kStone=3`, `kGem=4`.

3. **Dịch ngược IL Bytecode để tìm quy tắc Market:**
   - Lấy token của field `MarketResources` (`0x04001e5d`), quét toàn bộ bảng `MethodDef` (bảng `6`) để tìm mọi hàm có chứa 4 byte token này trong thân IL.
   - Kết quả quét cho thấy chỉ có đúng **6 hàm** đụng tới `MarketResources`: `.ctor`, `LoadMetaInSlot`, `SelectItem`, `GetBuyCost`, `GetSellCost`, và `PassDay` — chứng minh biến này cô lập hoàn toàn, không ảnh hưởng tới chỉ số nhân vật, công trình khác hay achievement.
   - Giải mã các opcode IL (như `ldsfld`, `ldfld`, `ldelem.i4`, `ldc.r4`, `call`, `div`) của 3 hàm trọng tâm, thu được logic thật của game:
     - **`PassDay`:** Mỗi lần qua 1 ngày (kết thúc một lượt run), game chia đôi nguyên toàn bộ mảng:
       ```csharp
       for (int i = 0; i < MarketResources.Length; i++)
           MarketResources[i] /= 2;
       ```
     - **`GetSellCost`:** Khi `MarketResources[r] > 1`, giá bán bị nhân hệ số phạt logarit cơ số `1.1`:
       ```csharp
       mult = 1.0f - 0.01f * Mathf.Log(MarketResources[r], 1.1f);
       sellPrice = Mathf.Max(1, Mathf.RoundToInt(baseSell * mult));
       ```
     - **`GetBuyCost`:** Khi `MarketResources[r] < -1` (mua nhiều), giá mua tăng theo:
       ```csharp
       mult = 1.0f + 0.01f * Mathf.Log(Mathf.Abs(MarketResources[r]), 1.1f);
       ```

---

## 3. Cách đọc và can thiệp file save `meta1.yankai`

### 3.1. Đọc cấu trúc thị trấn ([read_save.py](../scripts/read_save.py))
- Tìm trực tiếp 2 marker node trong file save: `"Buildings"` và `"BaseChunks"` (dưới dạng `0x01 0x01 <len> <UTF-16-LE name>`).
- Lớp `OdinReader` đọc tuần tự từng tag của OdinSerializer để dựng lại cấu trúc `dict`/`list` trong Python:
  - Từ `BaseChunks`: lấy kích thước lưới `5 × 5` chunks (`8 × 6` ô/chunk = `40 × 30` ô) và số chunk đã mua (`IsPurchased`).
  - Từ `Buildings`: đọc `Type`, `Rotation`, `UpgradeLvl` và chia tọa độ thế giới `X`, `Y` cho `1.125` để ra tọa độ ô lưới (`gx`, `gy`).

### 3.2. Reset lạm phát Market ([reset_market.py](../scripts/reset_market.py))
- Tìm marker `"MarketResources"` trong `meta1.yankai`.
- Kiểm tra header mảng theo sau marker: tag `0x08` (`PrimitiveArray`), độ dài `5`, kích thước phần tử `4` bytes (`int32`).
- Tự động sao lưu file gốc sang `meta1.yankai.bak` trước khi sửa.
- Ghi đè đúng **20 bytes** payload của mảng về `(0, 0, 0, 0, 0)` (không làm thay đổi độ dài hay cấu trúc các phần còn lại của file save), sau đó chạy lại `parse_save` để kiểm tra toàn vẹn dữ liệu.
