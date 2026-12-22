# Printonator — MCP Server ("AI in giùm")

> Tài liệu dùng cho AI client (Claude Code/Desktop, Hermes...) kết nối Printonator để in file thay người.
> Snapshot 2026-08-30 — code thật tại `src/Printonator.Mcp` + `src/Printonator.Spool`.

## 1. Chạy server

```bash
# HTTP (endpoint http://127.0.0.1:3939/mcp) — dành cho client hỗ trợ streamable HTTP
dotnet run --project src/Printonator.Mcp

# stdio — client spawn trực tiếp (Claude Code: claude mcp add printonator -- <path>\Printonator.Mcp.exe --stdio)
dotnet run --project src/Printonator.Mcp -- --stdio
```

- **Chỉ bind loopback** (`127.0.0.1`), không CORS — người khác trong LAN không ra lệnh in được.

> **CLI wrapper:** `tools/printonator.ps1` — PowerShell gọi nhanh MCP server (Streamable HTTP + JSON-RPC),
> không cần nhớ tên tool. Lệnh chạy được khi app Printonator đang MỞ:
> ```powershell
> .\tools\printonator.ps1 list-printers
> .\tools\printonator.ps1 print-files C:\hopdong.docx C:\hopdong2.pdf -Printer "Canon LBP151 (222)" -Copies 2
> ```
> Shell verb "In với Printonator" gọi app chính (UI), không đi qua MCP server.

## Cấu hình client (đăng ký server)

**Claude Code (stdio):**
```bash
claude mcp add printonator -t stdio -- <đường_dẫn>\Printonator.Mcp.exe --stdio
```

**Kilo (project/global `kilo.json` → `mcp`):**
```jsonc
{ "mcp": { "printonator": {
    "type": "local",
    "command": ["<đường_dẫn>\\Printonator.Mcp.exe", "--stdio"],
    "environment": { "PRINTONATOR_REQUIRE_APPROVE": "false", "PRINTONATOR_ALLOWED_PRINTERS": "Microsoft Print to PDF" }
} } }
```

**Claude Desktop (`%APPDATA%\Claude\claude_desktop_config.json`):**
```json
{ "mcpServers": { "printonator": { "command": "C:\\...\\Printonator.Mcp.exe", "args": ["--stdio"], "type": "stdio" } } }
```

**Client dùng `.mcp.json`** (VS Code / nhiều IDE): thêm entry `{ "command": "...", "args": ["--stdio"], "type": "stdio" }`.
> ⚠️ **Đừng commit** entry trỏ đường dẫn tuyệt đối vào `.mcp.json` của repo — máy khác/CI sẽ vỡ. Bỏ vào user-scope hoặc docs như file này.

## 2. Tools (14)

| Tool | Mô tả |
|---|---|
| `list_printers` | Máy in + trạng thái (available/offline), khổ giấy, duplex/màu, khay giấy, máy ảo |
| `pick_printer` | Tự chọn máy in tốt nhất: máy vật lý available trước máy ảo; lọc theo khổ/duplex/màu. AI không biết in máy nào → dùng tool này |
| `print_files` | In hàng loạt file (paths, printer?, copies, duplex, paper, pageRange, color, colorMode, paperSource, scaleMode, pagesPerSheet, parity, quality) → job_ids + ước lượng trang. **Bỏ trống `printer` = tự chọn máy vật lý sẵn sàng** (khi có allowlist) |
| `print_with_preset` | In theo preset đã lưu (presetName, paths, printer?) |
| `get_presets` / `save_preset` | Xem / lưu bộ cấu hình in tái sử dụng |
| `reject_job` | Từ chối job đang chờ duyệt (state=awaitingapproval). **Không có `approve_job`** — AI tự duyệt job của mình thì cổng duyệt vô nghĩa; duyệt nằm ở app |
| `list_jobs` / `job_status` | Hàng đợi đầy đủ (id, state, error có code/message/hint/suggestedAction) |
| `cancel_job` | Hủy job đang chờ (Queued) |
| `estimate_print_job` | Ước lượng số TRANG + số TỜ của lô TRƯỚC khi in (paths, copies, pagesPerSheet, duplex?, pageRange?, không đẩy spooler). Trả `exceedsPageQuota` để AI biết lô có vượt quota. File không đếm được trang (Office/TXT) trả `pages: null` + ngân sách bảo thủ 50 trang — không bịa số |
| `retry_print_job` | In lại job đã `error`/`cancelled` (CÙNG job, không tạo job mới). Từ chối nếu file+cấu hình đó đã được gửi trong 2 phút qua (chống in trùng tốn giấy) |
| `get_guard_config` | Xem cấu hình an toàn đang áp dụng (AI có tự in được không) |
| `get_error_reference` | Tra cứu bảng mã lỗi → nghĩa + AI nên làm gì (xem §4) |

