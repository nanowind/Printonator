using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Printonator.Core;
using Printonator.Core.Models;
using Printonator.Core.Printing;

namespace Printonator.Spool.Printing;

/// <summary>
/// Engine in file Office bằng CHÍNH APP GỐC của máy user (như Print Conductor làm):
/// Word/Excel/PowerPoint qua COM automation (PrintOut) — giữ đúng page setup, section,
/// printer-specific của file; không ép convert PDF. Chạy trên STA thread + timeout
/// (COM mất phản hồi khi app bận → không kẹt hàng đợi). Không nuốt lỗi.
/// Chỉ nhận format có app gốc (CanHandle); không có app → shell fallback (SpoolPrintEngine).
/// </summary>
public sealed class OfficeComPrintEngine : IPrintEngine
{
    private const int TimeoutSeconds = 60;
    private const string PrinterUnsetMarker = "[PRINTER_UNSET]";
    private static readonly string[] OfficeFormats = FileFormatRegistry.OfficeFormats;

    /// <summary>Kiểm tra app gốc — tách ra để test (máy CI không có Office).</summary>
    private readonly Func<string, OfficeAppKind> _appDetector;

    public OfficeComPrintEngine(Func<string, OfficeAppKind>? appDetector = null)
        => _appDetector = appDetector ?? InstalledApps.AppForFormat;

    public bool CanHandle(string format)
    {
        var f = format.ToUpperInvariant();
        return OfficeFormats.Contains(f) && _appDetector(f) != OfficeAppKind.None;
    }

