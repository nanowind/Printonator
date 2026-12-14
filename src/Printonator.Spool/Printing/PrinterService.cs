using System.Collections.ObjectModel;
using System.Printing;
using Printonator.Core.Models;

namespace Printonator.Spool.Printing;

/// <summary>
/// Đọc danh sách máy in thật qua Windows Print Spooler:
/// LocalPrintServer.GetPrintQueues + GetPrintCapabilities (khổ giấy, duplex, màu, khay).
/// Không nuốt lỗi — lỗi nặng trả Result.Fail(PrintError), máy lỗi nhẹ ghi StatusDetail.
/// </summary>
public sealed class PrinterService
{
    /// <summary>StatusDetail khi máy in không phản hồi trong hạn chờ — UI dùng để nhận diện & báo "bị chặn".</summary>
    public const string TimeoutStatusDetail = "Không phản hồi (quá thời gian chờ — có thể bị firewall chặn)";

    /// <summary>Liệt kê máy in kèm trạng thái + khả năng đầy đủ.</summary>
    public Result<List<PrinterInfo>> ListPrinters()
    {
        var printers = new List<PrinterInfo>();
        string? defaultName = null;
        try
        {
            using var server = new LocalPrintServer();
            defaultName = SafeQueueName(server.DefaultPrintQueue);
            // Chỉ lấy TÊN máy in trên thread enum (rẻ — không gọi driver/device). MỖI máy được MỞ
            // FRESH trên worker thread của nó. QUAN TRỌNG: PrintQueue/GetPrintCapabilities có THREAD
            // AFFINITY — dùng PrintQueue từ thread KHÁC với thread tạo nó sẽ ném lỗi trên MỌI máy
            // (regression v0.1.3: chuyển Describe sang Task.Run nhưng vẫn dùng PrintQueue cũ của enum).
            var names = new List<string>();
            foreach (var q in server.GetPrintQueues())
            {
                var n = SafeName(q);
                if (!string.IsNullOrWhiteSpace(n)) names.Add(n);
            }

            // Budget TỔNG cho cả scan: máy in MẠNG bị firewall (vd Avast) chặn có thể treo mở queue
            // vô hạn — không để 1 máy làm đứng cả danh sách. Mỗi máy chạy watchdog 4s; hết budget 15s
            // → hủy toàn bộ, trả danh sách đã quét được.
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            foreach (var name in names)
            {
                try
                {
                    // Mở LocalPrintServer + PrintQueue MỚI trên CHÍNH worker thread → đúng thread
                    // affinity. DescribeFresh không bao giờ ném → watchdog treo thì thread bị bỏ rơi
                    // nhưng không fault (tránh unobserved task exception) và không đụng state chung.
                    var task = Task.Run(() => DescribeFresh(name, defaultName));
                    printers.Add(task.WaitAsync(TimeSpan.FromSeconds(4), budget.Token).GetAwaiter().GetResult());
                }
                catch (OperationCanceledException)
                {
                    break; // hết budget — trả danh sách đã quét được
                }
                catch (TimeoutException)
                {
                    // Máy không phản hồi trong 4s (firewall chặn / offline) → VẪN hiện để user thấy
                    // + bấm Retry; không nuốt im (quy ước "mỗi máy hiện rõ, không nuốt lỗi").
                    printers.Add(new PrinterInfo
                    {
                        Name = name,
                        IsAvailable = false,
                        StatusDetail = TimeoutStatusDetail,
                    });
                }
                catch (Exception ex)
                {
                    // Một máy lỗi không được làm chết cả danh sách — nhưng vẫn báo lỗi rõ trên máy đó
                    printers.Add(new PrinterInfo
                    {
                        Name = name,
                        IsAvailable = false,
                        StatusDetail = $"Lỗi đọc thông tin: {ex.Message}",
                    });
                }
            }
        }
        catch (Exception ex)
        {
            return Result<List<PrinterInfo>>.Fail(new PrintError
            {
                Code = ErrorCodes.PrinterNotFound,
                Category = PrintErrorCategory.Printer,
                Message = "Không đọc được danh sách máy in từ Windows Spooler.",
                Hint = "Kiểm tra dịch vụ Print Spooler đang chạy (services.msc → Print Spooler).",
                Detail = ex.ToString(),
            });
        }
        return Result<List<PrinterInfo>>.Ok(printers);
    }

    /// <summary>Máy in mặc định Windows có phải máy ảo (PDF/XPS/OneNote...) không?
    /// Watch folder dùng để chặn LOOP: auto-in qua máy ảo sẽ xuất PDF ngay trong folder watch → watcher
    /// kích hoạt → tự in → vô hạn. Watch folder KHÔNG được auto-in khi default printer là ảo.</summary>
    public static bool IsDefaultPrinterVirtual()
    {
        try
        {
            var def = SpoolPrintEngine.GetDefaultPrinterName();
            return !string.IsNullOrWhiteSpace(def) && IsVirtualPrinter(def);
        }
        catch { return false; }
    }

