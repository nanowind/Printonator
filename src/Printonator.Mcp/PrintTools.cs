using System.ComponentModel;
using ModelContextProtocol.Server;
using Printonator.Core;
using Printonator.Core.Models;
using Printonator.Core.Presets;
using Printonator.Core.Safety;
using Printonator.Mcp.Probing;
using Printonator.Spool.Printing;

namespace Printonator.Mcp;

/// <summary>
/// Các tool "AI in giùm" qua MCP. Mọi tool trả JSON {ok, ...} / {ok:false, error:{code,...}} —
/// không bao giờ ném exception, không lộ đường dẫn/Detail cho AI.
/// An toàn: tất cả đi qua PrintGuard (allowlist, quota, approve, audit).
/// </summary>
[McpServerToolType]
public static class PrintTools
{
    private static readonly string[] ImageFormats = ["PNG", "JPG", "JPEG", "TIFF", "BMP", "GIF", "WEBP"];

    /// <summary>
    /// Cổng duyệt tuần tự — chống TOCTOU: 2 request print_files song song cùng đọc quota 0 rồi cùng Enqueue.
    /// </summary>
    private static readonly SemaphoreSlim AdmitGate = new(1, 1);

    // ============ Máy in ============

    [McpServerTool, Description("Liệt kê máy in kèm trạng thái (available/offline), khổ giấy, duplex, màu, khay giấy.")]
    public static object ListPrinters()
    {
        try
        {
            var r = new PrinterService().ListPrinters();
            if (!r.IsSuccess) return Fail(r.Error!);
            return new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["printers"] = r.Value!.Select(PrinterDto),
            };
        }
        catch (Exception ex)
        {
            return Fail(Err(ex, "Lỗi khi đọc máy in."));
        }
    }

    // ============ In file ============

    [McpServerTool, Description(
        "In hàng loạt các file (pdf/image/docx...). AI KHÔNG cần chỉ máy in — bỏ trống printer = hệ thống tự chọn máy in vật lý sẵn sàng (xem pick_printer). Trả job_id cho từng file + ước lượng trang. " +
        "Nếu cấu hình còn bắt buộc duyệt (mặc định), tool trả APPROVAL_REQUIRED và KHÔNG in — chạy get_guard_config để biết, và người dùng cần đặt PRINTONATOR_REQUIRE_APPROVE=false + allowlist để AI tự in được.")]
    public static async Task<object> PrintFiles(
        [Description("Đường dẫn các file cần in")] string[] paths,
        [Description("Tên máy in (để trống hoặc 'mặc định' = máy in mặc định Windows)")] string? printer = null,
        [Description("Số bản in (1-100)")] int copies = 1,
        [Description("In 2 mặt: true = 2 mặt (gáy dài), false = 1 mặt. Không truyền = theo máy in (không ép 1/2 mặt).")] bool? duplex = null,
        [Description("Khổ giấy. Mọi tên trong trường 'paper' của list_printers đều dùng được ở đây; ngoài ra nhận AsDocument (theo khổ trong tài liệu). Bỏ trống = theo khổ máy in đang đặt.")] string? paper = null,
        [Description("Trang cần in: All, 2,5, 3-4, S2:1-3")] string? pageRange = null,
        [Description("In màu (giữ cho tương thích: true = Color, false = Grayscale). Không truyền = theo máy in.")] bool? color = null,
        [Description("Chế độ màu: AsPrinter/AsDocument/Color/Grayscale. Bỏ trống = theo máy in (AsPrinter), tài liệu màu vẫn in màu; truyền Grayscale mới in đen trắng.")] string? colorMode = null,
        [Description("Khay giấy (Paper source) — ví dụ 'Khay 1', 'Nạp tay (Manual)'; bỏ trống = máy tự chọn")] string? paperSource = null,
        [Description("Scale mode: AsDocument/ShrinkToPrintable/FitToPrintable/Original/Fill/Zoom")] string? scaleMode = null,
        [Description("Số trang trên mỗi tờ (N-up): 1 = không gom, 2/4/6/9/16")] int pagesPerSheet = 1,
        [Description("Chỉ in trang lẻ/chẵn: All/Odd/Even (bỏ trống = All)")] string? parity = null,
        [Description("Độ phân giải: AsPrinter/High/Medium/Low/Draft (bỏ trống = driver quyết)")] string? quality = null)
    {
        // Khổ giấy: nhận tên bất kỳ nhưng PHẢI có trong danh mục, kiểm TRƯỚC BuildAndQueue (lambda
        // cấu hình là Action nên không trả lỗi ra được). Gán thẳng chuỗi lạ vào cfg.PaperSize thì
        // engine bỏ qua khổ và in theo khổ driver — AI nhận ok:true trong khi giấy ra khác yêu cầu.
        var paperName = paper?.Trim();
        if (!string.IsNullOrWhiteSpace(paperName)
            && !paperName.Equals(PaperCatalog.AsDocument, StringComparison.OrdinalIgnoreCase)
            && PaperCatalog.Dimensions(paperName) is null)
            return Fail(InvalidPaper(paperName));
        // Chuẩn hoá "asdocument" → hằng số: CdpPrintParams/BrowserPrintEngine so sánh ordinal
        // (phân biệt hoa thường) nên chuỗi thô viết thường sẽ không nhận ra, và khổ rơi về mặc định browser.
        if (paperName is not null && paperName.Equals(PaperCatalog.AsDocument, StringComparison.OrdinalIgnoreCase))
            paperName = PaperCatalog.AsDocument;

        return await BuildAndQueue(paths, printer, cfg =>
        {
            cfg.Copies = copies;
            // Bỏ trống duplex = AsPrinter (theo máy in) — KHÔNG ép 1 mặt; gán shim bool chỉ khi caller TRUYỀN.
            // (Giống color: gán false sẽ thành Simplex và mở DEVMODE máy in cho job user không hề cấu hình.)
            if (duplex is not null) cfg.Duplex = duplex.Value;
            // colorMode (mới) ưu tiên hơn bool color (cũ, giữ tương thích).
            // Bỏ trống cả hai = AsPrinter (theo máy in), khớp mặc định UI; chỉ khi caller TRUYỀN
            // bool color mới giữ map cũ: true = Color, false = Grayscale.
            cfg.ColorMode = colorMode is not null
                ? ParseColorMode(colorMode)
                : color is null
                    ? PrintColorMode.AsPrinter
                    : color.Value ? PrintColorMode.Color : PrintColorMode.Grayscale;
            if (!string.IsNullOrWhiteSpace(paperName)) cfg.PaperSize = paperName;
            if (!string.IsNullOrWhiteSpace(pageRange)) cfg.PageRange = pageRange;
            if (!string.IsNullOrWhiteSpace(paperSource)) cfg.PaperSource = paperSource;
            cfg.ScaleMode = ParseScaleMode(scaleMode);
            if (pagesPerSheet > 1) cfg.PagesPerSheet = Math.Clamp(pagesPerSheet, 2, 16);
            cfg.Parity = ParseParity(parity);
            cfg.Quality = ParseQuality(quality);
        }, "print_files");
    }

    // ============ Preset ============

    [McpServerTool, Description("Liệt kê các preset cấu hình in đã lưu (tên + cấu hình).")]
    public static object GetPresets()
    {
        try
        {
            var presets = PresetStore.Default.Load();
            return new Dictionary<string, object?> { ["ok"] = true, ["presets"] = presets.Select(PresetDto) };
        }
        catch (Exception ex) { return Fail(Err(ex, "Không đọc được danh sách preset.")); }
    }

    [McpServerTool, Description("Lưu một preset cấu hình in để dùng lại (print_with_preset).")]
    public static object SavePreset(
        [Description("Tên preset (ví dụ 'Hợp đồng 2 mặt')")] string name,
        [Description("Số bản in (1-100)")] int copies = 1,
        [Description("In 2 mặt: true = 2 mặt (gáy dài), false = 1 mặt. Không truyền = theo máy in (preset không ép 1/2 mặt).")] bool? duplex = null,
        string? paper = null,
        [Description("Máy in mặc định của preset")] string? printer = null,
        [Description("In màu (giữ cho tương thích: true = Color, false = Grayscale). Không truyền = theo máy in.")] bool? color = null)
    {
        try
        {
            var preset = new Preset
            {
                Name = name.Trim(),
                Copies = Math.Clamp(copies, 1, 100),
                Duplex = duplex ?? false,
                // Set ĐỦ enum để PresetDto (get_presets) không tự vả mặt: duplex:true + duplexMode:"AsPrinter".
                // Ngữ nghĩa giống bool cũ: true = LongEdge (2 mặt), false = Simplex (1 mặt); BỎ TRỐNG = AsPrinter
                // (theo máy in) — KHÔNG ghi Simplex vào preset cho cấu hình caller không hề đặt.
                DuplexMode = duplex is null
                    ? PrintDuplexMode.AsPrinter
                    : duplex.Value ? PrintDuplexMode.LongEdge : PrintDuplexMode.Simplex,
                PaperSize = string.IsNullOrWhiteSpace(paper) ? "A4" : paper,
                PrinterName = printer,
                // Không truyền color = AsPrinter (theo máy in), KHÔNG mặc định Grayscale vào preset;
                // truyền color thì giữ map cũ: true = Color, false = Grayscale.
                ColorMode = color is null
                    ? PrintColorMode.AsPrinter
                    : color.Value ? PrintColorMode.Color : PrintColorMode.Grayscale,
            };
            var ok = PresetStore.Default.Save(preset);
            if (ok)
            {
                AppServices.GuardInstance.Audit("save_preset", "ok", new Dictionary<string, object?> { ["presetName"] = name, ["ok"] = true });
                return new Dictionary<string, object?> { ["ok"] = true, ["preset"] = PresetDto(preset) };
            }
            return Fail(PrintErrorFactory.InvalidPreset("Tên preset không hợp lệ."));
        }
        catch (Exception ex) { return Fail(Err(ex, "Lưu preset thất bại.")); }
    }

    [McpServerTool, Description("In các file theo một preset đã lưu.")]
    public static async Task<object> PrintWithPreset(
        [Description("Tên preset")] string presetName,
        [Description("Đường dẫn các file cần in")] string[] paths,
        [Description("Ghi đè máy in (bỏ trống = dùng máy trong preset)")] string? printer = null)
    {
        var preset = PresetStore.Default.Load().FirstOrDefault(p => p.Name.Equals(presetName, StringComparison.OrdinalIgnoreCase));
        if (preset is null)
            return Fail(PrintErrorFactory.PresetNotFound(presetName));
        var effectivePrinter = string.IsNullOrWhiteSpace(printer) ? preset.PrinterName : printer;
        return await BuildAndQueue(paths, effectivePrinter, cfg =>
        {
            // Use Preset.ToPrintConfig() — single source of truth for preset → config mapping
            preset.ToPrintConfig().CopyInto(cfg);
            if (!string.IsNullOrWhiteSpace(printer)) cfg.PrinterName = printer;
        }, "print_with_preset");
    }

    // ============ Hàng đợi / trạng thái ============

    [McpServerTool, Description("Liệt kê jobs trong hàng đợi (lọc theo trạng thái nếu cần: queued/awaitingapproval/converting/done/error/cancelled).")]
    public static object ListJobs(
        [Description("Lọc theo trạng thái (bỏ trống = tất cả)")] string? status = null)
    {
        var jobs = AppServices.Queue.Jobs.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(status))
        {
            var target = status.Trim();
            jobs = jobs.Where(j => j.State.ToString().Equals(target, StringComparison.OrdinalIgnoreCase));
        }
        return new Dictionary<string, object?> { ["ok"] = true, ["jobs"] = jobs.Select(JobDto) };
    }

    [McpServerTool, Description("Xem chi tiết 1 job (trạng thái, lỗi nếu có, cấu hình).")]
    public static object JobStatus([Description("job_id (UUID)")] string jobId)
    {
        var job = FindJob(jobId);
        if (job is null)
            return Fail(JobNotFound(jobId));
        return new Dictionary<string, object?> { ["ok"] = true, ["job"] = JobDto(job) };
    }

    [McpServerTool, Description("Hủy 1 job đang chờ hoặc đang in (job đang in sẽ dừng engine thật, chuyển trạng thái Cancelled).")]
    public static object CancelJob([Description("job_id (UUID)")] string jobId)
    {
        var job = FindJob(jobId);
        if (job is null)
            return Fail(JobNotFound(jobId));
        if (AppServices.Queue.CancelJob(job))
        {
            AppServices.GuardInstance.Audit("cancel_job", "ok", new Dictionary<string, object?> { ["jobId"] = jobId, ["ok"] = true });
            return new Dictionary<string, object?> { ["ok"] = true, ["jobId"] = jobId, ["state"] = "Cancelled" };
        }
        return Fail(new PrintError
        {
            Code = ErrorCodes.SpoolerBusy,
            Category = PrintErrorCategory.Config,
            Message = $"Job {jobId} đã kết thúc hoặc đang chờ duyệt — không hủy bằng cancel_job được.",
            Hint = "Job chờ duyệt: dùng reject_job. Job đang chờ in giữa lô: dùng cancel_job khi nó còn ở trạng thái chờ.",
        });
    }

    // ============ Ước lượng / in lại ============

    [McpServerTool, Description(
        "Ước lượng số TRANG và số TỜ sẽ in cho một lô file TRƯỚC khi in (không đẩy gì vào spooler). " +
        "Dùng khi người dùng hỏi 'in hết chỗ này tốn bao nhiêu giấy', hoặc trước print_files để biết có vượt quota không.")]
    public static object EstimatePrintJob(
        [Description("Đường dẫn các file cần ước lượng")] string[] paths,
        [Description("Số bản in mỗi file (1-100)")] int copies = 1,
        [Description("Số trang trên mỗi tờ (N-up): 1 = không gom")] int pagesPerSheet = 1,
        [Description("In 2 mặt: true = 2 mặt (gáy dài), false = 1 mặt, bỏ trống = theo máy in")] bool? duplex = null,
        [Description("Trang cần in: All, 2,5, 3-4")] string? pageRange = null,
        [Description("Chỉ in trang lẻ/chẵn: All/Odd/Even (bỏ trống = All) — phải khớp print_files để con số không lệch")] string? parity = null)
    {
        if (paths is null || paths.Length == 0)
            return Fail(new PrintError
            {
                Code = ErrorCodes.NoFilesSelected,
                Category = PrintErrorCategory.Config,
                Message = "Không có file nào được chỉ định.",
                Hint = "Truyền đầy đủ tham số paths.",
            });
        if (paths.Length > AppServices.GuardConfig.MaxFilesPerBatch)
            return Fail(new PrintError
            {
                Code = ErrorCodes.MaxBatchExceeded,
                Category = PrintErrorCategory.Config,
                Message = $"Quá nhiều file để ước lượng ({paths.Length}).",
                Hint = $"Tối đa {AppServices.GuardConfig.MaxFilesPerBatch} file mỗi lần.",
            });
        if (pageRange is not null && pageRange.Length > 200)
            return Fail(new PrintError
            {
                Code = ErrorCodes.InvalidPageRange,
                Category = PrintErrorCategory.Config,
                Message = "pageRange quá dài.",
                Hint = "Dùng dạng ngắn: All, 1-5, 1,3,7.",
            });

        var perFile = new List<object>();
        var totalPages = 0;
        var unknown = new List<string>();
        foreach (var p in paths)
        {
            var pathBlock = AppServices.GuardConfig.ValidatePath(p ?? "");
            if (pathBlock is not null) return Fail(pathBlock);

            var fileName = Path.GetFileName(p ?? "");
            var format = Path.GetExtension(p ?? "").TrimStart('.').ToUpperInvariant();
            int pages;
            if (!File.Exists(p))
            {
                perFile.Add(new Dictionary<string, object?>
                {
                    ["fileName"] = fileName,
                    ["ok"] = false,
                    ["error"] = ErrorCodes.FileNotFound,
                });
                continue;
            }

            // PDF: đếm thật (probe rẻ). Các định dạng khác phải mở app gốc → coi là CHƯA BIẾT,
            // báo rõ thay vì bịa số (đúng nguyên tắc "không nói dối AI").
            pages = format == "PDF" ? Probing.PdfPageCountProbe.TryCount(p) : 0;
            if (pages <= 0)
            {
                unknown.Add(fileName);
                var budget = PrintQueue.UnknownPageBudget;
                totalPages += budget * Math.Max(copies, 1);
                perFile.Add(new Dictionary<string, object?>
                {
                    ["fileName"] = fileName,
                    ["format"] = format,
                    ["pages"] = (int?)null,
                    ["estimatedPages"] = budget,
                    ["note"] = "Chưa đếm được số trang — dùng ngân sách bảo thủ như quota.",
                });
                continue;
            }

            int selected = pages;
            if (!string.IsNullOrWhiteSpace(pageRange)
                && !pageRange.Trim().Equals("All", StringComparison.OrdinalIgnoreCase))
            {
                var probeJob = new PrintJob
                {
                    FilePath = p,
                    FileName = fileName,
                    Format = format,
                    Config = new PrintConfig { PageRange = pageRange, Copies = Math.Max(copies, 1) },
                    PageCount = pages,
                };
                var resolved = probeJob.ResolvePhysicalPages();
                if (!resolved.IsSuccess)
                    return Fail(resolved.Error!);
                selected = resolved.Value!.Length;
            }
            // Lọc lẻ/chẵn như print_files sẽ làm — nếu bỏ qua, lô "chỉ trang lẻ" ước gấp đôi thực tế.
            selected = ParseParity(parity) switch
            {
                PageParityFilter.Odd => (int)Math.Ceiling(selected / 2.0),
                PageParityFilter.Even => selected / 2,
                _ => selected,
            };

            var sheetsPerPageSet = pagesPerSheet > 1
                ? (int)Math.Ceiling(selected / (double)Math.Clamp(pagesPerSheet, 2, 16))
                : selected;
            // Số TỜ của MỘT bản: N-up gộp trang lên tờ TRƯỚC, duplex chia đôi số tờ SAU.
            // Trước đây tính 2 công thức khác gốc → pagesPerSheet=4 + duplex báo 3 tờ và 5 tờ/bản
            // cùng lúc (không thể cả hai đúng).
            var perCopySheets = duplex == true
                ? (int)Math.Ceiling(sheetsPerPageSet / 2.0)
                : sheetsPerPageSet;
            totalPages += selected * Math.Max(copies, 1);

            perFile.Add(new Dictionary<string, object?>
            {
                ["fileName"] = fileName,
                ["format"] = format,
                ["pages"] = pages,
                ["selectedPages"] = selected,
                ["sheets"] = Math.Max(perCopySheets, 1) * Math.Max(copies, 1),
                ["perCopySheets"] = Math.Max(perCopySheets, 1),
            });
        }

        var totalSheets = perFile.Sum(f =>
            f is Dictionary<string, object?> d && d.TryGetValue("sheets", out var s) && s is int n ? n : 0);

        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["files"] = perFile,
            ["totalPages"] = totalPages,
            ["totalSheets"] = totalSheets,
            ["copies"] = copies,
            ["pagesPerSheet"] = pagesPerSheet,
            ["duplex"] = duplex,
            ["unknownPageCountFiles"] = unknown,
            ["exceedsPageQuota"] = AppServices.GuardConfig.MaxPagesPerBatch > 0
                                   && totalPages > AppServices.GuardConfig.MaxPagesPerBatch,
            ["pageQuota"] = AppServices.GuardConfig.MaxPagesPerBatch,
        };
    }

    [McpServerTool, Description(
        "In lại một job đã lỗi hoặc bị hủy trong hàng đợi (KHÔNG tạo job mới). " +
        "Chỉ nhận job ở trạng thái error/cancelled; job đang in hoặc đã xong thì từ chối.")]
    public static object RetryPrintJob(
        [Description("job_id (UUID) cần in lại")] string jobId)
    {
        var job = FindJob(jobId);
        if (job is null) return Fail(JobNotFound(jobId));

        if (job.State is not (JobState.Error or JobState.Cancelled))
            return Fail(new PrintError
            {
                Code = ErrorCodes.SpoolerBusy,
                Category = PrintErrorCategory.Config,
                Message = $"Job {jobId} đang ở trạng thái {job.State} — chỉ in lại được job đã lỗi hoặc đã hủy.",
                Hint = "job_status để xem trạng thái; job đang chờ in thì không cần in lại.",
            });

        // Chống in TRÙNG: nếu chính file+cấu hình này vừa được gửi đi trong 2 phút (job khác đang
        // chờ in / đang in / vừa xong), in lại sẽ ra thêm một bộ giấy nữa. Trả lỗi rõ thay vì im lặng.
        var recent = AppServices.Queue.Jobs.FirstOrDefault(other =>
            other.Id != job.Id
            && other.FilePath.Equals(job.FilePath, StringComparison.OrdinalIgnoreCase)
            && other.Config.Copies == job.Config.Copies
            && other.CreatedAt > DateTimeOffset.UtcNow.AddMinutes(-2)
            && other.State is JobState.Queued or JobState.Converting or JobState.Spooling or JobState.Done);
        if (recent is not null)
            return Fail(new PrintError
            {
                Code = ErrorCodes.SpoolerBusy,
                Category = PrintErrorCategory.Config,
                Message = $"File \"{job.FileName}\" vừa được in (job {recent.Id}, {recent.State}) trong 2 phút qua.",
                Hint = "Kiểm tra hàng đợi/máy in trước — in lại lúc này rất dễ ra thêm một bộ giấy nữa.",
            });

        AppServices.Queue.ProcessExisting(job);
        AppServices.GuardInstance.Audit("retry_print_job", "ok",
            new Dictionary<string, object?> { ["jobId"] = jobId, ["fileCount"] = 1 });
        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["jobId"] = jobId,
            ["state"] = "Queued",
        };
    }

    // ============ Tự chọn máy in ============

    [McpServerTool, Description(
        "Tự chọn máy in phù hợp nhất: ưu tiên máy VẬT LÝ đang sẵn sàng (không máy ảo PDF/XPS/OneNote/Fax). " +
        "Có thể lọc theo khổ giấy / duplex / màu. Dùng trước print_files khi AI không biết nên in máy nào.")]
    public static object PickPrinter(
        [Description("Bắt buộc khổ giấy (vd A4/A3/Letter) — bỏ trống = mọi khổ")] string? paper = null,
        [Description("Bắt buộc in 2 mặt")] bool requireDuplex = false,
        [Description("Bắt buộc in màu")] bool requireColor = false)
    {
        // Cùng luật với print_files: tên khổ lạ bị từ chối NGAY, nếu không pick_printer trả về một
        // máy in "đáp ứng" rồi print_files chặn chính tên đó — hai tool tự mâu thuẫn.
        var paperName = paper?.Trim();
        if (!string.IsNullOrWhiteSpace(paperName) && PaperCatalog.Dimensions(paperName) is null)
            return Fail(InvalidPaper(paperName));

        try
        {
            var printers = new PrinterService().ListPrinters();
            if (!printers.IsSuccess) return Fail(printers.Error!);
            var picked = PickBestPrinter(printers.Value ?? [], paperName, requireDuplex, requireColor);
            if (picked is null)
                return Fail(new PrintError
                {
                    Code = ErrorCodes.PrinterNotFound,
                    Category = PrintErrorCategory.Printer,
                    Message = "Không có máy in đáp ứng yêu cầu.",
                    Hint = "Chạy list_printers để xem máy khả dụng + yêu cầu của bạn (khổ/duplex/màu); hoặc đặt PRINTONATOR_ALLOWED_PRINTERS nếu máy bị chặn.",
                });

            // Top 5 ứng viên xếp hạng — để AI tự cân nhắc nếu không đồng ý máy đầu
            var candidates = (printers.Value ?? [])
                .Where(p => AppServices.GuardConfig.IsPrinterAllowed(p.Name))
                .OrderByDescending(p => p.IsAvailable)
                .ThenBy(p => p.IsVirtual)
                .ThenByDescending(p => p.IsDefault)
                .Take(5)
                .Select(PrinterDto);
            return new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["printer"] = picked.Name,
                ["available"] = picked.IsAvailable,
                ["physical"] = !picked.IsVirtual,
                ["isDefault"] = picked.IsDefault,
                ["reason"] = picked.IsAvailable
                    ? (picked.IsVirtual ? "Máy ảo khả dụng (không có máy vật lý) — hãy xác nhận trước khi in." : "Máy vật lý đang sẵn sàng.")
                    : "Máy vật lý duy nhất khả dụng (có thể offline — kiểm tra trước khi in).",
                ["candidates"] = candidates,
            };
        }
        catch (Exception ex)
        {
            return Fail(Err(ex, "Lỗi khi chọn máy in."));
        }
    }

    /// <summary>Xếp hạng máy in tốt nhất: available > máy vật lý > default; lọc theo allowlist + khổ/duplex/màu.
    /// Helper THUẦN (nhận List&lt;PrinterInfo&gt;) — test được không cần spooler thật.</summary>
    internal static PrinterInfo? PickBestPrinter(
        IReadOnlyList<PrinterInfo> printers, string? paper, bool requireDuplex, bool requireColor)
    {
        if (printers is null || printers.Count == 0) return null;
        // LƯU Ý: KHÔNG fail-closed ở đây. PickBestPrinter chỉ ĐỀ XUẤT máy (pick_printer) hoặc được
        // gọi từ nhánh đã có allowlist khác rỗng — biên an toàn thật nằm ở PrintGuard.Validate +
        // McpGuardConfig.IsStandaloneAutoPrintAllowed() trong BuildAndQueue.
        return printers
            .Where(p => AppServices.GuardConfig.IsPrinterAllowed(p.Name))
            .Where(p => string.IsNullOrWhiteSpace(paper) || ContainsPaper(p, paper))
            .Where(p => !requireDuplex || p.SupportsDuplex)
            .Where(p => !requireColor || p.SupportsColor)
            .OrderByDescending(p => p.IsAvailable)
            .ThenBy(p => p.IsVirtual)       // máy vật lý trước máy ảo
            .ThenByDescending(p => p.IsDefault)
            .FirstOrDefault();
    }

    private static bool ContainsPaper(PrinterInfo p, string paper)
        => (p.SupportedPaperSizes?.Contains(paper, StringComparer.OrdinalIgnoreCase) ?? false)
           || (p.SupportedPaperSizes?.Any(s => s.Contains(paper, StringComparison.OrdinalIgnoreCase)) ?? false);

    // ============ Duyệt job ============

    // KHÔNG có tool approve_job ở đây (cố ý): nếu AI duyệt được job của chính nó thì
    // RequireApprove không còn là biên giới an toàn.
    // Muốn AI tự in → đặt PRINTONATOR_REQUIRE_APPROVE=false + PRINTONATOR_ALLOWED_PRINTERS.
    // (RequireApprove=true giờ trả APPROVAL_REQUIRED ngay từ print_files vì không có màn duyệt nào
    // đọc được queue của tiến trình MCP — xem PrintTools.BuildAndQueue.)

    [McpServerTool, Description(
        "Từ chối 1 job đang chờ duyệt (state=awaitingapproval) — job chuyển cancelled, không in. "
        + "Giữ lại để client cũ không vỡ; hiện print_files không tạo job chờ duyệt nữa.")]
    public static object RejectJob([Description("job_id (UUID)")] string jobId)
    {
        var job = FindJob(jobId);
        if (job is null) return Fail(JobNotFound(jobId));
        if (job.State != JobState.AwaitingApproval || job.Source != JobSource.Mcp) return Fail(JobNotApprovable(job));
        if (!AppServices.Queue.RejectJob(job))
            return Fail(JobNotApprovable(job));
        AppServices.GuardInstance.Audit("reject_job", "ok", new Dictionary<string, object?> { ["jobId"] = jobId, ["ok"] = true });
        return new Dictionary<string, object?> { ["ok"] = true, ["jobId"] = jobId, ["state"] = "Cancelled" };
    }

    // ============ Cấu hình an toàn + tra cứu lỗi ============

    [McpServerTool, Description(
        "Xem cấu hình an toàn đang áp dụng: máy được phép (allowlist), có bắt buộc duyệt không, giới hạn trang/file/bản. " +
        "Gọi trước khi in để biết AI có tự in được không.")]
    public static object GetGuardConfig()
    {
        var cfg = AppServices.GuardConfig;
        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["requireApprove"] = cfg.RequireApprove,
            ["canAutoPrint"] = !cfg.RequireApprove && cfg.AllowedPrinters.Length > 0,
            ["allowedPrinters"] = cfg.AllowedPrinters,
            ["maxPagesPerBatch"] = cfg.MaxPagesPerBatch,
            ["maxFilesPerBatch"] = cfg.MaxFilesPerBatch,
            ["maxCopiesPerFile"] = cfg.MaxCopiesPerFile,
        };
    }

    [McpServerTool, Description(
        "Tra cứu bảng mã lỗi Printonator: mỗi mã → nghĩa là gì + AI nên làm gì để khắc phục. " +
        "Gọi khi gặp lỗi {ok:false, error:{code}} để biết cách xử lý.")]
    public static object GetErrorReference(
        [Description("Lọc theo mã lỗi (bỏ trống = trả toàn bộ)")] string? code = null)
    {
        IEnumerable<(string Code, string Meaning, string AiAction)> rows = ErrorReference;
        if (!string.IsNullOrWhiteSpace(code))
            rows = rows.Where(r => r.Code.Equals(code.Trim(), StringComparison.OrdinalIgnoreCase));
        var list = rows.Select(r => new Dictionary<string, object?>
        {
            ["code"] = r.Code,
            ["meaning"] = r.Meaning,
            ["aiAction"] = r.AiAction,
        });
        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["codes"] = list,
            ["note"] = rows.Any() ? null : "Không có mã này — xem danh sách đầy đủ (bỏ trống tham số code).",
        };
    }

    // ============ Nội bộ ============

    private static async Task<object> BuildAndQueue(string[] paths, string? printer, Action<PrintConfig> configure, string tool)
    {
        AppServices.EnsureEngine();

        if (paths is null || paths.Length == 0)
            return Fail(new PrintError
            {
                Code = ErrorCodes.NoFilesSelected,
                Category = PrintErrorCategory.Config,
                Message = "Không có file nào được chỉ định.",
                Hint = "Truyền đầy đủ tham số paths.",
            });

        // Dựng job + validate file tồn tại
        var jobs = new List<PrintJob>();
        foreach (var p in paths)
        {
            // Guard ĐƯỜNG DẪN chạy TRƯỚC File.Exists: File.Exists("\\\\attacker\\share\\x.pdf")
            // đã bắn SMB/NTLM ra ngoài trước khi bất kỳ cổng nào kịp chặn.
            var pathBlock = AppServices.GuardConfig.ValidatePath(p ?? "");
            if (pathBlock is not null)
                return Fail(pathBlock);

            if (string.IsNullOrWhiteSpace(p) || !File.Exists(p))
                return Fail(new PrintError
                {
                    Code = ErrorCodes.FileNotFound,
                    Category = PrintErrorCategory.System,
                    Message = $"File không tồn tại: {p}",
                    Hint = "Kiểm tra lại đường dẫn file.",
                });

            var fmt = Path.GetExtension(p).TrimStart('.').ToUpperInvariant();
            var job = new PrintJob
            {
                FilePath = p,
                FileName = Path.GetFileName(p),
                Format = fmt,
                Source = JobSource.Mcp,
                Config = new PrintConfig { PrinterName = printer },
                PageCount = EstimatePageCount(fmt, p),
            };
            configure(job.Config);
            // Clamp bản in theo guard (chống AI in 999 bản)
            var maxCopies = AppServices.GuardConfig.MaxCopiesPerFile;
            if (job.Config.Copies > maxCopies)
                return Fail(new PrintError
                {
                    Code = ErrorCodes.MaxBatchExceeded,
                    Category = PrintErrorCategory.Config,
                    Message = $"Số bản in {job.Config.Copies} vượt giới hạn {maxCopies}.",
                    Hint = $"Giảm copies hoặc tăng PRINTONATOR_MAX_COPIES_PER_FILE.",
                });
            if (job.Config.Copies < 1) job.Config.Copies = 1;
            jobs.Add(job);
        }

        // Cổng tuần tự: kiểm tra + ghi vào queue là 1 khối nguyên tử — chống 2 request song song vượt quota
        await AdmitGate.WaitAsync();
        try
        {
            // Guard: allowlist + quota (cộng dồn pending) + approve
            var guard = AppServices.GuardInstance;
            var pendingPages = AppServices.Queue.CountPendingPages();
            var block = guard.Validate(printer, jobs, pendingPages);
            if (block is not null)
            {
                guard.Audit(tool, "blocked", new Dictionary<string, object?>(SafeArgs(jobs, printer))
                {
                    ["error"] = block.Code,
                });
                return Fail(block);
            }

            if (guard.Config.RequireApprove)
            {
                // LUỒNG DUYỆT: jobs vào AwaitingApproval chờ NGƯỜI duyệt. Nhưng UI và MCP server là
                // HAI tiến trình với hai PrintQueue riêng (UI không reference Mcp) → job trong queue
                // của tiến trình MCP này KHÔNG BAO GIỜ hiện trong màn duyệt của app. Trừ khi chính
                // tiến trình MCP host màn duyệt (chưa có), job sẽ kẹt vĩnh viễn mà AI vẫn nhận ok:true
                // → AI tưởng đã in xong. Trả lỗi RÕ thay vì nói dối.
                var unreachable = new PrintError
                {
                    Code = ErrorCodes.ApprovalRequired,
                    Category = PrintErrorCategory.Config,
                    Message = "Cấu hình đang BẮT BUỘC duyệt, nhưng job AI không hiện được trong app Printonator để duyệt "
                              + "(MCP server chạy ở tiến trình riêng, không chia hàng đợi với UI) — nên job sẽ không bao giờ được in.",
                    Hint = "Đặt PRINTONATOR_REQUIRE_APPROVE=false + PRINTONATOR_ALLOWED_PRINTERS=\"Tên máy in\" để cho phép AI tự in, "
                           + "hoặc in qua app Printonator.",
                };
                guard.Audit(tool, "blocked", new Dictionary<string, object?>(SafeArgs(jobs, printer))
                {
                    ["error"] = unreachable.Code,
                });
                return Fail(unreachable);
            }

            if (!guard.Config.IsStandaloneAutoPrintAllowed())
            {
                var vpn = new PrintError
                {
                    Code = ErrorCodes.PrinterNoPermission,
                    Category = PrintErrorCategory.Config,
                    Message = "Allowlist máy in đang rỗng + không duyệt = từ chối tự in (fail-closed).",
                    Hint = "Đặt PRINTONATOR_ALLOWED_PRINTERS (vd \"HP LaserJet Pro M404,MFP\") để cho phép AI tự in.",
                };
                guard.Audit(tool, "blocked", new Dictionary<string, object?>(SafeArgs(jobs, printer)) { ["error"] = vpn.Code });
                return Fail(vpn);
            }

            // TỰ CHỌN MÁY IN khi AI không chỉ rõ — nhưng CHỈ khi có allowlist (còn allowlist rỗng + không duyệt
            // thì để guard chặn đúng PRINTER_NO_PERMISSION ở trên — không che lỗi cấu hình fail-closed).
            if (string.IsNullOrWhiteSpace(printer) && AppServices.GuardConfig.AllowedPrinters.Length > 0)
            {
                var picked = PickBestPrinter(printerList() ?? [], null, false, false);
                if (picked is not null)
                    printer = picked.Name;
            }

            // Chuyển sang in thật
            foreach (var j in jobs) j.Config.PrinterName = string.IsNullOrWhiteSpace(printer) ? "mặc định" : printer;
            AppServices.Queue.Enqueue(jobs);

            var jobIds = jobs.Select(j => j.Id.ToString()).ToArray();
            var totalPages = jobs.Sum(PrintQueue.EstimatedPages);
            guard.Audit(tool, "ok", new Dictionary<string, object?>(SafeArgs(jobs, printer))
            {
                ["jobIds"] = jobIds,
                ["totalPages"] = totalPages,
            });

            return new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["jobIds"] = jobIds,
                ["estimatedPages"] = totalPages,
                ["printer"] = jobs[0].Config.PrinterName,
            };
        }
        finally
        {
            AdmitGate.Release();
        }
    }

    /// <summary>Lấy danh sách máy in cho auto-pick (best-effort) — lỗi đọc máy thì bỏ qua auto-pick.</summary>
    private static IReadOnlyList<PrinterInfo>? printerList()
    {
        try
        {
            var r = new PrinterService().ListPrinters();
            return r.IsSuccess ? r.Value : null;
        }
        catch { return null; }
    }

    private static Dictionary<string, object?> SafeArgs(IReadOnlyList<PrintJob> jobs, string? printer) => new()
    {
        ["fileCount"] = jobs.Count,
        ["printer"] = printer,
    };

    private static int EstimatePageCount(string format, string path) => format switch
    {
        "PDF" => PdfPageCountProbe.TryCount(path),
        _ when ImageFormats.Contains(format) => 1,
        _ => 0, // chưa biết → guard dùng ngân sách bảo thủ
    };

    private static PrintColorMode ParseColorMode(string? s)
        => Enum.TryParse<PrintColorMode>(s, ignoreCase: true, out var m) ? m : PrintColorMode.AsPrinter;

    private static PrintScaleMode ParseScaleMode(string? s)
        => Enum.TryParse<PrintScaleMode>(s, ignoreCase: true, out var m) ? m : PrintScaleMode.AsDocument;

    private static PageParityFilter ParseParity(string? s)
        => Enum.TryParse<PageParityFilter>(s, ignoreCase: true, out var m) ? m : PageParityFilter.All;

    private static PrintQuality ParseQuality(string? s)
        => Enum.TryParse<PrintQuality>(s, ignoreCase: true, out var m) ? m : PrintQuality.AsPrinter;

    private static PrintJob? FindJob(string jobId)
        => Guid.TryParse(jobId, out var id)
            ? AppServices.Queue.Jobs.FirstOrDefault(j => j.Id == id)
            : null;

    private static PrintError JobNotFound(string jobId) => new()
    {
        Code = ErrorCodes.JobNotFound,
        Category = PrintErrorCategory.Config,
        Message = $"Không tìm thấy job {jobId}.",
        Hint = "Dùng list_jobs để lấy job_id đúng.",
    };

    private static PrintError JobNotApprovable(PrintJob job) => new()
    {
        Code = ErrorCodes.JobNotApprovable,
        Category = PrintErrorCategory.Config,
        Message = $"Job {job.Id} không ở trạng thái chờ duyệt (hiện: {job.State}).",
        Hint = "Chỉ job nguồn AI (Mcp) đang awaitingapproval mới từ chối được; job đã duyệt thì dùng cancel_job.",
    };

    private static object JobDto(PrintJob j) => new Dictionary<string, object?>
    {
        ["id"] = j.Id.ToString(),
        ["fileName"] = j.FileName,
        ["format"] = j.Format,
        ["state"] = j.State.ToString(),
        ["source"] = j.Source.ToString(),
        ["pages"] = j.PageCount,
        ["copies"] = j.Config.Copies,
        ["duplex"] = j.Config.Duplex,
        ["paper"] = j.Config.PaperSize,
        ["printer"] = j.Config.PrinterName,
        ["error"] = j.Error is null ? null : new Dictionary<string, object?>
        {
            ["code"] = j.Error.Code,
            ["category"] = j.Error.Category.ToString(),
            ["message"] = j.Error.Message,
            ["hint"] = j.Error.Hint,
            ["suggestedAction"] = SuggestedAction(j.Error.Code),
        },
    };

    private static object PresetDto(Preset p) => new Dictionary<string, object?>
    {
        ["name"] = p.Name,
        ["copies"] = p.Copies,
        ["duplex"] = p.Duplex,
        ["duplexMode"] = p.DuplexMode.ToString(),
        ["paper"] = p.PaperSize,
        ["colorMode"] = p.ColorMode.ToString(),
        ["color"] = p.ColorMode == PrintColorMode.Color,
        ["printer"] = p.PrinterName,
        ["paperSource"] = p.PaperSource,
        ["scaleMode"] = p.ScaleMode.ToString(),
        ["scalePercent"] = p.ScalePercent,
        ["pagesPerSheet"] = p.PagesPerSheet,
        ["booklet"] = p.Booklet,
        ["collation"] = p.Collation.ToString(),
        ["parity"] = p.Parity.ToString(),
        ["quality"] = p.Quality.ToString(),
    };

    private static object Fail(PrintError e) => new Dictionary<string, object?>
    {
        ["ok"] = false,
        ["error"] = new Dictionary<string, object?>
        {
            ["code"] = e.Code,
            ["category"] = e.Category.ToString(),
            ["message"] = e.Message,
            ["hint"] = e.Hint,
        },
    };

    /// <summary>Một máy in → payload MCP. `paper` đi qua SupportedFromPrinter để CHỈ quảng cáo khổ
    /// print_files đặt được — quảng cáo tên riêng của driver là hứa điều app không làm được.
    /// internal để test khoá đúng dòng này (regression: revert về p.SupportedPaperSizes sẽ đỏ).
    ///
    /// `duplex`/`color` giữ kiểu bool cho client cũ (bỏ đi là vỡ schema đang chạy). Chúng gộp
    /// "driver báo KHÔNG" với "chưa đọc được" thành false — nên thêm `duplexSupport`/`colorSupport`
    /// dạng chuỗi ("supported"/"notSupported"/"unknown") để AI phân biệt được. Giữ cả hai tới khi
    /// có quyết định bỏ trường bool.</summary>
    internal static Dictionary<string, object?> PrinterDto(PrinterInfo p) => new()
    {
        ["name"] = p.Name,
        ["available"] = p.IsAvailable,
        ["virtual"] = p.IsVirtual,
        ["status"] = p.StatusDetail,
        ["paper"] = PaperCatalog.SupportedFromPrinter(p.SupportedPaperSizes),
        ["duplex"] = p.SupportsDuplex,
        ["color"] = p.SupportsColor,
        ["duplexSupport"] = CapabilityText(p.DuplexSupport),
        ["colorSupport"] = CapabilityText(p.ColorSupport),
        ["trays"] = p.TrayInfo,
    };

    /// <summary>Tên trạng thái khả năng cho payload — camelCase để JSON ổn định, không phụ thuộc
    /// tên enum C# (đổi enum không làm vỡ client).</summary>
    internal static string CapabilityText(CapabilitySupport s) => s switch
    {
        CapabilitySupport.Supported => "supported",
        CapabilitySupport.NotSupported => "notSupported",
        _ => "unknown",
    };

    /// <summary>Lỗi khổ giấy dùng chung cho print_files và pick_printer — một luật, một thông điệp.</summary>
    private static PrintError InvalidPaper(string paperName) => new()
    {
        Code = ErrorCodes.InvalidPaperSize,
        Category = PrintErrorCategory.Config,
        Message = $"Khổ giấy \"{paperName}\" không có trong danh mục.",
        Hint = $"Dùng một trong: {string.Join(", ", PaperCatalog.AllNames)}, "
               + $"hoặc \"{PaperCatalog.AsDocument}\" (theo khổ trong tài liệu); "
               + "để trống = theo khổ máy in đang đặt.",
    };

    private static PrintError Err(Exception ex, string message) => new()
    {
        Code = ErrorCodes.SpoolerFailed,
        Category = PrintErrorCategory.App,
        Message = message,
        Hint = "Xem thông báo lỗi chi tiết trong terminal.",
        Detail = ex.Message, // chỉ log/local; không đưa vào response AI
    };

    /// <summary>
    /// Bảng tra cứu mã lỗi cho AI — single source of truth cho get_error_reference + suggestedAction của job_status.
    /// Giữ đồng bộ với mọi hằng số trong ErrorCodes (test reflection chống lệch).
    /// </summary>
    private static readonly (string Code, string Meaning, string AiAction)[] ErrorReference =
    [
        (ErrorCodes.PrinterNotFound, "Không tìm thấy máy in.",
            "Chạy list_printers để lấy đúng tên máy, thử lại với tên chính xác."),
        (ErrorCodes.PrinterOffline, "Máy in đang offline / không phản hồi.",
            "Chạy list_printers xem máy nào available:true; gọi pick_printer chọn máy khác rồi in lại."),
        (ErrorCodes.PrinterNoPermission, "Máy không nằm trong allowlist (hoặc allowlist rỗng + không duyệt = cấm tự in).",
            "Gọi get_guard_config xem allowedPrinters; chọn máy trong danh sách, hoặc báo người dùng thêm máy vào PRINTONATOR_ALLOWED_PRINTERS."),
        (ErrorCodes.SpoolerBusy, "Spooler / job đang bận — không hủy hoặc thao tác được ngay.",
            "Chờ vài giây rồi gọi job_status lại; nếu cần hủy thì đợi job về Done/Error."),
        (ErrorCodes.SpoolerFailed, "Lỗi không xác định khi gửi in.",
            "Báo người dùng xem log; thử pick_printer chọn máy khác và in lại 1 file nhỏ để kiểm tra."),
        (ErrorCodes.FileNotFound, "File không tồn tại ở đường dẫn.",
            "Kiểm tra lại đường dẫn file; báo người dùng xác nhận file còn ở đúng chỗ."),
        (ErrorCodes.FileLocked, "File đang bị khóa (đang mở bởi app khác).",
            "Yêu cầu người dùng đóng app đang giữ file rồi in lại."),
        (ErrorCodes.FileCorrupted, "File hỏng / không đọc được.",
            "Báo người dùng mở file kiểm tra; thử file khác."),
        (ErrorCodes.UnsupportedFormat, "Định dạng không có engine in.",
            "Báo người dùng chuyển file sang PDF rồi in lại."),
        (ErrorCodes.InvalidPageRange, "Page range sai cú pháp.",
            "Xem job_status để biết số trang của file; gọi print_files với range đúng (All, 2,5, 3-4, S2:1-3)."),
        (ErrorCodes.InvalidPaperSize, "Tên khổ giấy không có trong danh mục.",
            "Gọi print_files lại với một trong các tên khổ hợp lệ (A4, A3, A5, Letter, Legal...) hoặc bỏ trống tham số paper."),
        (ErrorCodes.SectionNotFound, "File không có section được chỉ định.",
            "Hỏi người dùng số section đúng hoặc dùng page range All."),
        (ErrorCodes.UnsupportedOption, "Engine xử lý file này không áp được option đã yêu cầu (vd chỉ in trang lẻ/chẵn), nên job bị từ chối thay vì in sai.",
            "Bỏ option lọc lẻ/chẵn (parity=All) hoặc đổi sang page range cụ thể (vd \"1,3,5\") — range tường minh in được trên engine không lọc được."),
        (ErrorCodes.NoFilesSelected, "Không có file nào được truyền.",
            "Gọi print_files với tham số paths không rỗng."),
        (ErrorCodes.MaxBatchExceeded, "Vượt giới hạn trang / file / bản in.",
            "Chia nhỏ lô (giảm số file/trang/bản), hoặc báo người dùng tăng PRINTONATOR_MAX_* nếu cần."),
        (ErrorCodes.ApprovalRequired, "Cấu hình yêu cầu duyệt — AI chưa được tự in.",
            "Báo người dùng mở app Printonator và bấm Duyệt tất cả (AI không tự duyệt được). Muốn AI tự in: báo người dùng đặt PRINTONATOR_REQUIRE_APPROVE=false + PRINTONATOR_ALLOWED_PRINTERS."),
        (ErrorCodes.JobNotFound, "job_id không tồn tại.",
            "Chạy list_jobs để lấy job_id đúng rồi thử lại."),
        (ErrorCodes.JobNotApprovable, "Job không ở trạng thái chờ duyệt (đã in/xong/lỗi, hoặc không phải nguồn AI).",
            "Gọi job_status để xem state hiện tại; nếu đã Done/Error thì không cần duyệt nữa."),
        (ErrorCodes.PresetNotFound, "Preset chưa tồn tại.",
            "Chạy get_presets để xem tên đúng, dùng print_with_preset với tên đó."),
        (ErrorCodes.InvalidPreset, "Tên preset không hợp lệ (vd trống).",
            "Gọi save_preset với tên không rỗng."),
        (ErrorCodes.EngineNotFound, "Không có engine in cho định dạng.",
            "Chuyển file sang PDF rồi in lại."),
        (ErrorCodes.EngineFailed, "Engine in gặp lỗi không xác định (vd không gộp được file).",
            "Thử lại với ít file hơn hoặc in từng file riêng; báo người dùng xem log nếu lặp lại."),
        (ErrorCodes.EngineTimeout, "Engine in không phản hồi trong hạn (KHÔNG tự thử lại — có thể đã in một phần).",
            "KHÔNG gọi lại print_files ngay: báo người dùng kiểm tra hàng đợi máy in xem job đã in chưa rồi mới quyết định in lại."),
        (ErrorCodes.OfficeAppBusy, "Word/Excel/PowerPoint đang bận.",
            "Chờ app đóng rồi thử lại."),
        (ErrorCodes.Unauthorized, "Thiếu quyền hệ thống.",
            "Báo người dùng chạy với quyền đúng."),
        (ErrorCodes.DiskFull, "Đĩa đầy.",
            "Báo người dùng dọn đĩa rồi thử lại."),
        (ErrorCodes.BuildUntrusted, "Bản build không đáng tin.",
            "Báo người dùng build lại từ source hoặc dùng installer chính thức."),
    ];

    /// <summary>Hành động AI nên làm khi gặp mã lỗi (map từ ErrorReference) — job_status trả kèm.</summary>
    private static string? SuggestedAction(string? code)
        => code is null ? null : ErrorReference.FirstOrDefault(r => r.Code == code).AiAction;
}