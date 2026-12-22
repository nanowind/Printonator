using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Printonator.Core;
using Printonator.Core.Models;
using Printonator.Core.Printing;

namespace Printonator.Spool.Printing;

/// <summary>
/// Engine in file qua Windows ShellExecute("printto") — gọi app mặc định (Edge/Word/Excel...)
/// với verb "printto" + máy in chỉ định. Dùng cho mọi định dạng (shell xử lý),
/// fallback khi chưa có engine chuyên biệt (PDFium, LibreOffice...).
/// UI và MCP dùng chung engine này.
/// </summary>
public sealed class SpoolPrintEngine : IPrintEngine
{
    /// <summary>Nhịp chờ handler đọc xong file khi không đọc được hàng đợi spooler (máy mạng/WSD,
    /// handler tự xử lý). Không phải bằng chứng đã in — chỉ đủ để file tạm không bị xoá dưới chân handler.</summary>
    private const int HandlerGraceMs = 5000;

    public bool CanHandle(string format) => true; // mọi định dạng — shell xử lý

    public Task<Result<bool>> PrintAsync(PrintJob job, CancellationToken ct)
    {
        // Shell printto không có tham số trang → lọc lẻ/chẵn là BẤT KHẢ. PHẢI chặn ở đây TRƯỚC khi
        // resolve máy in/kiểm file (để mã lỗi deterministic), nếu không job in cả file vẫn báo Done.
        // Lưu ý: các đường render (browser/watermark/gộp) đã CẮT SẴN PDF và set Parity=All trên config
        // tạm — nếu không, chúng sẽ chết ở đây.
        if (job.Config.Parity != PageParityFilter.All)
            return Task.FromResult(Result<bool>.Fail(new PrintError
            {
                Code = ErrorCodes.UnsupportedOption,
                Category = PrintErrorCategory.Config,
                Message = $"Không in riêng trang lẻ/chẵn được bằng lệnh in của Windows (chỉ in cả file) — nên không in {job.FileName}.",
                Hint = "Cài MS Office để in file Office đúng cấu hình, bỏ bộ lọc lẻ/chẵn, hoặc nhập page range cụ thể (vd \"1-3,5\").",
            }));

        // Page range CỤ THỂ cũng không biểu diễn được bằng printto (không có tham số trang): in cả file
        // rồi báo Done chính là "in sai mà im lặng". Các đường render đã cắt sẵn PDF và set
        // PageRange="All" trên config tạm, nên tới đây chỉ còn range user thật sự yêu cầu.
        if (!IsWholeDocument(job.Config.PageRange))
            return Task.FromResult(Result<bool>.Fail(new PrintError
            {
                Code = ErrorCodes.UnsupportedOption,
                Category = PrintErrorCategory.Config,
                Message = $"Không in được riêng trang \"{job.Config.PageRange}\" bằng lệnh in của Windows — nên không in {job.FileName}.",
                Hint = "Cài MS Office/Edge để in đúng khoảng trang, hoặc bỏ khoảng trang rồi in cả file.",
            }));

        List<Process> spawned = new();   // scope ngoài try — catch cần biết đã gửi bao nhiêu bản
        var copies = Math.Max(job.Config.Copies, 1);   // cùng lý do: catch dùng để báo "k/N bản"
        try
        {
            // PrinterName rỗng/null = "máy in mặc định Windows" (combo toolbar ở item "Theo máy thanh công cụ"
            // → PrintJob.Config.PrinterName bị đặt null). Resolve TRƯỚC khi kiểm rỗng, giống GdiPrintEngine —
            // nếu báo lỗi ở đây thì file Office/Excel chết PRINTER_NOT_FOUND dù lô PDF vẫn in được.
            var printerName = job.Config.PrinterName;
            if (DefaultPrinter.IsDefault(printerName))
                printerName = GetDefaultPrinterName();

            // Không có máy in mặc định → báo lỗi RÕ (tránh printto với tên rỗng → in nhầm máy/xuất PDF).
            if (string.IsNullOrWhiteSpace(printerName))
                return Task.FromResult(Result<bool>.Fail(new PrintError
                {
                    Code = ErrorCodes.PrinterNotFound,
                    Category = PrintErrorCategory.Config,
                    Message = "Không tìm thấy máy in mặc định.",
                    Hint = "Chọn máy in cụ thể ở thanh công cụ.",
                }));

            if (!File.Exists(job.FilePath))
                return Task.FromResult(Result<bool>.Fail(new PrintError
                {
                    Code = ErrorCodes.FileNotFound,
                    Category = PrintErrorCategory.System,
                    Message = $"File không tồn tại: {job.FilePath}",
                    Hint = "File bị xóa hoặc di chuyển — kiểm tra lại đường dẫn."
                }));

            ct.ThrowIfCancellationRequested();

            // printto (verb của shell) KHÔNG có tham số số bản — handler luôn in 1 bản. Phải tự lặp
            // N lần, nếu không job "4 bản" rơi xuống đường shell sẽ chỉ ra 1 bản mà vẫn báo Done
            // (bug thật 2026-10-21: Word COM fail → rớt shell → in 1 bản).
            // `copies` khai báo ở đầu method (catch cũng cần).

            Log($"SpoolPrintEngine printto printer='{printerName}' copies={copies} file={job.FileName}");

            // Command injection guard: tên máy in chỉ được chứa chữ, số, khoảng trắng, gạch nối, gạch dưới, dấu chấm.
            // Tên máy in thật không chứa ký tự đặc biệt shell → chặn AI/đường dẫn mác malicious ép shell chạy lệnh ngoài.
            if (!ValidPrinterName(printerName))
                return Task.FromResult(Result<bool>.Fail(new PrintError
                {
                    Code = ErrorCodes.PrinterNotFound,
                    Category = PrintErrorCategory.Config,
                    Message = $"Tên máy in không hợp lệ: \"{printerName}\".",
                    Hint = "Chọn máy in khác (tên máy in chỉ chứa chữ, số, khoảng trắng, gạch nối, gạch dưới).",
                }));

            // Màu / 2 mặt / khổ giấy: shell printto KHÔNG có tham số — chỉ còn lever DEVMODE của driver.
            // SpoolPrintEngine là engine CUỐI của mọi đường render → đây là chỗ duy nhất ép được cho ảnh/TXT/
            // PDF-render. Lease sống suốt vòng in N bản rồi Dispose để trả DEVMODE cũ.
            var devModeRes = PrinterDialogs.ApplyDevMode(printerName, job.Config);
            if (!devModeRes.IsSuccess)
            {
                // Màu là option user đã yêu cầu RÕ → không được in sai màu trong im lặng, báo lên queue.
                if (job.Config.ColorMode is PrintColorMode.Grayscale or PrintColorMode.Color)
                    return Task.FromResult(Result<bool>.Fail(devModeRes.Error!));

                // 2 mặt / khổ giấy: shell là chốt chặn cuối — driver từ chối thì vẫn in, chỉ ghi log.
                Log($"ApplyDevMode fail printer='{printerName}': {devModeRes.Error}");
            }
            using var devModeLease = devModeRes.Value;
            // ponytail: DEVMODE mặc định của máy in bị đổi suốt vòng in N bản (job lớn = lâu), máy in
            // dùng chung sẽ thấy override đó trong lúc job khác chạy. Nâng cấp: named semaphore bọc đúng
            // khoảng mutate → restore.

            var psi = new ProcessStartInfo
            {
                FileName = job.FilePath,
                Verb = "printto",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true,
                Arguments = $"\"{printerName}\"",
            };

            // In LẦN LƯỢT từng file (như Print Conductor): printto trả về NGAY sau khi đẩy job — nếu không
            // chờ job thật in XONG thì queue ném liên tục các job lên máy → "đồng loạt chạy", Pause vô nghĩa.
            // Đọc queue là BEST-EFFORT: không mở được thì vẫn phải in (trước đây ném ở đây là
            // không in gì cả mà vẫn trả Ok — nuốt mất job).
            // Server phải SỐNG suốt vòng lặp — PrintQueue lấy từ nó, dispose sớm thì
            // ActiveJobCount nuốt lỗi trả 0 → mỗi bản chờ mù 90s.
            System.Printing.LocalPrintServer? server = null;
            System.Printing.PrintQueue? q = null;
            try
            {
                server = new System.Printing.LocalPrintServer();
                q = server.GetPrintQueue(printerName);
            }
            catch (Exception) { /* không đọc được queue — vẫn in, chỉ không chờ */ }

            // Deadline cho CẢ job, co giãn theo số bản: mỗi bản thêm 60s (in 10 bản vẫn đủ thời gian),
            // nhưng chặn trần 15 phút để máy kẹt giấy không treo drain vô hạn.
            var deadline = DateTime.UtcNow.AddSeconds(Math.Min(90 + 60 * (copies - 1), 900));
            try
            {
                for (var copy = 0; copy < copies; copy++)
                {
                    ct.ThrowIfCancellationRequested();

                    // KHÔNG kiểm deadline ở đây: chỉ nhánh "máy kẹt thật" (TimedOut) mới được báo lỗi.
                    // "Không thấy job" (WSD/mạng) là chuyện bình thường — báo lỗi ở đây sẽ chặn oan
                    // job vốn đã in đúng (bug bị review bắt ở vòng 3).

                    int baseline = q is null ? 0 : ActiveJobCount(q);   // baseline TRƯỚC printto = biết job nào là của mình

                    var proc = Process.Start(psi);
                    if (proc is null)
                        return Task.FromResult(Result<bool>.Fail(spawned.Count > 0
                            // ĐÃ gửi ≥1 bản → không được để chuỗi engine chạy tiếp (in lại cả file).
                            ? new PrintError
                            {
                                Code = ErrorCodes.EngineTimeout,
                                Category = PrintErrorCategory.System,
                                Message = $"Đã gửi {spawned.Count}/{copies} bản của {job.FileName} rồi không khởi động được lệnh in tiếp.",
                                Hint = "Kiểm tra hàng đợi máy in rồi in lại các bản còn thiếu.",
                            }
                            : new PrintError
                            {
                                Code = ErrorCodes.SpoolerFailed,
                                Category = PrintErrorCategory.Printer,
                                Message = $"Không khởi động được lệnh in tới \"{printerName}\".",
                                Hint = "Kiểm tra máy in có tồn tại và app đọc file có hoạt động."
                            }));
                    spawned.Add(proc);

                    // Chờ CẢ bản cuối: DrainLoopAsync in tuần tự từng FILE, nên bản cuối của file này
                    // phải xong trước khi file kế được đẩy (copies=1 là đường phổ biến nhất — break ở đây
                    // làm lô in dồn cùng lúc, đúng lỗi file này sinh ra để tránh).
                    var wait = q is null
                        ? PrintWaitResult.NotSeen
                        : WaitForPrintCompletion(q, baseline, ct, deadline);

                    if (wait == PrintWaitResult.TimedOut)
                        return Task.FromResult(Result<bool>.Fail(new PrintError
                        {
                            Code = ErrorCodes.EngineTimeout,
                            Category = PrintErrorCategory.System,
                            Message = $"In {job.FileName} quá lâu — đã bắt đầu {spawned.Count}/{copies} bản rồi dừng.",
                            Hint = "Kiểm tra hàng đợi máy in (kẹt giấy/hết mực/offline) rồi in lại các bản còn thiếu.",
                        }));

                    if (wait == PrintWaitResult.NotSeen && copy < copies - 1)
                        // Không đọc được queue (máy mạng/WSD) hoặc handler không để lại job trong spooler
                        // → KHÔNG có gì bảo đảm bản trước đã nhả file. Nghỉ một nhịp để handler bàn giao
                        // xong, tránh N lệnh printto đè nhau mở cùng 1 file (Word/Excel single-instance
                        // → chỉ 1 bản thật + N-1 process mồ côi).
                        ct.WaitHandle.WaitOne(1500);   // cancel-aware (Sleep sẽ chặn nút Hủy tới 1.5s)
                    else if (wait == PrintWaitResult.NotSeen)
                        // Bản CUỐI mà không thấy job trong spooler: handler có thể CHƯA kịp mở file.
                        // Người gọi (engine render) xoá thư mục tạm ngay khi method này trả về → handler
                        // mở file đã bị xoá (job Done, không ra giấy). Chờ một nhịp để handler đọc xong file.
                        ct.WaitHandle.WaitOne(HandlerGraceMs);
                }
            }
            catch (OperationCanceledException)
            {
                // PHẢI kill Ở ĐÂY: `finally` bên dưới Dispose các Process, sau đó object không còn
                // liên kết → HasExited/Kill ném InvalidOperationException và process in vẫn sống.
                foreach (var p in spawned) CleanupSpawnedProc(p);
                throw;
            }
            finally
            {
                foreach (var p in spawned) CleanupSpawnedProc(p);
                try { q?.Dispose(); } catch { }
                try { server?.Dispose(); } catch { }
            }

            if (job.PageCount <= 0) job.PageCount = 1; // shell không biết số trang — giữ giá trị đã probe nếu có
            return Task.FromResult(Result<bool>.Ok(true));
        }
        catch (OperationCanceledException)
        {
            // CANCEL (user bấm Cancel) → RETHROW để OCE lan tới PrintQueue.DrainLoopAsync
            // → job chuyển Cancelled (KHÔNG Error, KHÔNG retry). Process printto đã được dọn
            // ở catch lồng bên trong vòng lặp (trước khi finally Dispose chúng).
            throw;
        }
        catch (Exception ex)
        {
            // Lỗi giữa chừng (đã gửi ≥1 bản) → EngineTimeout: nằm trong break-list của PrintQueue nên
            // chuỗi engine DỪNG, không in lại cả file (tốn giấy thật).
            return Task.FromResult(Result<bool>.Fail(spawned.Count > 0
                ? new PrintError
                {
                    Code = ErrorCodes.EngineTimeout,
                    Category = PrintErrorCategory.System,
                    Message = $"Lỗi khi in {job.FileName} sau {spawned.Count}/{copies} bản.",
                    Hint = "Kiểm tra hàng đợi máy in rồi in lại các bản còn thiếu.",
                    Detail = ex.ToString(),
                }
                : new PrintError
                {
                    Code = ErrorCodes.SpoolerFailed,
                    Category = PrintErrorCategory.Printer,
                    Message = $"Lỗi khi in {job.FileName}.",
                    Hint = "Có thể máy in không tồn tại. Kiểm tra máy in đã chọn còn hoạt động.",
                    Detail = ex.ToString(),
                }));
        }
    }