    /// <summary>Trạng thái 1 máy in — dùng để hiện dấu chấm xanh/đỏ trong UI và cho MCP.</summary>
    public Result<PrinterInfo> GetPrinter(string name)
    {
        var list = ListPrinters();
        if (!list.IsSuccess) return Result<PrinterInfo>.Fail(list.Error!);
        var found = list.Value!.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return found is null
            ? Result<PrinterInfo>.Fail(new PrintError
            {
                Code = ErrorCodes.PrinterNotFound,
                Category = PrintErrorCategory.Printer,
                Message = $"Không tìm thấy máy in \"{name}\".",
                Hint = "Bấm Scan printers để nạp lại danh sách máy in hiện có.",
            })
            : Result<PrinterInfo>.Ok(found);
    }

    private static string? SafeName(PrintQueue q)
    {
        try { return q.Name; } catch { return null; }
    }

    private static string? SafeQueueName(PrintQueue? q)
    {
        try { return q?.Name; } catch { return null; }
    }

    private static PrinterInfo Describe(PrintQueue q, string? defaultName)
    {
        var caps = q.GetPrintCapabilities();
        var status = TryGetStatus(q);
        var available = string.IsNullOrEmpty(status);
        var trays = Trays(caps.InputBinCapability);
        // Phân loại máy ảo/vật lý bằng PORT THẬT (q.QueuePort — metadata, không gọi driver) rồi CACHE
        // lại: PdfOutputPath đọc cache khi in (chạy trên UI thread — gọi spooler lúc in = đơ UI/hang mạng).
        var isVirtual = ClassifyVirtual(q.Name, SafePort(q));
        VirtualByPort[q.Name] = isVirtual;

        return new PrinterInfo
        {
            Name = q.Name,
            IsAvailable = available,
            IsDefault = !string.IsNullOrEmpty(defaultName)
                       && q.Name.Equals(defaultName, StringComparison.OrdinalIgnoreCase),
            StatusDetail = status,
            // Rỗng = driver KHÔNG báo khả năng (không phải "không hỗ trợ") → Unknown, để UI không ẩn nhầm option.
            // Phần tử Unknown = driver báo 1 option lạ (private/non-standard) → cũng là "CHƯA ĐỌC ĐƯỢC",
            // KHÔNG phải "không hỗ trợ": driver màu bằng option riêng trả đúng { OutputColor.Unknown } thôi.
            // ĐỪNG "dọn gọn" nhánh này đi — bỏ nó là UI ẩn nhầm option của máy in thật sự hỗ trợ.
            DuplexSupport = MapDuplexSupport(caps.DuplexingCapability),
            ColorSupport = MapColorSupport(caps.OutputColorCapability),
            SupportedPaperSizes = PaperNames(caps.PageMediaSizeCapability),
            TrayInfo = trays.Length == 0 ? null : string.Join(", ", trays),
            Trays = trays,
            IsVirtual = isVirtual,
        };
    }

    /// <summary>Ánh xạ khả năng 2 mặt của driver sang 3 trạng thái UI. Tách khỏi <see cref="Describe"/>
    /// để test được không cần máy in thật: thứ tự nhánh là THỨ TỰ NGHĨA — rỗng hoặc có Unknown phải ra
    /// Unknown, không được rơi vào NotSupported (UI sẽ ẩn nhầm option của máy in hỗ trợ), nên không
    /// "dọn gọn" thành một biểu thức Contains.</summary>
    internal static CapabilitySupport MapDuplexSupport(ReadOnlyCollection<Duplexing>? caps)
        => caps is not { Count: > 0 }
            ? CapabilitySupport.Unknown
            : caps.Contains(Duplexing.TwoSidedLongEdge) || caps.Contains(Duplexing.TwoSidedShortEdge)
                ? CapabilitySupport.Supported
                : caps.Contains(Duplexing.Unknown)
                    ? CapabilitySupport.Unknown
                    : CapabilitySupport.NotSupported;

    /// <summary>Như <see cref="MapDuplexSupport"/> nhưng cho màu — cùng lý do thứ tự nhánh.</summary>
    internal static CapabilitySupport MapColorSupport(ReadOnlyCollection<OutputColor>? caps)
        => caps is not { Count: > 0 }
            ? CapabilitySupport.Unknown
            : caps.Contains(OutputColor.Color)
                ? CapabilitySupport.Supported
                : caps.Contains(OutputColor.Unknown)
                    ? CapabilitySupport.Unknown
                    : CapabilitySupport.NotSupported;