### 2a. Tham số in 2 mặt / màu in

Áp dụng cho `print_files` và `save_preset` (preset lưu đúng giá trị truyền vào).

| Tham số | Kiểu | Bỏ trống = | `true` | `false` |
|---|---|---|---|---|
| `duplex` | bool? | **theo máy in (không ép)** | 2 mặt, lật cạnh dài | 1 mặt |
| `color` | bool? | **theo máy in (không ép)** | in màu | in đen trắng |

- `colorMode` (chuỗi: `AsPrinter` / `AsDocument` / `Color` / `Grayscale`) **thắng `color`** khi có truyền. Chuỗi lạ → coi như `AsPrinter`.
- Bỏ trống `duplex` hoặc `color` thì Printonator **không đụng tới máy in** cho thuộc tính đó — máy in tự quyết như khi in từ Word/Chrome. (Trước đây bỏ trống bị ép thành 1 mặt / đen trắng.)

**In đen trắng chắc tới đâu:** mức độ phụ thuộc định dạng file.

| Định dạng | Đen trắng có chắc không |
|---|---|
| PDF (in thẳng, cấu hình mặc định) | **Chắc chắn** — Printonator tự đổi sang đen trắng trước khi gửi máy in, driver nào cũng vậy |
| Word / Excel / PowerPoint | Nhờ trình điều khiển máy in làm theo; đa số máy in văn phòng làm được, máy lạ thì không đảm bảo |
| Ảnh / TXT / CSV / file có dấu mờ | **Chắc chắn** khi máy có Edge/Chrome — Printonator đổi trang sang đen trắng trước khi in. Máy không có trình duyệt nào thì lại nhờ trình điều khiển máy in |
| Lô gộp nhiều file thành 1 bản in | **Chắc chắn** — bản in luôn dựng qua trình duyệt; máy không có Edge/Chrome thì báo lỗi, không in ra bản còn màu |
| PDF cần dựng lại (khổ giấy khác, thu phóng, xoay, chất lượng khác mặc định) | Nhờ trình điều khiển máy in làm theo |
| In sang máy ảo (Microsoft Print to PDF / XPS) — PDF / ảnh / TXT / CSV | **Chắc chắn** — file xuất ra đã đổi sang đen trắng |
| In sang máy ảo — Word / Excel / PowerPoint | **Không đổi** — file xuất ra vẫn giữ màu gốc (chương trình gốc tự xuất bản màu) |

> Engine in (thứ tự đăng ký, engine đầu tiên `CanHandle` thắng — KHÔNG bundle lib):
> 1. `OfficeComPrintEngine` — Word/Excel/PowerPoint COM nếu có trên máy (giữ page setup/section).
> 2. `LibreOfficePrintEngine` — `soffice --headless --pt` nếu máy có LibreOffice.
> 3. `BrowserPrintEngine` — Chrome/Edge headless (CDP printToPDF) cho PDF/ảnh/TXT: áp page range/scale/khổ giấy;
>    PDF slicing qua `WindowsPdfRasterizer` (Windows.Data.Pdf, API có sẵn).
> 4. `WatermarkPrintEngine` — engine bọc: có watermark text → render chèn dấu mờ, không thì chuyển thẳng xuống trong.
> 5. `SpoolPrintEngine` — shell "printto" fallback mọi định dạng.
> Gộp lô (merge) và trang bìa (cover) đi qua `MergePrintEngine` / `CoverPageRenderer` (HTML → browser → PDF tạm → in).
> Xem `src/Printonator.Spool/Printing/`.