    public Task<Result<bool>> PrintAsync(PrintJob job, CancellationToken ct)
    {
        // PrinterName rỗng/null = "máy in mặc định Windows" (sentinel cũng có dạng này khi combo toolbar
        // ở item "Theo máy thanh công cụ" — PrintJob.Config.PrinterName bị đặt null). PHẢI resolve ở đây
        // thay vì báo lỗi: GdiPrintEngine đã làm vậy (resolve sentinel TRƯỚC khi kiểm rỗng), nên nếu chỗ này
        // báo lỗi thì lô PDF in được mà file Excel/Word lại chết PRINTER_NOT_FOUND dù cùng một lô.
        if (string.IsNullOrWhiteSpace(job.Config.PrinterName))
            job.Config.PrinterName = DefaultPrinter.Resolve(null) ?? "mặc định";

        // COM Office bắt buộc chạy trên STA thread — chạy nền + timeout để không kẹt hàng đợi.
        // spawnedOfficePids: theo dõi PID của instance Office MÀ ENGINE TỰ TẠO (không phải của user
        // đang mở). Nếu in bị timeout/abandon STA mà PrintOut chưa trả → app.Quit không kịp chạy,
        // instance đó thành mồ côi (24 WINWORD/12 EXCEL đã thấy). Track PID để await-side kill ĐÚNG
        // process do engine tạo khi bị bỏ rơi — không đụng Office thật của user.
        var spawnedOfficePids = new List<int>();
        var tcs = new TaskCompletionSource<Result<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                var r = PrintOnSta(job, spawnedOfficePids);
                // Office không set ActivePrinter được máy đã chọn (máy WSD/shared/offline — Office hạn chế)
                // nhưng SHELL printto vẫn in được → FALLBACK shell (đã xác minh in ra giấy LBP242/243 thật).
                if (!r.IsSuccess && r.Error?.Detail?.Contains(PrinterUnsetMarker, StringComparison.Ordinal) == true)
                {
                    OfficeLog($"Office không đặt được máy in → fallback SpoolPrintEngine (shell printto): {job.FileName}");
                    r = new SpoolPrintEngine().PrintAsync(job, ct).GetAwaiter().GetResult();
                }
                tcs.TrySetResult(r);
            }
            catch (OperationCanceledException)
            {
                // CANCEL (per-job token) → KHÔNG fallback shell, KHÔNG trả Fail(EngineTimeout): báo hủy qua
                // tcs để WaitWithTimeoutAsync (đang await) nhận OCE → dọn PID Office + rethrow → Cancelled.
                // Worker là Thread trần — KHÔNG được throw; ở đây (sẽ vỡ process). TrySetCanceled là kênh an toàn.
                tcs.TrySetCanceled(ct);
            }
            catch (Exception ex)
            {
                try
                {
                    // Debug log exception gốc (chỉ local, không đưa lên AI)
                    System.IO.File.AppendAllText(
                        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "printonator-office.log"),
                        $"{DateTimeOffset.Now:O} {job.FileName}: {ex}\n");
                }
                catch { }
                tcs.TrySetResult(Result<bool>.Fail(new PrintError
                {
                    Code = ErrorCodes.OfficeAppBusy,
                    Category = PrintErrorCategory.App,
                    Message = $"App gốc lỗi khi in {job.FileName}.",
                    Hint = "Kiểm tra app đã đóng hết cửa sổ chờ vô hạn; thử in lại hoặc chọn máy khác.",
                    Detail = ex.ToString(),
                }));
            }
        })
        {
            IsBackground = true,
            Name = "OfficeComPrint",
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();

        return WaitWithTimeoutAsync(tcs.Task, job, ct, spawnedOfficePids, worker);
    }

    private static async Task<Result<bool>> WaitWithTimeoutAsync(
        Task<Result<bool>> work, PrintJob job, CancellationToken ct,
        IReadOnlyCollection<int> spawnedOfficePids, Thread worker)
    {
        try
        {
            return await work.WaitAsync(TimeSpan.FromSeconds(TimeoutSeconds), ct);
        }
        catch (TimeoutException)
        {
            // Không giết được STA thread đang mượn Office — TRẢ LỖI RÕ + DỌN instance mồ côi:
            // vì PrintOut chưa trả nên app.Quit trong finally không chạy, instance Word/Excel
            // (mà CHÍNH engine này tạo) sẽ treo vô hình. Kill ĐÚNG PID engine đã spawn — tuyệt
            // đối không đụng Office người dùng đang mở (PID không nằm trong danh sách này).
            KillSpawnedOffice(spawnedOfficePids);
            // Kill office process làm PrintOut ném exception trên STA thread → finally của
            // PrintWithWord/Excel/PowerPoint chạy → devModeLease.Dispose khôi phục DEVMODE,
            // doc.Close + app.Quit + FinalReleaseComObject dọn COM. Join ngắn chờ thread thoát;
            // nếu vẫn kẹt (thread background) thì app đóng sẽ dọn nó.
            try { worker.Join(TimeSpan.FromSeconds(3)); } catch { }
            // STA bị bỏ rơi → using var devModeLease trong PrintWithWord/Excel/PowerPoint KHÔNG bao giờ
            // chạy Dispose, DEVMODE của máy in kẹt ở giá trị đã ghi (duplex/màu/khổ/chiều — máy in hỏng
            // cho MỌI app sau đó). RestoreActive là hook khôi phục duy nhất.
            // ponytail: chỉ restore được lease CÒN SỐNG trong tiến trình này — nếu app bị kill cứng giữa
            // chừng thì DEVMODE vẫn kẹt (không có bước đối soát lúc khởi động); nâng cấp: lưu giá trị
            // gốc xuống đĩa + đối soát/khôi phục khi app start.
            // CHỈ máy in của job NÀY: trước đây có overload RestoreActive() không tham số dọn MỌI lease —
            // đã bỏ; giờ chỉ restore theo tên máy in. Dọn tất cả thì job khác đang in trên
            // máy in khác dưới lease riêng sẽ bị revert khổ giấy/màu/duplex GIỮA PrintOut (in sai giấy).
            RestoreLeaseFor(job);
            return Result<bool>.Fail(new PrintError
            {
                Code = ErrorCodes.EngineTimeout,
                Category = PrintErrorCategory.System,
                Message = $"Hết thời gian chờ {job.FileName} in qua app gốc ({TimeoutSeconds}s). Đã dọn phiên in đang treo.",
                Hint = "Kiểm tra hàng đợi máy in trước — job có thể đã in một phần rồi (in lại sẽ trùng). Nếu app văn phòng bị kẹt dialog, đóng rồi thử lại.",
            });
        }
        catch (OperationCanceledException)
        {
            // CANCEL (user bấm Cancel / per-job token) → dọn PID Office engine tự spawn, RETHROW để
            // OCE lan tới PrintQueue.DrainLoopAsync → job chuyển Cancelled (KHÔNG Error, KHÔNG retry).
            // Timeout THẬT (TimeoutException ở trên) vẫn trả Fail(EngineTimeout) như cũ.
            KillSpawnedOffice(spawnedOfficePids);
            // Cùng lý do nhánh timeout: Dispose trên STA bị bỏ rơi — và CHỈ máy in của job NÀY,
            // restore nhầm lease của job khác đang in giữa PrintOut là hỏng job đó.
            RestoreLeaseFor(job);
            try { worker.Join(TimeSpan.FromSeconds(3)); } catch { }
            throw;
        }
    }

    /// <summary>Khôi phục DEVMODE của ĐÚNG máy in job này đã dùng khi STA thread bị bỏ rơi (timeout/cancel).
    /// TUYỆT ĐỐI không dọn mọi lease: trước đây có overload RestoreActive() không tham số dọn MỌI lease
    /// trong tiến trình — đã bỏ; giờ chỉ restore theo tên máy in. Dọn tất cả thì job khác
    /// đang PrintOut trên máy in khác sẽ bị revert khổ giấy/màu/duplex giữa chừng (in sai giấy).
    /// Khoá = chính tên ApplyDevMode đã dùng; không xác định được tên thì không có lease nào của job này
    /// để dọn (và null nghĩa là dọn tất cả) → bỏ qua.</summary>
    private static void RestoreLeaseFor(PrintJob job)
    {
        var leasePrinter = ResolvePrinterNameForDevMode(DefaultPrinter.Resolve(job.Config.PrinterName));
        if (leasePrinter is not null)
        {
            PrinterDialogs.RestoreActive(leasePrinter);
            RestoreDefaultPrinterFor(leasePrinter);
        }
    }

    /// <summary>
    /// Máy in mặc định Windows đã bị đổi cho từng máy in (Excel cần default = máy in job để PrintOut
    /// theo range trên driver WSD/mạng). Khoá = tên máy in job, giá trị = default TRƯỚC khi đổi.
    /// Sống ở FIELD chứ không phải biến local để nhánh timeout/cancel khôi phục được — đường đó
    /// bỏ rơi STA thread, `finally` không bao giờ chạy.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?>
        PendingDefaultRestore = new(StringComparer.OrdinalIgnoreCase);

    private static void RememberDefaultPrinter(string printer, string? previous)
    {
        // Default cũ null = không đọc được → vẫn ghi nhận để biết "đang nợ" và không ghi đè giá trị
        // hợp lệ đã lưu từ lần đổi trước (job chạy tuần tự nên hiếm, nhưng rẻ).
        PendingDefaultRestore.TryAdd(printer, previous);
    }

    private static void ForgetDefaultPrinter(string printer) => PendingDefaultRestore.TryRemove(printer, out _);

    private static void RestoreDefaultPrinterFor(string printer)
    {
        if (!PendingDefaultRestore.TryRemove(printer, out var previous)) return;
        if (previous is not null) SetWindowsDefaultPrinter(previous);
    }

    /// <summary>Dọn PID Office do engine tự spawn khi timeout/cancel — không đụng Office người dùng đang mở
    /// (PID không nằm trong danh sách spawnedOfficePids). Gọi TRƯỚC khi trả lỗi / rethrow.</summary>
    private static void KillSpawnedOffice(IReadOnlyCollection<int> spawnedOfficePids)
    {
        foreach (var pid in spawnedOfficePids)
        {
            try
            {
                var p = System.Diagnostics.Process.GetProcessById(pid);
                p.Kill(entireProcessTree: true);
                p.WaitForExit(5000);
            }
            catch { }
        }
    }

    private static Result<bool> PrintOnSta(PrintJob job, ICollection<int> spawnedOfficePids)
    {
        var kind = InstalledApps.AppForFormat(job.Format);
        if (kind == OfficeAppKind.None)
            return Result<bool>.Fail(new PrintError
            {
                Code = ErrorCodes.EngineNotFound,
                Category = PrintErrorCategory.App,
                Message = "Không tìm thấy app gốc để in file này.",
                Hint = "Cài MS Office hoặc dùng fallback shell.",
            });

        var pn = job.Config.PrinterName!; // đã guard non-empty ở trên
        var printer = DefaultPrinter.Resolve(pn);

        OfficeLog($"PrintOnSta kind={kind} jobPrinter='{job.Config.PrinterName}' resolved={(printer ?? "NULL(->mặc định OS)")} file={job.FileName}");

        return kind switch
        {
            OfficeAppKind.Word => PrintWithWord(job, printer, spawnedOfficePids),
            OfficeAppKind.Excel => PrintWithExcel(job, printer, spawnedOfficePids),
            OfficeAppKind.PowerPoint => PrintWithPowerPoint(job, printer, spawnedOfficePids),
            _ => Result<bool>.Fail(new PrintError
            {
                Code = ErrorCodes.EngineNotFound,
                Category = PrintErrorCategory.App,
                Message = "Định dạng không hỗ trợ app gốc.",
                Hint = "Dùng fallback shell.",
            }),
        };
    }

    /// <summary>
    /// Snapshot PID hiện có của process tên cho trước (vd WINWORD) TRƯỚC khi engine mở COM,
    /// và sau khi mở, trả về PID mới do chính engine tạo (không nằm trong snapshot trước) —
    /// để timeout có thể kill ĐÚNG process mình tạo, không đụng cái user đang mở sẵn.
    /// Snapshot này phải lấy NGAY TRƯỚC CreateApp, và detect ngay SAU CreateApp.
    /// </summary>
    private static HashSet<int> SnapshotOfficePids(string processName)
    {
        try
        {
            return new HashSet<int>(System.Diagnostics.Process.GetProcessesByName(processName).Select(p => p.Id));
        }
        catch { return new HashSet<int>(); }
    }

    /// <summary>Trả về PID process tên cho trước KHÔNG nằm trong snapshot (== engine vừa tạo), hoặc null.</summary>
    private static int? NewOfficePid(string processName, HashSet<int> before)
    {
        try
        {
            foreach (var p in System.Diagnostics.Process.GetProcessesByName(processName))
                if (!before.Contains(p.Id)) return p.Id;
        }
        catch { }
        return null;
    }

    // ============ Word ============
    private static Result<bool> PrintWithWord(PrintJob job, string? printer, ICollection<int> spawnedOfficePids)
    {
        var before = SnapshotOfficePids("WINWORD");
        var app = CreateApp("Word.Application");
        Try(() => { if (NewOfficePid("WINWORD", before) is { } pid) spawnedOfficePids.Add(pid); });
        app.Visible = false;
        app.DisplayAlerts = 0; // wdAlertsNone
        dynamic? doc = null;
        try
        {
            // Máy PDF ảo → ExportAsFixedFormat (không cần ActivePrinter). Máy vật lý → kiểm tra ActivePrinter
            // SAU khi mở doc (cần doc để cắt PDF fallback). KHÔNG in lén sang máy default (thường là PDF).
            var (printToFile, outputPath) = PdfOutputArgs(job);

            // MỘT lease DEVMODE cho cả 4 option driver (hướng lật cạnh, màu, khổ giấy, chiều giấy) — Word
            // COM không có tham số cho chúng. Phải đặt TRƯỚC khi Office gán ActivePrinter (bên dưới):
            // Office dựng ngữ cảnh in theo driver ngay lúc đó. Lease khôi phục DEVMODE cũ khi thoát scope
            // try — tức SAU khi PrintOut xong. Máy in ảo (printToFile) export PDF, KHÔNG được đụng DEVMODE.
            var devModePrinter = printToFile ? null : ResolvePrinterNameForDevMode(printer);
            var leaseRes = devModePrinter is null ? null : PrinterDialogs.ApplyDevMode(devModePrinter, job.Config);
            if (leaseRes is { IsSuccess: false })
            {
                // Nhánh Fail DUY NHẤT trước SetPrinter mà trước đây không để lại dấu vết — job rớt xuống
                // shell trong ~1s, log trống, không phân biệt được với lỗi khác (bug 2026-10-21).
                OfficeLog($"ApplyDevMode lỗi → bỏ Word COM, rớt shell: {job.FileName} — {leaseRes.Error!.Code} {leaseRes.Error.Message}");
                return Result<bool>.Fail(leaseRes.Error!);
            }
            using var devModeLease = leaseRes?.Value;   // dispose SAU PrintOut (thoát scope try)

            // KHÔNG mở Visible:false — Word.PrintOut cần "document window active" (0x800A11FD)
            doc = app.Documents.Open(job.FilePath, ReadOnly: true, AddToRecentFiles: false);
            doc.Activate();

            // Số trang NGƯỜI DÙNG thấy — đếm trên tài liệu gốc, trước mọi thay đổi. Chỉ dùng để ghi log
            // đối chiếu; con số dùng để validate page range là số SAU khi đổi khổ (bên dưới), vì đó mới
            // là tài liệu PrintOut thật sự in.
            var pagesAsUserSees = 0;
            Try(() => pagesAsUserSees = (int)doc.ComputeStatistics(2));

            // Range cụ thể mà đếm trang hỏng (PageCount vẫn 0) → DỪNG. Không được để WordPrintArgs
            // coi là "in cả file" — user đã chỉ định trang, in hết là in thừa (và hết giấy).
            if (pagesAsUserSees <= 0 && PrintJob.ParsePageRange(job.Config.PageRange) is { IsSuccess: true, Value.Length: > 0 })
            {
                OfficeLog($"Word không đếm được số trang '{job.FileName}' nhưng có page range '{job.Config.PageRange}' → dừng");
                return Result<bool>.Fail(new PrintError
                {
                    Code = ErrorCodes.InvalidPageRange,
                    Category = PrintErrorCategory.Config,
                    Message = $"Không đếm được số trang của \"{job.FileName}\" để áp phạm vi \"{job.Config.PageRange}\".",
                    Hint = "Mở file bằng Word xem có hỏng/bị bảo vệ không, hoặc để trống ô trang in (in tất cả).",
                });
            }

            // Page setup: khổ giấy + chiều giấy theo cấu hình (giữ chiều từng section nếu file trộn chiều).
            if (ApplyWordPaper(doc, job.Config.PaperSize, job.Config.Orientation))
                OfficeLog($"Word trộn chiều → giữ chiều từng section (không ép {job.Config.Orientation}): {job.FileName}");

            // Đếm LẠI sau khi đổi khổ: Word phân trang lại (A4 → A5 nhiều trang hơn, A4 → A3 ít hơn),
            // và PrintOut chạy trên tài liệu ĐÃ đổi. Con số này là cận thật của page range — nhờ vậy
            // ResolvePrintPages tự từ chối "1-9" khi tài liệu chỉ còn 7 trang, thay vì gửi Word một
            // danh sách trang vượt quá (Word báo lỗi mờ hoặc in thiếu trong im lặng).
            Try(() => { var n = (int)doc.ComputeStatistics(2); if (n > 0) job.PageCount = n; });
            if (job.PageCount > 0 && pagesAsUserSees > 0 && job.PageCount != pagesAsUserSees)
                OfficeLog($"Word phân trang lại sau đổi khổ '{job.FileName}': user thấy {pagesAsUserSees} trang → in theo {job.PageCount} trang");

            var wa = WordPrintArgs(job);
            if (!wa.IsSuccess) return Result<bool>.Fail(wa.Error!);
            var (all, pages) = wa.Value;
            var copies = Math.Max(job.Config.Copies, 1);

            if (!printToFile && !SetPrinter(app, printer))
            {
                // Word không set ActivePrinter (máy WSD/shared...) → FALLBACK shell. Shell chỉ in ĐƯỢC CẢ
                // FILE (không áp page range). → Có range: báo lỗi rõ; không range: marker → shell in file gốc.
                var hasRange = PrintJob.ParsePageRange(job.Config.PageRange) is { IsSuccess: true, Value.Length: > 0 };
                if (hasRange)
                    return Result<bool>.Fail(new PrintError
                    {
                        Code = ErrorCodes.PrinterNotFound,
                        Category = PrintErrorCategory.Printer,
                        Message = $"Không áp được page range \"{job.Config.PageRange}\" khi in qua shell (Word không đặt được máy in \"{printer}\" trên máy này).",
                        Hint = "Bỏ page range để in toàn bộ, hoặc chọn máy in khác mà Word đặt ActivePrinter được.",
                    });
                return Result<bool>.Fail(new PrintError
                {
                    Code = ErrorCodes.PrinterNotFound,
                    Category = PrintErrorCategory.Printer,
                    Message = $"Word không đặt được máy in \"{printer}\".",
                    Hint = "Kiểm tra máy in còn hoạt động/đang kết nối, hoặc chọn máy in khác.",
                    Detail = PrinterUnsetMarker,
                });
            }
            // Máy in ảo (PDF/XPS) → export PDF TRỰC TIẾP bằng Word (không qua driver PDF — hết lỗi
            // "báo xong không ra file" vì ActivePrinter của PDF printer bị Word/Excel từ chối set).
            if (printToFile)
            {
                // ExportAsFixedFormat chỉ xuất được MỘT khoảng LIÊN TIẾP → không lọc được lẻ/chẵn.
                // Không được export cả tài liệu trong im lặng (user chọn "chỉ trang lẻ" mà nhận đủ file).
                if (job.Config.Parity != PageParityFilter.All)
                    return Result<bool>.Fail(UnsupportedParity(job, "xuất PDF qua Word"));
                // Word.ExportAsFixedFormat KHÔNG có Range/From/To → page range tường minh cũng bị xuất
                // CẢ tài liệu. Chặn như parity thay vì xuất sai trong im lặng.
                if (HasExplicitRange(job))
                    return Result<bool>.Fail(UnsupportedPageRange(job, "xuất PDF qua Word"));
                doc.ExportAsFixedFormat(OutputFileName: outputPath, ExportFormat: 17 /* wdExportFormatPDF */);
                return Result<bool>.Ok(true);
            }
            // Collate: Office chỉ có cờ gom boolean — AsPrinter/ByDocuments cùng sang true (gom từng bộ),
            // ByPages → false. GDI xử lý đủ 3 mode. ManualDuplexPrint đã XOÁ: đó là in 2 mặt thủ công 2 lượt
            // của Word (dành cho máy KHÔNG có bộ 2 mặt) — gặp driver có duplex làm chỉ trang đầu ra giấy.
            var collate = job.Config.Collation != PrintCollation.ByPages;
            if (all)
                doc.PrintOut(Background: false, Range: 0 /* wdPrintAllDocument */,
                    Copies: copies, Collate: collate);
            else
                // wdPrintRangeOfPages (4) + Pages string — chỉ dùng bool/int/string
                // (object/Missing/positional 19 làm COM binder crash "argument 0")
                doc.PrintOut(Background: false, Range: 4 /* wdPrintRangeOfPages */, Pages: pages,
                    Copies: copies, Collate: collate);
            return Result<bool>.Ok(true);
        }
        finally
        {
            Try(() => doc?.Close(SaveChanges: 0));
            Try(() => app.Quit());
            Try(() => Marshal.FinalReleaseComObject(app));
        }
    }

    /// <summary>
    /// Chuẩn bị tham số in Word: all=true → in toàn bộ; else Pages string
    /// (ResolvePrintPages chạy với PageCount THẬT của Word đã set trước đó + áp bộ lọc lẻ/chẵn).
    /// Lỗi page range / lọc xong rỗng → Fail. KHÔNG được trả (true, "") khi lỗi: đó là in cả file trong im lặng.
    /// </summary>
    internal static Result<(bool All, string Pages)> WordPrintArgs(PrintJob job)
    {
        var r = job.ResolvePrintPages();
        if (!r.IsSuccess) return Result<(bool, string)>.Fail(r.Error!);
        var pages = r.Value!;
        // "Cả tài liệu" → để Word tự in hết (Range: 0). Hai lý do:
        // 1) PageCount <= 0 (ComputeStatistics lỗi/bị nuốt) → ResolvePrintPages trả [1] → in đúng TRANG 1
        //    của tài liệu 10 trang, job vẫn Done. Range 0 in đúng cả file.
        // 2) Danh sách = 1..PageCount (300 trang) thành chuỗi ~1300 ký tự — Word chỉ nhận 255 ký tự.
        if (job.PageCount <= 0) return Result<(bool, string)>.Ok((true, string.Empty));
        if (pages.Length == job.PageCount && pages[0] == 1 && pages[^1] == job.PageCount)
            return Result<(bool, string)>.Ok((true, string.Empty));
        // Range cụ thể mà vẫn KHÔNG biết số trang → không thể biết đó là "in cả file" hay "1-3";
        // in hết là in sai im lặng. Đây là chốt chặn cuối: dialog đã cho nhập (chưa biết PageCount),
        // engine phải đếm xong trước khi tới đây.
        if (!pages.Any())
            return Result<(bool, string)>.Fail(new PrintError
            {
                Code = ErrorCodes.InvalidPageRange,
                Category = PrintErrorCategory.Config,
                Message = $"Không xác định được trang cần in của \"{job.FileName}\" (chưa biết số trang).",
                Hint = "Để trống/\"Tất cả trang\" rồi in lại, hoặc kiểm tra file có mở được bằng Word.",
            });
        // Range lẻ/chẵn hoặc "1-2,5" → phải liệt kê tường minh (Word nhận "1,3,5").
        return Result<(bool, string)>.Ok((false, string.Join(",", pages)));
    }

    /// <summary>Kết quả quyết định cách đặt khổ cho Word — tách khỏi <see cref="ApplyWordPaper"/> để
    /// test được phần dễ hỏng (đổi mm→pt, kiểm trần) mà không cần mở Word.</summary>
    internal sealed record WordPaperPlan(int? Code, double? WidthPt, double? HeightPt)
    {
        public bool IsCustom => WidthPt is not null && Code is null;
        public bool IsSkipped => Code is null && WidthPt is null;
    }

    /// <summary>Word từ chối mọi kích thước ngoài 7,2–1584 pt (= 558,8 mm). A0 (841 mm), A1 (594 mm)
    /// và A2 (594 mm) VƯỢT trần này nên KHÔNG đặt được qua PageWidth/PageHeight.</summary>
    internal const double WordMinPagePoint = 7.2;
    internal const double WordMaxPagePoint = 1584.0;

    /// <summary>
    /// Quyết định cách đặt khổ: có mã WdPaperSize → dùng mã; không có mã nhưng Word đặt được bằng
    /// PageWidth/PageHeight → custom; còn lại → bỏ qua (giữ khổ trong file).
    /// PHAI kiểm CẢ HAI chiều trước khi ghi: set PageWidth xong mà PageHeight ném (A2) thì tài liệu
    /// còn lại khổ lai 420 × A4 — in sai mà job vẫn báo Done, tệ hơn không làm gì.
    /// </summary>
    internal static WordPaperPlan PlanWordPaper(string paperSize)
    {
        var name = (paperSize ?? "").Trim();
        if (WordPaperCode.TryGetValue(name, out var code))
            return new WordPaperPlan(code, null, null);
        if (PaperCatalog.Dimensions(name) is not { } d)
            return new WordPaperPlan(null, null, null);   // AsDocument/AsPrinter/tên lạ → giữ nguyên

        var wPt = d.W * 72.0 / 25.4;
        var hPt = d.H * 72.0 / 25.4;
        if (wPt < WordMinPagePoint || wPt > WordMaxPagePoint
            || hPt < WordMinPagePoint || hPt > WordMaxPagePoint)
        {
            OfficeLog($"Khổ \"{name}\" ({d.W}×{d.H} mm) vượt giới hạn trang của Word " +
                      $"({WordMinPagePoint}–{WordMaxPagePoint} pt) — giữ khổ trong file.");
            return new WordPaperPlan(null, null, null);
        }
        return new WordPaperPlan(null, wPt, hPt);
    }

    /// <summary>Word trả hằng này cho PageSetup.Orientation/PaperSize khi các section KHÁC nhau
    /// (wdUndefined). Đo trên file thật 2026-11-27: tài liệu 2 section (3 trang dọc + 8 trang ngang)
    /// → Orientation=9999999. Đọc thẳng số này vì PropertyGet luôn trả wdUndefined ở cấp tài liệu
    /// cho tài liệu trộn chiều (không dùng được để phân biệt "không set" với "hỗn hợp").</summary>
    internal const int WdUndefined = 9999999;

    /// <summary>Tài liệu có section khác chiều nhau không. Ép <c>doc.PageSetup.Orientation</c> lên tài
    /// liệu như vậy sẽ đổi chiều của MỌI section → Word phân trang lại (10 → 8 trang) và trang ngang bị
    /// co vào tờ dọc. Ngược lại, ép chiều ở từng section thì mất tính "trộn". Cả hai đều sai: giữ nguyên.
    /// Đọc qua PageSetup cấp tài liệu (một lần gọi COM); lỗi đọc → false (coi như đồng nhất, hành vi cũ).
    /// </summary>
    internal static bool WordDocumentHasMixedOrientation(dynamic doc)
    {
        try
        {
            var o = (int)doc.PageSetup.Orientation;
            return o != 0 && o != 1;   // 0 = wdOrientPortrait, 1 = wdOrientLandscape
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Đặt khổ + chiều cho Word. Khổ có thành viên WdPaperSize → đặt mã; khổ Word không có
    /// mã nhưng đặt được bằng kích thước (A6, phong bì) → PageWidth/PageHeight, Word tự chuyển
    /// sang wdPaperCustom; khổ quá lớn (A0/A1/A2) → giữ nguyên (xem PlanWordPaper).
    /// Chiều giấy đặt trong Try RIÊNG: khổ lỗi không được kéo theo chiều giấy của user.
    /// Tài liệu TRỘN CHIỀU: bỏ qua ép chiều (xem <see cref="WordDocumentHasMixedOrientation"/>).
    /// Trả true = ĐÃ bỏ ép chiều vì tài liệu trộn chiều (caller ghi log kèm tên file).
    /// internal để test gọi ĐÚNG đường production (chép lại thân hàm vào test thì test xanh dù hàm hỏng).</summary>
    internal static bool ApplyWordPaper(dynamic doc, string paperSize, PrintOrientation orientation)
    {
        var plan = PlanWordPaper(paperSize);
        if (plan.Code is { } wdCode)
        {
            Try(() => doc.PageSetup.PaperSize = wdCode);
        }
        else if (plan.IsCustom)
        {
            Try(() => doc.PageSetup.PageWidth = plan.WidthPt!.Value);
            Try(() => doc.PageSetup.PageHeight = plan.HeightPt!.Value);
        }

        // Ép chiều lên tài liệu trộn chiều sẽ đổi chiều MỌI section → Word phân trang lại (đo
        // 2026-11-27: 10 trang → 8) và trang ngang bị co vào tờ dọc ⇒ sai cả số trang lẫn tờ in.
        var mixedOrientation = WordDocumentHasMixedOrientation(doc);
        var skipped = mixedOrientation && orientation is PrintOrientation.Portrait or PrintOrientation.Landscape;
        if (skipped) return true;

        // AsDocument/AsPrinter: không ép chiều — giữ chiều trong file hoặc driver quyết
        if (orientation == PrintOrientation.Portrait)
            Try(() => doc.PageSetup.Orientation = 0); // wdOrientPortrait
        else if (orientation == PrintOrientation.Landscape)
            Try(() => doc.PageSetup.Orientation = 1); // wdOrientLandscape
        return false;
    }

    // ============ Excel ============
    private static Result<bool> PrintWithExcel(PrintJob job, string? printer, ICollection<int> spawnedOfficePids)
    {
        // Máy PDF ảo → ExportAsFixedFormat (không cần máy in). Máy vật lý → đổi MẶC ĐỊNH Windows tạm sang máy
        // đã chọn TRƯỚC khi mở Excel: Excel đọc máy mặc định lúc khởi tạo → dùng đúng máy. (Set ActivePrinter
        // property bị Excel TỪ CHỐI trên máy WSD/mạng; đã xác minh: đổi default thì PrintOut range chạy được.)
        var (printToFile, outputPath) = PdfOutputArgs(job);

        // MỘT lease DEVMODE (duplex/màu/khổ/chiều — giống Word): Excel COM không có cờ cho các option đó.
        // Đặt TRƯỚC khi đổi default + mở Excel (Excel đọc cấu hình driver lúc khởi tạo). Máy ảo → export,
        // không đụng DEVMODE. Resolve null → bỏ qua (log), không fail: user in theo máy mặc định.
        var devModePrinter = printToFile ? null : ResolvePrinterNameForDevMode(printer);
        var leaseRes = devModePrinter is null ? null : PrinterDialogs.ApplyDevMode(devModePrinter, job.Config);
        if (leaseRes is { IsSuccess: false })
        {
            OfficeLog($"ApplyDevMode lỗi → bỏ Excel COM, rớt shell: {job.FileName} — {leaseRes.Error!.Code} {leaseRes.Error.Message}");
            return Result<bool>.Fail(leaseRes.Error!);
        }
        using var devModeLease = leaseRes?.Value; // dispose khi method thoát — SAU khi PrintOut xong

        string? prevDefault = null;
        if (!printToFile && !string.IsNullOrWhiteSpace(printer))
        {
            prevDefault = GetWindowsDefaultPrinter();
            SetWindowsDefaultPrinter(printer);
            // Ghi vào FIELD: timeout/cancel bỏ rơi STA thread nên `finally` không chạy, biến local
            // prevDefault mất theo — máy in mặc định của Windows kẹt ở máy mạng mãi mãi.
            RememberDefaultPrinter(printer, prevDefault);
        }
        var before = SnapshotOfficePids("EXCEL");
        var app = CreateApp("Excel.Application");
        Try(() => { if (NewOfficePid("EXCEL", before) is { } pid) spawnedOfficePids.Add(pid); });
        app.Visible = false;
        app.DisplayAlerts = false;
        dynamic? wb = null;
        List<dynamic> hidden = new(); // sheet trống bị ẩn tạm (không in trang trắng) — trả lại khi xong
        try
        {
            // AddToMru (KHÔNG phải AddToRecentFiles — cái đó là của Word Documents.Open): Excel Workbooks.Open
            // dùng AddToMru. Tên sai → COM binder DISP_E_UNKNOWNNAME (0x80020006) → MỌI file Excel báo
            // "App gốc lỗi khi in" (đã xác minh COM thật: sai lỗi đúng, AddToMru mở OK).
            wb = app.Workbooks.Open(job.FilePath, ReadOnly: true, AddToMru: false, UpdateLinks: 0);
            var copies = Math.Max(job.Config.Copies, 1);

            // Page range: Excel in theo TỪ-TỚI của TỪNG sheet (PrintOut From/To). Range KHÔNG liên tiếp
            // ("1-2,4" bỏ trang 3) → nhóm trang liên tiếp (GroupPages) để in đúng. Không phụ thuộc PageCount
            // (app không đếm trang Excel đáng tin — GET.DOCUMENT trả sai khi đổi sheet).
            int[]? pages = null;
            var pr = PrintJob.ParsePageRange(job.Config.PageRange);
            if (pr.IsSuccess && pr.Value!.Length > 0) pages = pr.Value;

            // Áp cấu hình + ẨN sheet không cần in: sheet TRỐNG hoặc KHÔNG phải sheet đã chọn (SheetName —
            // user chọn qua dropdown, áp hàng loạt file). ExportAsFixedFormat xuất CẢ workbook, sheet ẨN bỏ qua.
            // File KHÔNG có sheet đã chọn (tên sheet khác nhau giữa các file trong lô) → fallback in TẤT CẢ.
            var sheetFilter = job.Config.SheetName;
            if (!string.IsNullOrWhiteSpace(sheetFilter))
            {
                var anyMatch = false;
                foreach (var s in wb.Worksheets)
                {
                    try { if (!IsSheetBlank(s) && s.Name.Equals(sheetFilter, StringComparison.OrdinalIgnoreCase)) { anyMatch = true; break; } }
                    catch { }
                }
                if (!anyMatch)
                {
                    OfficeLog($"Excel: sheet '{sheetFilter}' không tồn tại trong file '{job.FileName}' — in tất cả sheet");
                    sheetFilter = null;
                }
            }
            var keptSheets = new List<dynamic>();
            foreach (var sheet in wb.Worksheets)
            {
                var keep = !IsSheetBlank(sheet)
                    && (string.IsNullOrWhiteSpace(sheetFilter)
                        || sheet.Name.Equals(sheetFilter, StringComparison.OrdinalIgnoreCase));
                if (keep)
                {
                    // Log lỗi khổ chỉ cho sheet ĐẦU (keptSheets còn rỗng): 30 sheet cùng khổ sẽ ghi
                    // 30 dòng giống hệt. Kiểm TRƯỚC khi Add để đọc ra ý định, không phải off-by-one.
                    ApplyExcelSetup(sheet, job.Config.PaperSize, job.Config.Orientation,
                                    logMissingCode: keptSheets.Count == 0);
                    keptSheets.Add(sheet);
                    ApplyExcelPageExtras(sheet, job.Config);
                }
                else
                {
                    try { sheet.Visible = 2 /* xlSheetHidden */; hidden.Add(sheet); } catch { }
                }
            }
            if (keptSheets.Count == 0)
                return Result<bool>.Fail(new PrintError
                {
                    Code = ErrorCodes.FileCorrupted,
                    Category = PrintErrorCategory.App,
                    Message = "File Excel không có sheet nào để in.",
                    Hint = "Kiểm tra tên sheet đã chọn, hoặc file có sheet trống không.",
                });

            if (printToFile)
            {
                // ExportAsFixedFormat chỉ xuất được MỘT khoảng LIÊN TIẾP → không lọc được lẻ/chẵn.
                // Không được export cả workbook trong im lặng (user chọn "chỉ trang lẻ" mà nhận đủ file).
                if (job.Config.Parity != PageParityFilter.All)
                    return Result<bool>.Fail(UnsupportedParity(job, "xuất PDF qua Excel"));
                // From/To là MỘT khoảng liên tiếp = bao lồi của danh sách → "1-2,5" xuất 1-5 (sai).
                // Chặn range tường minh thay vì xuất sai trong im lặng.
                if (HasExplicitRange(job))
                    return Result<bool>.Fail(UnsupportedPageRange(job, "xuất PDF qua Excel"));
                // From/To = Missing.Value (range tường minh đã bị chặn ở trên) → export CẢ workbook.
                wb.ExportAsFixedFormat(0 /* xlTypePDF */, outputPath, 0 /* xlQualityStandard */, false, false,
                    Missing.Value, Missing.Value);
            }
            else
            {
                if (pages is not null || job.Config.Parity != PageParityFilter.All)
                {
                    // Range "1-3,5" = trang của CẢ TẬP sheet được in (số trang GLOBAL cộng dồn các sheet được
                    // giữ) — KHÔNG áp từng sheet (lỗi cũ: mỗi sheet in 1,2,3,5 → "cả đống"). Map global → đúng trang.
                    var sheetPages = new List<(dynamic Sheet, int Pages, int Start)>();
                    int offset = 0;
                    foreach (var sheet in keptSheets)
                    {
                        var n = SheetPageCount(sheet);
                        if (n is null)
                            // Không đếm được trang sheet này → universe global KHÔNG biết → mọi range/parity
                            // map sai (trước đây coi là 1 trang → in đúng trang đầu của 1 sheet rồi Done).
                            return Result<bool>.Fail(new PrintError
                            {
                                Code = ErrorCodes.FileCorrupted,
                                Category = PrintErrorCategory.App,
                                Message = $"Không đếm được số trang của sheet '{sheet.Name}' trong {job.FileName} nên không áp được \"{job.Config.PageRange}\".",
                                Hint = "Bỏ page range và bộ lọc lẻ/chẵn để in cả file, hoặc mở file Excel kiểm tra sheet bị bảo vệ/hỏng.",
                            });
                        sheetPages.Add((sheet, n.Value, offset));
                        offset += n.Value;
                    }
                    // Không có range nhưng bật lẻ/chẵn → universe = toàn bộ trang in thật của workbook.
                    var pgs = pages ?? Enumerable.Range(1, offset).ToArray();
                    pgs = PrintJob.ApplyParity(job.Config.Parity, pgs);
                    if (pgs.Length == 0) return Result<bool>.Fail(NoPagesAfterParity(job, offset));
                    var mapped = PageGrouping.MapGlobalPages(pgs, sheetPages);
                    // Range nằm ngoài tài liệu (vd "50-60" trên file 4 trang) → không in gì. Trước đây vòng
                    // foreach rỗng → Ok(true) → job Done mà KHÔNG ra trang giấy nào.
                    if (mapped.Count == 0) return Result<bool>.Fail(NoPagesAfterParity(job, offset));
                    OfficeLog($"Excel range '{job.Config.PageRange}' parity={job.Config.Parity} → " + string.Join("; ", mapped.Select(m => $"'{m.Sheet.Name}' pages {string.Join(",", m.Groups.Select(g => $"{g.From}-{g.To}"))}")));
                    foreach (var (sheet, groups) in mapped)
                        foreach (var (f, t) in groups)
                            sheet.PrintOut(From: f, To: t, Copies: copies,
                                Collate: job.Config.Collation != PrintCollation.ByPages);
                }
                else
                {
                    foreach (var sheet in keptSheets)
                        sheet.PrintOut(Copies: copies,
                            Collate: job.Config.Collation != PrintCollation.ByPages);
                }
            }
            return Result<bool>.Ok(true);
        }
        finally
        {
            foreach (var s in hidden) Try(() => s.Visible = -1 /* xlSheetVisible */);
            Try(() => wb?.Close(SaveChanges: false));
            Try(() => app.Quit());
            Try(() => Marshal.FinalReleaseComObject(app));
            if (prevDefault is not null) SetWindowsDefaultPrinter(prevDefault); // khôi phục máy in mặc định
            if (printer is not null) ForgetDefaultPrinter(printer);
        }
    }

    /// <summary>Engine này KHÔNG áp được option (vd lẻ/chẵn trên đường export PDF) → báo lỗi RÕ.</summary>
    private static PrintError UnsupportedParity(PrintJob job, string what)
    {
        OfficeLog($"Parity {job.Config.Parity} không áp được khi {what} — trả UNSUPPORTED_OPTION: {job.FileName}");
        return new PrintError
        {
            Code = ErrorCodes.UnsupportedOption,
            Category = PrintErrorCategory.Config,
            Message = $"Không in chỉ trang lẻ/chẵn được khi {what} cho {job.FileName}.",
            Hint = "Chọn máy in thật (không phải máy PDF ảo), hoặc bỏ bộ lọc lẻ/chẵn.",
        };
    }

    /// <summary>Page range có cụ thể (không rỗng, không "All") — đường export PDF của Office bỏ qua nó.
    /// Range hỏng định dạng cũng tính là "có" (chặn ở đây không được thành xuất cả tài liệu).</summary>
    private static bool HasExplicitRange(PrintJob job)
    {
        var pr = PrintJob.ParsePageRange(job.Config.PageRange);
        return !pr.IsSuccess || pr.Value!.Length > 0;
    }

    /// <summary>Engine này KHÔNG áp được page range khi xuất PDF qua Office → báo lỗi RÕ thay vì
    /// xuất cả tài liệu (user chọn "3-4" mà nhận đủ 20 trang).</summary>
    private static PrintError UnsupportedPageRange(PrintJob job, string what)
    {
        OfficeLog($"PageRange '{job.Config.PageRange}' không áp được khi {what} — trả UNSUPPORTED_OPTION: {job.FileName}");
        return new PrintError
        {
            Code = ErrorCodes.UnsupportedOption,
            Category = PrintErrorCategory.Config,
            Message = $"Không in riêng phạm vi trang \"{job.Config.PageRange}\" được khi {what} cho {job.FileName}.",
            Hint = "Chọn máy in thật (không phải máy PDF ảo) để in đúng phạm vi trang, hoặc đặt page range = All.",
        };
    }

    /// <summary>Range + bộ lọc lẻ/chẵn lọc xong không còn trang nào → lỗi config (không in cả file).
    /// Parity=All (không lọc) mà vẫn rỗng = range nằm ngoài tài liệu — nói đúng nguyên nhân đó, KHÔNG
    /// gán bừa "lọc trang lẻ" cho người dùng chưa hề bật bộ lọc.</summary>
    private static PrintError NoPagesAfterParity(PrintJob job, int totalPages)
    {
        var rangeText = string.IsNullOrWhiteSpace(job.Config.PageRange) ? "All" : job.Config.PageRange;
        var parity = job.Config.Parity;
        if (parity == PageParityFilter.All)
            return new PrintError
            {
                Code = ErrorCodes.InvalidPageRange,
                Category = PrintErrorCategory.Config,
                Message = $"Không còn trang nào để in: phạm vi \"{rangeText}\" nằm ngoài tài liệu (tài liệu có {totalPages} trang).",
                Hint = $"Chọn phạm vi trang trong khoảng 1-{totalPages}, hoặc đặt page range = All để in cả tài liệu.",
            };

        var filterText = parity == PageParityFilter.Even ? "trang chẵn" : "trang lẻ";
        return new PrintError
        {
            Code = ErrorCodes.InvalidPageRange,
            Category = PrintErrorCategory.Config,
            Message = $"Không còn trang nào để in: phạm vi \"{rangeText}\" lọc {filterText} xong không còn trang phù hợp.",
            Hint = $"Bỏ bộ lọc lẻ/chẵn, hoặc chọn phạm vi trang khác (tài liệu có {totalPages} trang).",
        };
    }

    internal static void ApplyExcelSetup(
        dynamic sheet, string paperSize, PrintOrientation orientation, bool logMissingCode = true)
    {
        // Log khi user chọn khổ cụ thể mà Excel không có mã cho nó: Try bắt hết lỗi nên nếu không log
        // thì không ai biết Excel đã không đặt được khổ. KHÔNG nói "bị bỏ qua": đường DEVMODE
        // (ApplyDevMode) vẫn đặt được khổ theo kích thước cho máy in thật — chỉ máy ảo/không resolve
        // được mới thật sự rơi về khổ driver.
        // logMissingCode=false khi gọi trong vòng lặp sheet: 30 sheet cùng khổ sẽ ghi 30 dòng giống hệt.
        var name = (paperSize ?? "").Trim();
        var wantsPaper = !string.IsNullOrWhiteSpace(name)
                         && !name.Equals(PaperCatalog.AsDocument, StringComparison.OrdinalIgnoreCase);
        if (logMissingCode && wantsPaper && !ExcelPaperCode.ContainsKey(name))
            OfficeLog($"Excel không có mã khổ cho \"{name}\" — để driver quyết khổ " +
                      "(DEVMODE đã đặt nếu máy in thật).");

        // Khổ và chiều giấy đặt trong Try RIÊNG: máy in không nhận khổ (hoặc driver từ chối mã khổ)
        // không được kéo theo chiều giấy user đã chọn — gộp một Try thì lỗi khổ làm mất luôn chiều.
        if (ExcelPaperCode.TryGetValue(name, out var xlCode))
            TrySetExcelPaper(sheet, xlCode, name, logMissingCode);

        // AsDocument/AsPrinter: không ép chiều — giữ chiều trong file hoặc driver quyết
        if (orientation == PrintOrientation.Portrait)
            Try(() => sheet.PageSetup.Orientation = 1); // xlPortrait
        else if (orientation == PrintOrientation.Landscape)
            Try(() => sheet.PageSetup.Orientation = 2); // xlLandscape
    }

    /// <summary>Đặt mã khổ cho Excel, có log khi driver TỪ CHỐI. Dùng catch thật thay cho Try vì
    /// khổ bị từ chối là trường hợp duy nhất còn lại không để lại dấu vết nào: job báo Done, giấy ra
    /// khổ khác, log trống. Chỉ log sheet đầu (logMissingCode) để workbook nhiều sheet không xả N dòng.</summary>
    private static void TrySetExcelPaper(dynamic sheet, int xlCode, string name, bool log)
    {
        try { sheet.PageSetup.PaperSize = xlCode; }
        catch (Exception ex)
        {
            if (log)
                OfficeLog($"Excel không đặt được khổ \"{name}\" (mã {xlCode}) — " +
                          $"driver từ chối, in theo khổ driver: {ex.Message}");
        }
    }

    /// <summary>Excel: Fit tất cả cột vào 1 trang ngang + tự chọn chiều giấy theo nội dung (option user chọn).</summary>
    private static void ApplyExcelPageExtras(dynamic sheet, PrintConfig cfg)
    {
        // 2 try RIÊNG: lỗi auto-orient không được nuốt luôn FitToPageWide (Try chung nuốt cả 2).
        if (cfg.AutoOrientation)
            Try(() => sheet.PageSetup.Orientation = PickAutoOrientation(sheet));

        Try(() =>
        {
            if (cfg.FitToPageWide)
            {
                // FitToPagesWide=1 + FitToPagesTall=false → gom cột vào 1 trang ngang, cao theo nội dung.
                sheet.PageSetup.Zoom = false;               // bật chế độ FitToPages
                sheet.PageSetup.FitToPagesWide = 1;
                sheet.PageSetup.FitToPagesTall = false;
            }
        });
    }

    /// <summary>
    /// Chọn chiều giấy: đo số trang NGANG ở zoom 100% cho từng chiều — chiều nào cần ít trang ngang hơn
    /// (= chứa đủ cột với ít thu nhỏ nhất khi fit-to-1-trang) thắng.
    ///
    /// SO UsedRange W/H (cũ) luôn ra portrait với bảng nhiều hàng: hàng kéo chiều cao lên vĩnh viễn
    /// (vd file thật 1403x1414pt → portrait dù cột chia qua 4 trang). Đo VPageBreaks mới phản ánh ĐÚNG
    /// mất bao nhiêu cột: cùng file đo được portrait=3 break (4 trang ngang) vs landscape=1 (2 trang) →
    /// landscape chỉ phải thu nhỏ 2× thay vì 4× → chữ lớn gấp đôi, vẫn đủ cột.
    /// </summary>
    private static int PickAutoOrientation(dynamic sheet)
    {
        try { sheet.Activate(); } catch { }   // VPageBreaks tính theo layout — activate cho chắc (giống SheetPageCount)

        dynamic ps = sheet.PageSetup;
        object origZoom = true, origWide = false, origTall = false;
        try { origZoom = ps.Zoom; } catch { }
        try { origWide = ps.FitToPagesWide; } catch { }
        try { origTall = ps.FitToPagesTall; } catch { }

        static int CountPagesWide(dynamic sheet2, int orientation)
        {
            try
            {
                dynamic ps2 = sheet2.PageSetup;
                ps2.Orientation = orientation;
                ps2.FitToPagesWide = false;   // VARIANT False = tắt fit → về zoom 100%, layout thật
                ps2.FitToPagesTall = false;
                ps2.Zoom = true;
            }
            catch { }
            try { return (int)sheet2.VPageBreaks.Count; }
            catch { return -1; }   // không đếm được → coi như thua
        }

        int portrait = CountPagesWide(sheet, 1 /* xlPortrait */);
        int landscape = CountPagesWide(sheet, 2 /* xlLandscape */);

        // Trả về trạng thái fit/zoom CŨ (caller tự áp FitToPageWide sau nếu chip bật).
        try
        {
            if (origZoom is bool z && z)
            {
                ps.FitToPagesWide = false;
                ps.FitToPagesTall = false;
                ps.Zoom = true;
            }
            else
            {
                ps.Zoom = false;
                ps.FitToPagesWide = origWide;
                ps.FitToPagesTall = origTall;
            }
        }
        catch { }

        // Ít trang ngang hơn thắng. Hòa = cùng fit hay cùng tràn: fit (1 trang) → portrait (nhiều hàng/trang
        // hơn); tràn cả 2 → landscape (thu nhỏ ít hơn nhờ khổ rộng). Không đo được → mặc định portrait.
        if (portrait < 0 && landscape < 0) return 1;
        if (landscape < portrait) return 2;
        if (portrait < landscape) return 1;
        return portrait <= 1 ? 1 : 2;
    }

    /// <summary>Sheet trống = UsedRange không có ô dữ liệu (chỉ A1 rỗng). File xuất từ thiết bị hay
    /// kèm sheet template rỗng — bỏ qua để không in trang trắng. Lỗi đọc → coi là CÓ dữ liệu (an toàn).</summary>
    private static bool IsSheetBlank(dynamic sheet)
    {
        try
        {
            var used = sheet.UsedRange;
            if (used is null) return true;
            int rows = (int)used.Rows.Count;
            int cols = (int)used.Columns.Count;
            if (rows > 1 || cols > 1) return false;
            var v = used.Cells.Item(1, 1).Value2;
            return v is null || (v is string s && s.Length == 0);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Máy in ẢO (PDF/XPS/OneNote/Adobe…) → trả PrintToFile=true + đường dẫn PDF cạnh file gốc
    /// (dùng chung PrinterService.PdfOutputPath), để engine lưu thẳng file xuất — không đẩy vào spooler
    /// PDF printer (mở hộp "Save As" vô hình → "báo xong không ra file"). Máy vật lý → (false, null).
    /// QUAN TRỌNG: resolve sentinel "mặc định" → tên máy THẬT TRƯỚC khi kiểm tra máy ảo — nếu default
    /// Windows là máy PDF (Microsoft Print to PDF...), vẫn phải xuất file cạnh gốc (ExportAsFixedFormat),
    /// KHÔNG đẩy Excel/Word PrintOut vào spooler (mở hộp "Save As" — bug "in excel to pdf hiện ô nhập vị trí lưu").</summary>
    private static (bool printToFile, string? outputPath) PdfOutputArgs(PrintJob job)
    {
        var printerName = job.Config.PrinterName;
        if (DefaultPrinter.IsDefault(printerName))
            printerName = DefaultPrinter.GetWindowsDefaultPrinterName();
        var p = PrinterService.PdfOutputPath(printerName, job.FilePath);
        return p is null ? (false, null) : (true, p);
    }

    /// <summary>
    /// Tên máy in THẬT để đặt DEVMODE (ApplyDevMode cần tên cụ thể — không nhận null kiểu "máy mặc định").
    /// <paramref name="printer"/> đã qua DefaultPrinter.Resolve (null = user chọn "mặc định") → lấy tên máy
    /// mặc định Windows; vẫn rỗng → trả null (caller bỏ qua ApplyDevMode, in theo cấu hình driver sẵn có).
    /// </summary>
    private static string? ResolvePrinterNameForDevMode(string? printer)
    {
        if (!string.IsNullOrWhiteSpace(printer)) return printer;
        var def = DefaultPrinter.GetWindowsDefaultPrinterName();
        if (string.IsNullOrWhiteSpace(def))
        {
            OfficeLog("ApplyDevMode: không xác định được tên máy in (mặc định Windows rỗng) — bỏ qua DEVMODE.");
            return null;
        }
        return def;
    }

    // ============ PowerPoint ============
    private static Result<bool> PrintWithPowerPoint(PrintJob job, string? printer, ICollection<int> spawnedOfficePids)
    {
        var before = SnapshotOfficePids("POWERPNT");
        var app = CreateApp("PowerPoint.Application");
        Try(() => { if (NewOfficePid("POWERPNT", before) is { } pid) spawnedOfficePids.Add(pid); });
        app.Visible = false; // msoFalse
        dynamic? pres = null;
        try
        {
            var (printToFile, outputPath) = PdfOutputArgs(job);

            // MỘT lease DEVMODE cho cả 4 option driver (duplex/màu/khổ giấy/chiều giấy) — PowerPoint COM
            // KHÔNG có PageSetup như Word/Excel, và 2 lease song song thì cái sau đè cái trước khi Dispose
            // (dmColor nằm ngoài cửa sổ snapshot khổ giấy → bị khôi phục ngược). Đặt TRƯỚC khi Office gán
            // ActivePrinter. KHÔNG đụng SlideWidth/Height (kích thước thiết kế slide — đổi sẽ méo nội dung).
            // Máy ảo (export PDF) → bỏ qua, giữ khổ gốc file.
            var devModePrinter = printToFile ? null : ResolvePrinterNameForDevMode(printer);
            var leaseRes = devModePrinter is null ? null : PrinterDialogs.ApplyDevMode(devModePrinter, job.Config);
            if (leaseRes is { IsSuccess: false })
            {
                OfficeLog($"ApplyDevMode lỗi → bỏ PowerPoint COM, rớt shell: {job.FileName} — {leaseRes.Error!.Code} {leaseRes.Error.Message}");
                return Result<bool>.Fail(leaseRes.Error!);
            }
            using var devModeLease = leaseRes?.Value;   // dispose SAU PrintOut (thoát scope try)

            // Open(FileName, ReadOnly, Untitled, WithWindow)
            pres = app.Presentations.Open(job.FilePath, ReadOnly: -1 /* msoTrue */, Untitled: 0 /* msoFalse */, WithWindow: 0 /* msoFalse */);

            // Màu: DEVMODE là lever chung, nhưng PowerPoint có API riêng (per-presentation, không ghi vào file)
            // → đặt cả hai để chắc chắn, kể cả driver bỏ qua dmColor.
            try
            {
                if (job.Config.ColorMode == PrintColorMode.Grayscale)
                    pres.PrintOptions.PrintColorType = 2;    // ppPrintBlackAndWhite
                else if (job.Config.ColorMode == PrintColorMode.Color)
                    pres.PrintOptions.PrintColorType = 1;    // ppPrintColor
                // AsPrinter / AsDocument: để nguyên cài đặt của presentation (đúng nghĩa "theo tài liệu")
                // Giá trị: ppPrintColor=1, ppPrintBlackAndWhite=2, ppPrintPureBlackAndWhite=3
            }
            catch (Exception ex)
            {
                // KHÔNG fatal: DEVMODE đã là lever chính trên đường này — nhưng phải còn dấu vết để
                // truy được ca "driver bỏ qua dmColor → ra bản in màu mà không rõ vì sao".
                OfficeLog($"PowerPoint PrintColorType lỗi (in theo DEVMODE/driver): {job.FileName} mode={job.Config.ColorMode} — {ex.Message}");
            }

            var copies = Math.Max(job.Config.Copies, 1);

            // Page range: PPT in theo TỪ-TỚI; range KHÔNG liên tiếp → nhóm trang liên tiếp để in đúng.
            object from = Missing.Value;
            object to = Missing.Value;
            int[]? pages = null;
            var pr = PrintJob.ParsePageRange(job.Config.PageRange);
            if (pr.IsSuccess && pr.Value!.Length > 0)
            {
                pages = pr.Value;
                from = pages[0];
                to = pages[^1];
            }

            // Máy vật lý: đặt ActivePrinter đúng máy; không đặt được → FALLBACK shell (in file gốc).
            if (!printToFile && !SetPrinter(app, printer))
                return Result<bool>.Fail(new PrintError
                {
                    Code = ErrorCodes.PrinterNotFound,
                    Category = PrintErrorCategory.Printer,
                    Message = $"PowerPoint không đặt được máy in \"{printer}\".",
                    Hint = "Kiểm tra máy in còn hoạt động/đang kết nối, hoặc chọn máy in khác.",
                    Detail = PrinterUnsetMarker,
                });

            if (printToFile)
            {
                // ExportAsFixedFormat chỉ xuất được MỘT khoảng LIÊN TIẾP → không lọc được lẻ/chẵn.
                if (job.Config.Parity != PageParityFilter.All)
                    return Result<bool>.Fail(UnsupportedParity(job, "xuất PDF qua PowerPoint"));
                // Export của PowerPoint KHÔNG có tham số range nào → page range tường minh mất trong im lặng.
                if (HasExplicitRange(job))
                    return Result<bool>.Fail(UnsupportedPageRange(job, "xuất PDF qua PowerPoint"));
                pres.ExportAsFixedFormat(Path: outputPath, FixedFormatType: 2 /* ppFixedFormatTypePDF */);
                return Result<bool>.Ok(true);
            }
            if (pages is not null || job.Config.Parity != PageParityFilter.All)
            {
                // Số slide THẬT từ presentation đang mở. KHÔNG dùng job.PageCount: thường đã bị engine
                // trước (LibreOffice/shell/queue) set = 1 → universe [1] → lẻ/chẵn chỉ in slide 1 rồi Done.
                var total = (int)pres.Slides.Count;
                var pgs = PrintJob.ApplyParity(job.Config.Parity, pages ?? Enumerable.Range(1, Math.Max(total, 1)).ToArray());
                if (pgs.Length == 0) return Result<bool>.Fail(NoPagesAfterParity(job, total));
                foreach (var g in PageGrouping.GroupConsecutive(pgs))
                    pres.PrintOut(From: g.From, To: g.To, Copies: copies,
                        Collate: job.Config.Collation != PrintCollation.ByPages);
            }
            else
                pres.PrintOut(Copies: copies, Collate: job.Config.Collation != PrintCollation.ByPages);
            return Result<bool>.Ok(true);
        }
        finally
        {
            Try(() => pres?.Close());
            Try(() => app.Quit());
            Try(() => Marshal.FinalReleaseComObject(app));
        }
    }

    // ============ Chung ============
    private static dynamic CreateApp(string progId)
    {
        var t = Type.GetTypeFromProgID(progId)
            ?? throw new COMException($"Không tìm thấy COM server {progId}.");
        return Activator.CreateInstance(t)!;
    }

    /// <summary>Đặt ActivePrinter = máy in user chọn + XÁC MINH. Trả false khi Office không đặt được
    /// (máy WSD/shared/offline...) → engine phải FAIL RÕ, KHÔNG in lén sang default (thường là PDF →
    /// hộp "Save As" lạ — đã xác minh trên máy thật: Excel không set ActivePrinter sang máy nào).</summary>
    private static bool SetPrinter(dynamic app, string? printer)
    {
        if (string.IsNullOrWhiteSpace(printer))
        {
            OfficeLog("SetPrinter: bỏ qua (printer rỗng/mặc định) — dùng máy default của Office");
            return true; // "mặc định" — user chủ ý dùng default
        }
        try
        {
            var port = ResolvePort(printer);
            app.ActivePrinter = !string.IsNullOrEmpty(port) ? $"{printer} on {port}:" : printer;
            var cur = (string)app.ActivePrinter;
            var ok = cur.StartsWith(printer, StringComparison.OrdinalIgnoreCase);
            OfficeLog(ok ? $"SetPrinter OK: '{cur}'" : $"SetPrinter VERIFY FAIL: yêu cầu '{printer}' nhưng Office là '{cur}'");
            return ok;
        }
        catch (Exception ex)
        {
            OfficeLog($"SetPrinter EX: {ex.Message}");
            return false;
        }
    }

    /// <summary>Đọc máy in mặc định Windows hiện tại (để khôi phục sau khi đổi tạm cho Excel).</summary>
    private static string? GetWindowsDefaultPrinter()
    {
        try
        {
            using var server = new System.Printing.LocalPrintServer();
            return server.DefaultPrintQueue?.Name;
        }
        catch { return null; }
    }

    /// <summary>Đổi máy in mặc định Windows (WScript.Network — không cần admin). Excel đọc máy mặc định lúc
    /// khởi tạo → dùng đúng máy đã chọn (cách duy nhất in được máy WSD/mạng mà Excel từ chối set ActivePrinter).</summary>
    private static void SetWindowsDefaultPrinter(string name)
    {
        try
        {
            dynamic ws = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Network")!)!;
            ws.SetDefaultPrinter(name);
            Marshal.FinalReleaseComObject(ws);
        }
        catch { /* nếu không đổi được → Excel dùng default cũ (best-effort) */ }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string[] Sheets, DateTime Time)> SheetCache = new(System.StringComparer.OrdinalIgnoreCase);
    private static readonly object ProbeThreadLock = new();
    private static System.Windows.Threading.Dispatcher? _probeDispatcher;
    private static dynamic? _probeApp;   // 1 Excel app DÙNG CHUNG cho mọi probe (launch 1 lần, sau ~100ms)

    /// <summary>Liệt kê tên sheet cho UI dropdown chọn sheet in. TỐI ƯU: .xlsx/.xlsm đọc thẳng ZIP workbook.xml
    /// (tức thì, KHÔNG mở Excel); .xls (binary) probe trên 1 thread STA DÙNG CHUNG + 1 Excel app dùng chung
    /// (launch 1 lần ~5s, các probe sau chỉ ~100ms) + cache theo thời gian sửa file.
    /// Mở lỗi / không phải Excel → mảng rỗng (UI ẩn combo).</summary>
    public static System.Threading.Tasks.Task<string[]> ListSheetsAsync(string filePath)
    {
        // .xlsx = ZIP: đọc xl/workbook.xml — nhanh, không cần Excel COM
        if (filePath.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith(".xlsm", StringComparison.OrdinalIgnoreCase))
            return System.Threading.Tasks.Task.FromResult(ListSheetsXlsx(filePath));

        // .xls (binary) — cache theo LastWriteTime (file hiếm đổi) + probe trên thread STA dùng chung
        var mtime = System.IO.File.GetLastWriteTimeUtc(filePath).Ticks;
        if (SheetCache.TryGetValue(filePath, out var hit) && hit.Time.Ticks == mtime)
            return System.Threading.Tasks.Task.FromResult(hit.Sheets);

        var dispatcher = EnsureProbeDispatcher();
        return dispatcher.InvokeAsync(() =>
        {
            var names = ProbeSheetsOnSta(filePath);
            SheetCache[filePath] = (names, System.IO.File.GetLastWriteTimeUtc(filePath));
            return names;
        }).Task;
    }

    /// <summary>Tạo 1 thread STA dùng chung (message pump) — Excel COM bị thread-affine, phải probe đúng 1 thread.</summary>
    private static System.Windows.Threading.Dispatcher EnsureProbeDispatcher()
    {
        lock (ProbeThreadLock)
        {
            if (_probeDispatcher is not null) return _probeDispatcher;
            var tcs = new TaskCompletionSource<System.Windows.Threading.Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
            var t = new Thread(() =>
            {
                tcs.SetResult(System.Windows.Threading.Dispatcher.CurrentDispatcher);
                System.Windows.Threading.Dispatcher.Run();
            })
            { IsBackground = true, Name = "ExcelSheetProbe" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            _probeDispatcher = tcs.Task.Result;
            return _probeDispatcher;
        }
    }

    /// <summary>.xlsx/.xlsm (thực chất là ZIP): đọc xl/workbook.xml → danh sách &lt;sheet name=...&gt;. Không mở Excel.</summary>
    private static string[] ListSheetsXlsx(string filePath)
    {
        try
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(filePath);
            var entry = zip.GetEntry("xl/workbook.xml");
            if (entry is null) return [];
            using var reader = new System.IO.StreamReader(entry.Open());
            var xml = reader.ReadToEnd();
            var names = new List<string>();
            // <sheet> (default ns, KHÔNG prefix) hoặc <x:sheet> (namespaced) + thuộc tính name.
            // \w*:?sheet — khớp cả "<sheet name=" lẫn "<x:sheet name=" (regex \w+:?sheet chỉ khớp loại có prefix).
            var matches = System.Text.RegularExpressions.Regex.Matches(xml, @"<\w*:?sheet[^>]*name=""([^""]+)""");
            foreach (System.Text.RegularExpressions.Match m in matches) names.Add(m.Groups[1].Value);
            return names.ToArray();
        }
        catch { return []; }
    }

    /// <summary>.xls (binary): probe trên thread STA dùng chung với 1 Excel app DÙNG CHUNG — launch 1 lần
    /// (~5s), các probe sau chỉ cần Workbooks.Open (~100ms). App hỏng → dựng lại lần sau.</summary>
    private static string[] ProbeSheetsOnSta(string filePath)
    {
        try
        {
            if (_probeApp is null)
            {
                _probeApp = CreateApp("Excel.Application");
                _probeApp.Visible = false;
                _probeApp.DisplayAlerts = false;
            }
            dynamic wb = _probeApp.Workbooks.Open(filePath, ReadOnly: true, AddToMru: false, UpdateLinks: 0);
            var names = new List<string>();
            foreach (var s in wb.Worksheets) names.Add(s.Name);
            wb.Close(false);
            return names.ToArray();
        }
        catch
        {
            try { _probeApp?.Quit(); } catch { }
            _probeApp = null;
            return [];
        }
    }

    /// <summary>Ghi log chẩn đoán in Office (máy nào, đường nào) — đọc để bắt lỗi "in ra PDF".</summary>
    private static void OfficeLog(string msg)
    {
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "printonator-office.log"),
                $"{DateTimeOffset.Now:O} {msg}\n");
        }
        catch { }
    }

    /// <summary>Lấy cổng máy in (vd "Ne06:", "USB001") qua System.Printing — không cần WMI.</summary>
    internal static string? ResolvePort(string printerName)
    {
        try
        {
            using var server = new System.Printing.LocalPrintServer();
            var q = server.GetPrintQueue(printerName);
            return q?.QueuePort?.Name;
        }
        catch { return null; }
    }

    /// <summary>
    /// wdPaper* (Word) theo tên khổ chuẩn. GIÁ TRỊ ĐỌC TỪ Microsoft.Office.Interop.Word.WdPaperSize
    /// (GAC 15.0.0.0) — KHÔNG phải DMPAPER_* và KHÔNG suy từ Excel.
    /// Word dùng hệ số RIÊNG, lệch hẳn DMPAPER: A4=7 (DMPAPER 9), A3=6 (8), A5=9 (11), B5=11 (13),
    /// Letter=2 (1), Legal=4 (5), Executive=5 (7), Ledger=19 (4), Tabloid=23 (3).
    /// Nguy hiểm: Word KHÔNG ném lỗi khi gặp mã hợp lệ nhưng khác nghĩa — nó remap im lặng sang khổ
    /// gần nhất (đã đo trên máy thật: set 8 → đọc lại 7 = A4; set 1 → 11×17; set 5 → Executive).
    /// Chỉ mã > 41 mới ném "Value out of range". Vì thế bảng này PHẢI đúng từng số, sai một số là in
    /// nhầm khổ mà job vẫn báo Done.
    /// A0/A1/A2 KHÔNG có thành viên trong WdPaperSize và KÍCH THƯỚC của chúng (594–841 mm) cũng
    /// vượt trần 1584 pt của Word → không đặt được bằng cách nào; PlanWordPaper giữ nguyên khổ
    /// trong file và ghi log. Chỉ A6 và các phong bì đi được đường PageWidth/PageHeight.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, int> WordPaperCode =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["A3"] = 6,
            ["A4"] = 7,
            ["A5"] = 9,
            ["B4"] = 10,
            ["B5"] = 11,
            ["Letter"] = 2,
            ["Legal"] = 4,
            ["Ledger"] = 19,
            ["Executive"] = 5,
            ["Tabloid"] = 23,
            ["Statement"] = 22,
        };

    /// <summary>xlPaper* (Excel) theo tên khổ chuẩn — trùng số với DMPAPER_* (đã đọc từ
    /// Microsoft.Office.Interop.Excel.XlPaperSize GAC 15.0.0.0: xlPaperB5=13, xlPaperA4=9...).
    /// Excel không có A0/A1/A2 → không đưa vào bảng (66/67/68 đều ném "Unable to set the PaperSize").</summary>
    internal static readonly IReadOnlyDictionary<string, int> ExcelPaperCode =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["A3"] = 8,
            ["A4"] = 9,
            ["A5"] = 11,
            ["B4"] = 12,
            ["B5"] = 13,
            ["Letter"] = 1,
            ["Legal"] = 5,
            ["Ledger"] = 4,
            ["Executive"] = 7,
            ["Tabloid"] = 3,
            ["Statement"] = 6,
        };

    private static void Try(Action a)
    {
        try { a(); } catch { /* dọn dẹp COM — lỗi ở đây không được che lỗi gốc */ }
    }

    /// <summary>Số trang in của 1 sheet (GET.DOCUMENT(50) — cần sheet ACTIVE). Sheet thật 1 trang → 1.
    /// Đếm LỖI (Activate ném, macro không có, sheet bị bảo vệ) → null — KHÁC hẳn "1 trang": caller phải
    /// phân biệt được, vì offset sai làm range/parity map lệch → in thiếu/trùng trang trong im lặng.</summary>
    private static int? SheetPageCount(dynamic sheet)
    {
        try
        {
            sheet.Activate();
            var n = (int)sheet.Application.ExecuteExcel4Macro("GET.DOCUMENT(50)");
            return n > 0 ? n : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Đếm số trang file Excel TRƯỚC khi in (dùng cho trang bìa) — mở MỘT session Excel cho nhiều file
    /// (Excel startup ~3s dominated → batch mới hiệu quả). Set thẳng job.PageCount cho job PageCount&lt;=0 &amp;&amp; IsExcel.
    /// Lỗi từng file → bỏ qua file đó (PageCount giữ 0 → bìa ghi "?"), KHÔNG ném ra ngoài.
    /// SYNC + tự dựng thread STA riêng (COM Excel bắt buộc STA): caller chỉ cần giá trị xong mới dựng bìa,
    /// nên block vài giây là chấp nhận được (bìa vốn đã chờ render browser). Join có hạn 15s để Excel treo
    /// không khoá UI vĩnh viễn — quá hạn thì PageCount giữ 0 và trả false (caller bỏ nhóm Office sau đó).
    /// </summary>
    public static bool ProbeExcelPageCounts(IEnumerable<PrintJob> jobs)
    {
        var targets = jobs.Where(j => j.PageCount <= 0 && j.IsExcel && System.IO.File.Exists(j.FilePath)).ToList();
        if (targets.Count == 0) return true; // không có gì để đếm → 0 chi phí, KHÔNG mở Excel

        var spawnedPid = new int[1];   // worker ghi PID Excel nó spawn — đọc ở nhánh hết hạn
        var worker = new Thread(() =>
        {
            var before = SnapshotOfficePids("EXCEL");
            try
            {
                var app = CreateApp("Excel.Application");
                spawnedPid[0] = NewOfficePid("EXCEL", before) ?? 0;   // ghi PID TRƯỚC khi mở workbook
                app.Visible = false;
                app.DisplayAlerts = false;
                try
                {
                    foreach (var job in targets)
                    {
                        dynamic? wb = null;
                        try
                        {
                            wb = app.Workbooks.Open(job.FilePath, ReadOnly: true, AddToMru: false, UpdateLinks: 0);
                            // Cộng dồn MỌI sheet không trống — khớp cách PrintWithExcel map range global.
                            // 1 sheet không đếm được (bảo vệ/hỏng) → KHÔNG công bố tổng thiếu: giữ PageCount=0
                            // để bìa ghi "?" — thà thiếu số còn hơn số SAI (đường in đã fail-closed như vậy).
                            var total = 0;
                            var unknown = false;
                            foreach (var sheet in wb.Worksheets)
                            {
                                if (IsSheetBlank(sheet)) continue;
                                var n = SheetPageCount(sheet);
                                if (n is null) { unknown = true; break; }
                                total += n.Value;
                            }
                            if (!unknown && total > 0) job.PageCount = total;
                        }
                        catch (Exception ex)
                        {
                            OfficeLog($"Probe page count lỗi '{job.FileName}': {ex.Message}"); // giữ PageCount=0 → bìa "?"
                        }
                        finally
                        {
                            Try(() => wb?.Close(SaveChanges: false));
                        }
                    }
                }
                finally
                {
                    Try(() => app.Quit());
                    Try(() => Marshal.FinalReleaseComObject(app));
                }
            }
            catch (Exception ex)
            {
                // Excel không có / không mở được → NUỐT: bìa không được chết vì probe (PageCount giữ 0).
                OfficeLog($"Probe page count bỏ qua cả lô: {ex.Message}");
            }
        })
        { IsBackground = true, Name = "ExcelPageCountProbe" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();

        // Quá hạn → KILL đúng Excel engine tự spawn. Join hết hạn chỉ bỏ CHỜ, thread nền vẫn giữ Excel
        // mở và không gọi Quit() → EXCEL.EXE mồ côi (đã gặp thật: 1 file .xlsx treo Workbooks.Open).
        // 15s — file thường probe ~4s. Trả false = hết hạn (caller bỏ nhóm Office sau đó, không cộng dồn chờ).
        if (worker.Join(TimeSpan.FromSeconds(15))) return true;
        var pid = Volatile.Read(ref spawnedPid[0]);
        if (pid > 0)
        {
            try
            {
                var p = System.Diagnostics.Process.GetProcessById(pid);
                p.Kill(entireProcessTree: true);
                p.WaitForExit(5000);
            }
            catch { }
        }
        OfficeLog("Probe page count quá 15s → kill Excel engine tự spawn (bìa ghi \"?\").");
        return false;
    }
}