    /// <summary>Mở 1 máy in FRESH trên worker thread (đúng thread affinity của System.Printing) + describe.
    /// KHÔNG bao giờ ném — thread watchdog bị bỏ rơi sau timeout không được fault (tránh unobserved
    /// task exception). Trả placeholder riêng khi lỗi đọc.</summary>
    private static PrinterInfo DescribeFresh(string name, string? defaultName)
    {
        try
        {
            using var server = new LocalPrintServer();
            var q = server.GetPrintQueue(name);
            return Describe(q, defaultName);
        }
        catch (Exception ex)
        {
            return new PrinterInfo
            {
                Name = name,
                IsAvailable = false,
                StatusDetail = $"Lỗi đọc thông tin: {ex.Message}",
            };
        }
    }

    private static string? TryGetStatus(PrintQueue q)
    {
        try
        {
            if (q.IsOffline) return "Offline";
            if (q.IsNotAvailable) return "Không khả dụng";
            var s = q.QueueStatus;
            if (s.HasFlag(PrintQueueStatus.DoorOpen)) return "Cửa mở";
            if (s.HasFlag(PrintQueueStatus.NoToner)) return "Hết mực/toner";
            if (s.HasFlag(PrintQueueStatus.PaperOut) || s.HasFlag(PrintQueueStatus.PaperProblem)) return "Hết giấy/vấn đề giấy";
            if (s.HasFlag(PrintQueueStatus.PaperJam)) return "Kẹt giấy";
            if (s.HasFlag(PrintQueueStatus.Error)) return "Lỗi máy in";
            return null; // sẵn sàng
        }
        catch
        {
            return null;
        }
    }

    private static string[] PaperNames(IEnumerable<PageMediaSize>? sizes)
    {
        var names = new List<string>();
        if (sizes is null) return ["A4"];
        foreach (var ps in sizes)
        {
            if (ps.PageMediaSizeName is not { } name) continue; // kích thước tự do — bỏ qua
            var friendly = FriendlyPaperName(name);
            if (friendly is not null && !names.Contains(friendly)) names.Add(friendly);
        }
        if (names.Count == 0) names.Add("A4");
        return names.ToArray();
    }

    /// <summary>Tiền tố họ khổ chuẩn trong enum PageMediaSizeName — ĐÚNG tên thật
    /// ("NorthAmericaLetter", KHÔNG phải "NALetter": tiền tố "NA" không tồn tại nên bug cũ
    /// làm mọi khổ Mỹ bị bỏ → máy in Letter-only rơi về A4).</summary>
    private static readonly string[] StandardPaperPrefixes = ["ISO", "NorthAmerica", "JIS", "OtherMetric"];

    /// <summary>Enum PageMediaSizeName → tên hiển thị (ISOA4 → A4, NorthAmericaLetter → Letter...).</summary>
    private static string? FriendlyPaperName(PageMediaSizeName name)
    {
        var s = name.ToString(); // vd ISOA4, NorthAmericaLetter, JISB5...

        // Hậu tố "Rotated" = CÙNG khổ, chỉ khác chiều giấy → bỏ (PaperNames Distinct tự gộp bản trùng).
        if (s.EndsWith("Rotated", StringComparison.Ordinal))
            s = s[..^"Rotated".Length];

        foreach (var prefix in StandardPaperPrefixes)
            if (s.StartsWith(prefix, StringComparison.Ordinal))
                return s[prefix.Length..]; // A4, Letter, Legal, Tabloid, DLEnvelope...

        return s.Length <= 5 ? s : null; // quá dài/custom → không hiện
    }

    /// <summary>
    /// Danh sách khay giấy (tên thân thiện tiếng Việt khi biết, ngược lại tên enum).
    /// Dùng cho UI chọn "Paper source" và cho MCP list_printers.
    /// </summary>
    private static string[] Trays(IEnumerable<InputBin>? bins)
    {
        if (bins is null) return [];
        return bins
            .Select(FriendlyTrayName)
            .Where(t => !string.IsNullOrEmpty(t))
            .Distinct()
            .ToArray();
    }

    /// <summary>InputBin → tên hiển thị (chỉ có 6 giá trị trong System.Printing .NET Core).</summary>
    internal static string FriendlyTrayName(InputBin bin) => bin switch
    {
        InputBin.AutoSelect => "Tự chọn (Auto Select)",
        InputBin.AutoSheetFeeder => "Nạp tự động (ASF)",
        InputBin.Cassette => "Khay cassette",
        InputBin.Tractor => "Tractor (giấy liên tục)",
        InputBin.Manual => "Nạp tay (Manual)",
        InputBin.Unknown => "",
        _ => bin.ToString(),
    };