    /// <summary>Ghi log debug vào %TEMP%\printonator-office.log (không bao giờ ném).</summary>
    private static void Log(string msg)
    {
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "printonator-office.log"),
                $"{DateTimeOffset.Now:O} {msg}\n");
        }
        catch { }
    }

    /// <summary>Lấy tên máy in mặc định Windows (fallback khi chưa chọn). Trả null nếu không đọc được —
    /// caller phải báo lỗi rõ (KHÔNG hardcode "Microsoft Print to PDF" — sẽ in nhầm ra PDF).</summary>
    internal static string? GetDefaultPrinterName()
    {
        try
        {
            var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\windows NT\CurrentVersion\Windows");
            var val = key?.GetValue("Device")?.ToString();
            if (!string.IsNullOrEmpty(val))
            {
                var comma = val.IndexOf(',');
                return comma > 0 ? val[..comma] : val;
            }
        }
        catch { }
        return null;
    }

    /// <summary>Kết quả chờ 1 bản in — phân biệt "xong thật" với "không thấy job" (cần nghỉ nhịp)
    /// và "hết giờ khi job còn kẹt" (phải dừng, không đẩy thêm bản).</summary>
    private enum PrintWaitResult { Completed, NotSeen, TimedOut }

    /// <summary>Chờ job in vừa đẩy (sau printto) HOÀN TẤT trên máy in — in LẦN LƯỢT từng file (như Print
    /// Conductor), không chồng đống job lên máy. Poll spooler queue; baseline = job đang chạy TRƯỚC printto.</summary>
    private static PrintWaitResult WaitForPrintCompletion(
        System.Printing.PrintQueue q, int baseline, CancellationToken ct, DateTime deadline)
    {
        try
        {
            var jobSeen = false;
            while (DateTime.UtcNow < deadline)
            {
                var active = ActiveJobCount(q);
                if (active > baseline) jobSeen = true;
                if (jobSeen && active <= baseline) return PrintWaitResult.Completed;   // job mới đã in xong
                ct.ThrowIfCancellationRequested();                 // cancel giữa mỗi poll → OCE rethrow
                System.Threading.Thread.Sleep(300);
            }
            // Hết giờ: job CÓ xuất hiện mà chưa rời queue = máy kẹt → dừng.
            // Không thấy job nào = máy không báo (WSD/mạng) → coi như đã đẩy, chỉ cần nghỉ nhịp.
            return jobSeen ? PrintWaitResult.TimedOut : PrintWaitResult.NotSeen;
        }
        catch (OperationCanceledException)
        {
            throw;   // CANCEL → rethrow để PrintAsync dọn process + DrainLoopAsync chuyển Cancelled
        }
        catch { return PrintWaitResult.Completed; /* máy in lỗi/lỗi đọc queue — không chờ (best-effort) */ }
    }

    /// <summary>Dọn 1 process spawn bởi printto: kill nếu chưa exit, sau đó Dispose an toàn (không ném InvalidOperationException khi process vẫn chạy).</summary>
    private static void CleanupSpawnedProc(Process? proc)
    {
        if (proc is null) return;
        try
        {
            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                proc.WaitForExit(3000);
            }
        }
        catch { /* process có thể đã bị kernel dọn, bỏ qua */ }
        finally
        {
            try { proc.Dispose(); } catch { }
        }
    }

    private static int ActiveJobCount(System.Printing.PrintQueue q)
    {
        try
        {
            var jobs = q.GetPrintJobInfoCollection();
            var active = 0;
            foreach (var j in jobs)
                if (j.JobStatus is not (System.Printing.PrintJobStatus.Completed or System.Printing.PrintJobStatus.Deleted))
                    active++;
            return active;
        }
        catch { return 0; }
    }

    /// <summary>Kiểm tra tên máy in chỉ chứa ký tự an toàn cho ShellExecute: chữ (kể cả tiếng Việt),
    /// số, khoảng trắng, . - _ ( ) # @ , ' — đủ cho tên máy in thật, chặn &amp; | ; $ ` " \ ngoặc nhọn.</summary>
    /// <summary>PageRange rỗng/"All" = in cả file. Dùng chung cho mọi chỗ cần hỏi "range có ý nghĩa không".</summary>
    private static bool IsWholeDocument(string? pageRange)
        => string.IsNullOrWhiteSpace(pageRange)
           || pageRange.Trim().Equals("All", StringComparison.OrdinalIgnoreCase);

    private static bool ValidPrinterName(string? name)
        => !string.IsNullOrWhiteSpace(name) && Regex.IsMatch(name, @"^[\p{L}\p{N}\s.\-_()#@,']+$");
}