Mọi tool trả JSON `{ok:true, ...}` hoặc `{ok:false, error:{code, category, message, hint, suggestedAction}}` —
không ném, không lộ đường dẫn/Detail cho AI.

### 2b. Giới hạn đường dẫn in (thêm 2026-12-22)

`print_files`/`estimate_print_job` kiểm đường dẫn TRƯỚC `File.Exists`:

- **UNC / device path bị từ chối** (`\\server\share\x.pdf`, `\\.\pipe\…`) → `UNSUPPORTED_FORMAT`. Lý do: `File.Exists` trên đường dẫn UNC đã bắn SMB/NTLM ra ngoài trước khi bất kỳ guard nào chạy.
- **`PRINTONATOR_ALLOWED_ROOTS`** (phân tách `;`, tuỳ chọn): đặt xong thì AI chỉ in được file nằm trong các gốc đó, ngoài ra → `PRINTER_NO_PERMISSION`. Rỗng = không giới hạn gốc (vẫn chặn UNC).

## 3. An toàn (PrintGuard) — fail-closed

| Biến env / config | Mặc định | Ý nghĩa |
|---|---|---|
| `PRINTONATOR_REQUIRE_APPROVE` | `true` | Bắt buộc duyệt mới in. **Standalone: `print_files` trả `APPROVAL_REQUIRED` (không in)** vì job chờ duyệt không hiện được trong app (khác tiến trình). Đặt `false` + `PRINTONATOR_ALLOWED_PRINTERS` để AI tự in |
| `PRINTONATOR_ALLOWED_PRINTERS` | rỗng | Chỉ in vào các máy này (phân tách `,`). **Rỗng + không duyệt = từ chối khởi hành (fail-closed)** |
| `PRINTONATOR_MAX_PAGES_PER_BATCH` | `200` | Trang/lô (cộng dồn cả hàng đợi). File chưa probe số trang = ngân sách bảo thủ 50 trang |
| `PRINTONATOR_MAX_FILES_PER_BATCH` | `50` | Số file/lô |
| `PRINTONATOR_MAX_COPIES_PER_FILE` | `100` | Bản in tối đa/file (chống in 999 bản) |
| `PRINTONATOR_GUARD_FILE` | — | File JSON cấu hình McpGuardConfig (thay env) |
| `PRINTONATOR_AUDIT_LOG` | `%APPDATA%\Printonator\audit.log` | Audit JSON lines, chỉ ghi whitelist field (không lộ path/secret) |

Ví dụ tự in:
```bash
$env:PRINTONATOR_REQUIRE_APPROVE="false"
$env:PRINTONATOR_ALLOWED_PRINTERS="Canon LBP151 (222),Microsoft Print to PDF"
$env:PRINTONATOR_MAX_PAGES_PER_BATCH="300"
dotnet run --project src/Printonator.Mcp
```

**Duyệt lệnh in** (khi `REQUIRE_APPROVE=true`, mặc định): `print_files` trả **`APPROVAL_REQUIRED`** và
KHÔNG in. Lý do: MCP server chạy ở tiến trình riêng, không chia hàng đợi với app Printonator — job chờ duyệt
đặt vào queue của chính tiến trình MCP sẽ không bao giờ hiện trong màn duyệt của app, tức là kẹt vĩnh viễn.
Trả lỗi rõ còn hơn báo `ok:true` rồi không in gì.

Muốn AI tự in: đặt `PRINTONATOR_REQUIRE_APPROVE=false` **và** `PRINTONATOR_ALLOWED_PRINTERS` (bắt buộc —
allowlist rỗng + không duyệt = fail-closed `PRINTER_NO_PERMISSION`). Cố ý KHÔNG có tool `approve_job`:
client gọi được `print_files` thì cũng gọi được `approve_job`, cổng duyệt thành hình thức.
AI chỉ được `reject_job(jobId)` (từ chối → Cancelled).