    // Cache phân loại máy ảo/vật lý theo PORT — điền lúc scan (Describe), đọc lúc in (PdfOutputPath).
    // PdfOutputPath chạy trên UI THREAD (trước await đầu trong BrowserPrintEngine) → KHÔNG được gọi
    // spooler ở đó (đơ UI / hang như lỗi Avast). Miss cache → heuristic tên (không gọi spooler).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> VirtualByPort
        = new(System.StringComparer.OrdinalIgnoreCase);

    /// <summary>Máy in ảo (PDF/XPS/OneNote/Fax/Adobe)? — cache lúc scan (port thật) trước; miss → heuristic tên.</summary>
    internal static bool IsVirtualPrinter(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (VirtualByPort.TryGetValue(name, out var v)) return v;
        return NameLooksVirtual(name);
    }

    private static bool NameLooksVirtual(string name)
    {
        var n = name.ToLowerInvariant();
        return n.Contains("pdf") || n.Contains("xps") || n.Contains("onenote")
            || n.Contains("fax") || n.Contains("adobe");
    }

    private static string? SafePort(PrintQueue q)
    {
        try { return q.QueuePort?.Name; } catch { return null; }
    }

    /// <summary>Phân loại máy ảo/vật lý bằng PORT (lúc scan — PrintQueue đã mở, không tốn spooler thêm).
    /// Port VẬT LÝ rõ (USB/IP/WSD/LPT/COM/UNC/JetDirect Ne) → false dù tên chứa "pdf"/"fax" (tránh
    /// false-positive → máy vật lý bị in ra PDF — bug chính). Port ẢO rõ (PORTPROMPT/FILE/SHRFAX/NAPSPORT/
    /// nul/Documents) → true. Port lạ/không đọc được → giữ heuristic tên (KHÔNG ép physical — tránh làm
    /// OneNote/Adobe/PDF-XChange thành máy vật lý → mất tính năng xuất PDF).</summary>
    internal static bool ClassifyVirtual(string name, string? port)
    {
        if (string.IsNullOrWhiteSpace(port)) return NameLooksVirtual(name);
        var p = port.ToLowerInvariant();
        if (p.StartsWith("usb") || p.StartsWith("ip_") || p.StartsWith("wsd-")
            || p.StartsWith("lpt") || p.StartsWith("com") || p.StartsWith("\\\\")
            || (p.StartsWith("ne") && p.Length <= 7))
            return false; // port máy VẬT LÝ (JetDirect Ne0x:, USB, IP_, WSD, LPT, COM, UNC)
        if (p.StartsWith("portprompt") || p.StartsWith("file:") || p.StartsWith("shrfax")
            || p.StartsWith("napsport") || p.StartsWith("nul:") || p.StartsWith("documents\\"))
            return true; // port in-ra-FILE (PDF/XPS/Fax/OneNote/Adobe)
        return NameLooksVirtual(name); // port lạ (PDF-XChange/AnyDesk custom) → giữ heuristic tên
    }

    /// <summary>
    /// Máy in ẢO (PDF/XPS...) → đường dẫn xuất PDF cạnh file gốc (cùng tên, đổi .pdf), để engine
    /// KHÔNG đẩy vào spooler PDF printer (mở hộp "Save As" vô hình → "báo xong không ra file") mà
    /// lưu thẳng file xuất. Máy vật lý → null (in bình thường).
    /// LƯU Ý: file gốc đã là .pdf → thêm "_printonator" vào tên (tránh copy chính nó lỗi SPOOLER_FAILED).
    /// </summary>
    internal static string? PdfOutputPath(PrintJob job)
        => PdfOutputPath(job.Config.PrinterName, job.FilePath);

    /// <summary>Overload nhận tên máy in ĐÃ RESOLVE (sentinel "mặc định" → tên thật) — dùng khi caller
    /// đã resolve trước (OfficeComPrintEngine.PdfOutputArgs) để máy ảo vẫn được nhận diện đúng.</summary>
    internal static string? PdfOutputPath(string? printerName, string filePath)
    {
        if (string.IsNullOrWhiteSpace(printerName) || !IsVirtualPrinter(printerName)) return null;
        var dir = System.IO.Path.GetDirectoryName(filePath) ?? System.IO.Path.GetTempPath();
        var name = System.IO.Path.GetFileNameWithoutExtension(filePath) ?? "printonator";
        // File đã là .pdf → thêm "_printonator" để tránh copy trùng file gốc.
        var ext = System.IO.Path.GetExtension(filePath) ?? "";
        var suffix = ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? "_printonator" : "";
        return System.IO.Path.Combine(dir, name + suffix + ".pdf");
    }
}