## 3b. Bảng mã lỗi (dùng được cho AI)

Tra cứu động: `get_error_reference` — gọi khi gặp `{ok:false, error:{code}}`. Bảng đủ mọi mã với cột
"AI nên làm gì". Một số hay gặp:

| Mã | Nghĩa | AI nên làm |
|---|---|---|
| `PRINTER_OFFLINE` | Máy offline | `list_printers` xem available; `pick_printer` chọn máy khác, in lại |
| `PRINTER_NO_PERMISSION` | Máy ngoài allowlist | `get_guard_config` xem allowlist; chọn máy trong đó hoặc báo người dùng thêm `PRINTONATOR_ALLOWED_PRINTERS` |
| `APPROVAL_REQUIRED` | `REQUIRE_APPROVE=true` (mặc định) nên AI không được tự in, và không có màn duyệt nào đọc được queue của tiến trình MCP | Báo người dùng: đặt `PRINTONATOR_REQUIRE_APPROVE=false` + `PRINTONATOR_ALLOWED_PRINTERS="Tên máy"`, hoặc tự in qua app Printonator |
| `JOB_NOT_FOUND` | job_id không có | `list_jobs` lấy đúng job_id |
| `MAX_BATCH_EXCEEDED` | Vượt giới hạn | Chia nhỏ lô |
| `SPOOLER_BUSY` | Máy/queue bận | Chờ vài giây, thử lại |

## 3c. AI workflow chuẩn (auto in từ prompt)

1. `get_guard_config` → `canAutoPrint:false` thì nhờ người dùng cấu hình, ngừng.
2. `pick_printer` (hoặc `print_files` bỏ trống `printer`) → chọn máy vật lý rảnh.
3. `print_files(paths, printer?, duplex?, paper?, ...)` → `jobIds`.
4. Poll `job_status` mỗi ~1–2s đến khi `Done`/`Error`.
5. Lỗi → `get_error_reference <code>` → làm theo `aiAction` → thử lại.

Ví dụ:

> **Người dùng:** "In file này 2 mặt khổ A4, máy nào rảnh thì in"
>
> AI: `list_printers` → Canon LBP rảnh · `print_files(paths:["C:\hopdong.docx"], printer:"Canon LBP151 (222)", duplex:true, paper:"A4")` → `{ok:true, jobIds}` · `job_status` → `{state:"Done"}` → **"Đã in xong 2 mặt A4 vào Canon LBP151 (222)."**

## 4. Penpot — CHỈ LÀ NGUỒN THIẾT KẾ (không phải đối tượng in)

Penpot không liên quan tới in. Bản thiết kế UI của app đã vẽ sẵn trên Penpot (self-host) — **dùng MCP của Penpot
để ĐỌC cấu trúc/text shapes** rồi dựng app bám theo. Xem `docs/COMPARISON_PENPOT.md` (trích xuất từng element).

> Bản trước có tool `penpot_print_file` (in board) — đÃ bỏ vì sai vai trò; Penpot chỉ để đọc design,
> không phải nguồn file in.

## 5. Luồng job (trạng thái)

```
User(UI)  → Queued → Converting → Spooling → Done / Error(reason code + tiếng Việt)
Mcp + approve on → AwaitingApproval → (duyệt trong app) → Queued → ...
Mcp approve off → Enqueue thẳng như User
```

## 6. Kiểm thử nhanh

```bash
dotnet build Printonator.sln
dotnet test tests/Printonator.Core.Tests      # 102 (PrintGuard/Preset/Approve/Queue/error-routing/history/queue-store)
dotnet test tests/Printonator.Mcp.Tests       # 6   (tool shape, error reference, pick printer)
dotnet test tests/Printonator.Spool.Tests     # 4   (E2E print-to-PDF)
dotnet test tests/Printonator.UITests         # 27  (FlaUI — cần desktop)
```