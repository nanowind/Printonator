using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using System.Text.Json;
using Printonator.Core;
using Printonator.Core.Models;
using Printonator.Core.Persistence;
using Printonator.Spool.Printing;
using Printonator.UI.Localization;

namespace Printonator.UI;

public partial class MainWindow : Window
{
    private readonly PrintQueue _queue = new();

    private string? _sortColumn;
    private bool _sortDescending;
    private int _printerScanGeneration;   // scan cũ về sau không được ghi đè kết quả scan mới
    private Popup? _openPagePopup;        // popup Pages đang mở — đóng bằng field (không duyệt container grouped)
    // ===== Trang bìa (thuộc tính cấp LÔ — xem SyncCoverState) =====
    private bool _coverEnabled = true;    // mặc định BẬT khi lô có >= 2 file
    private bool _coverUserSet;           // user đã chủ động bỏ tick chưa (bỏ tick = tôn trọng, không tự bật lại)

    // ===== Refactor T0.1: batch orchestration + footer/banner/toast tách sang class riêng =====
    private readonly PrintBatchOrchestrator _orchestrator;
    private readonly FooterController _footer;

    private readonly CancellationTokenSource _lifeCts = new();   // vòng đời MainWindow — huỷ task nền khi đóng

    /// <summary>Theo dõi thư mục (T2.6) — null nếu khởi tạo watcher bị lỗi/bỏ qua.</summary>
    private WatchFolderService? _watchService;

    /// <summary>Danh sách thông báo hiển thị trong bell. Badge = số thông báo chưa đọc.</summary>
    public ObservableCollection<AppNotification> Notifications { get; } = new();

    /// <summary>Item 0 của Printers = "Theo máy thanh công cụ" (job không có máy in riêng).</summary>
    private static readonly PrinterInfo ToolbarDefaultPrinter = new()
    {
        Name = L10n.S(Keys.Main.PrinterToolbarDefault),
        IsVirtual = true,
    };

    /// <summary>Máy in cho cột per-file: item 0 = "Theo máy thanh công cụ", sau đó là máy in thật.</summary>
    public ObservableCollection<PrinterInfo> Printers { get; } = new() { ToolbarDefaultPrinter };

    /// <summary>Item hiển thị cho TOOLBAR combo (riêng biệt với Printers — Printers dùng cho cột per-file,
    /// không được trộn lệnh ⚙🖨🔄 vào đó). = "Theo máy" + các máy in + 3 lệnh cuối.</summary>
    private readonly ObservableCollection<PrinterInfo> _toolbarPrinters = new();

    /// <summary>Cấu hình mặc định cho FILE MỚI (thay thế bảng Paper setup cũ) — áp khi thêm file.</summary>
    private readonly PrintConfig _defaultConfig = new();

    public ObservableCollection<PrintJob> Jobs => _queue.Jobs;

    /// <summary>Máy in đang chọn (PrinterInfo đầy đủ trạng thái/khả năng) — combo bind TwoWay.
    /// Dùng DependencyProperty để binding từ XAML cập nhật đúng khi code-set.</summary>
    public static readonly DependencyProperty SelectedPrinterProperty =
        DependencyProperty.Register(nameof(SelectedPrinter), typeof(PrinterInfo), typeof(MainWindow),
            new PropertyMetadata(null));

    public PrinterInfo? SelectedPrinter
    {
        get => (PrinterInfo?)GetValue(SelectedPrinterProperty);
        set => SetValue(SelectedPrinterProperty, value);
    }

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;

        // ===== Chế độ Lite (mặc định): ẩn tính năng Phase 2 khỏi UI =====
        if (!ModeResolver.IsFull)
        {
            // Cột máy in per-file (header + nội dung): collapse cột thật sự để hàng đợi dùng lại
            // khoảng trống (Width=0 sẽ khiến TextBlock ColPrinter + combo per-file tự ẩn theo cột).
            ColPrinterWidth.Width = new GridLength(0);
            ColPrinterSpacer.Width = new GridLength(0);
            ColPrinter.Visibility = Visibility.Collapsed;   // double safety — cột đã rộng 0
            // Nút "Theo dõi" (Watch folder) — không hiện ở chế độ Lite.
            WatchFoldersBtn.Visibility = Visibility.Collapsed;
        }

        // ===== Refactor T0.1: batch orchestration + footer/banner/toast tách sang class riêng =====
        _footer = new FooterController(
            FooterStats, FooterProgress, ProgressText, TaskbarInfo, PrintMainBtn,
            EmptyState, SearchBox,
            Toast, ToastText,
            ErrorBanner, ErrorBannerText, RetryBtn, ErrorBannerIcon,
            BellBadge, BellBadgeBorder, NotifEmptyText,
            Notifications, _queue,
            () => JobList.SelectedItems,
            () => JobList.SelectedItems.Count)
        {
            SyncSelectAllStateCallback = SyncSelectAllState,
        };
        _footer.UpdateNotificationBadge();

        _orchestrator = new PrintBatchOrchestrator(_queue, Dispatcher, () => SelectedPrinter, this);
        _orchestrator.AllCompleted += OnAllCompleted;
        _orchestrator.BatchStopped += OnBatchStopped;
        _orchestrator.ToastRequested += ShowToast;
        _orchestrator.BannerRequested += ShowBanner;
        _orchestrator.FooterUpdated += () => { UpdateFooter(); SyncCoverState(); };
        _orchestrator.PreparingChanged += OnPreparingChanged;
        _orchestrator.RefreshRequested += () => JobList.Items.Refresh();
        // Nguồn thêm/xóa job duy nhất là _queue.Jobs (AddFiles, CtxRemove, watcher, popup "In xong") —
        // bám CollectionChanged để cờ bìa + dòng bìa luôn khớp số file, khỏi sót đường nào.
        Jobs.CollectionChanged += OnJobsCollectionChanged;

        BellBadgeBorder.Visibility = Visibility.Collapsed;
        Notifications.CollectionChanged += OnNotificationsCollectionChanged;
        JobList.SelectionChanged += OnSelectionChanged;
        _queue.JobStateChanged += OnJobStateChanged;

        UpdatePresetButton();   // nhãn nút Preset theo profile đang áp

        PrinterCombo.SelectionChanged += PrinterCombo_SelectionChanged;
        PreviewMouseLeftButtonDown += Window_PreviewMouseLeftButtonDown;   // bấm ngoài → đóng popup Pages
        // Chuyển sang app KHÁC (main window mất focus) → đóng popup (Popup là cửa sổ riêng, LUÔN nổi trên
        // mọi app nếu không đóng — user chuyển app vẫn thấy panel, khó chịu).
        Deactivated += (_, _) => { if (_openPagePopup is { IsOpen: true }) _openPagePopup.IsOpen = false; };
        Closed += (_, _) =>
        {
            try { QueueStore.Save(_queue.Jobs); }
            catch { /* Đóng app: lưu lỗi (disk full, file bị khóa...) không đáng để phá shutdown — cleanup dưới vẫn phải chạy */ }
            try { if (_watchService is not null) WatchFolderService.SaveConfig(WatchFolderService.FilePath, new WatchFolderService.WatchConfig { Folder = _watchService.Folder, Enabled = _watchService.IsConfigured }); }
            catch { /* lưu watch config lỗi — không đáng phá shutdown */ }
            Jobs.CollectionChanged -= OnJobsCollectionChanged;
            Notifications.CollectionChanged -= OnNotificationsCollectionChanged;
            JobList.SelectionChanged -= OnSelectionChanged;
            _queue.JobStateChanged -= OnJobStateChanged;
            PrinterCombo.SelectionChanged -= PrinterCombo_SelectionChanged;
            _watchService?.Dispose();
            _lifeCts.Cancel();
            _queue.Dispose();
            CleanupOrphanPrintProcesses();   // đóng app là dọn triệt để — mọi engine để lại gì thì gom lại
        };
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Paste, PasteFromClipboard_Executed));
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Delete, DeleteSelection_Executed));

        // Nhóm hiển thị theo thư mục chứa file: main row = folder cha, sub rows = file con
        var grouped = CollectionViewSource.GetDefaultView(Jobs);
        grouped.GroupDescriptions.Add(new PropertyGroupDescription(nameof(PrintJob.FolderGroup)));

        Loaded += (_, _) =>
        {
            // Khớp cửa sổ vào vùng làm việc (trừ taskbar) — tránh mở lệch/che taskbar/no thể kéo-đóng
            // nhất là trên màn hình nhỏ (vd 1366x768) khi cửa sổ 1320x860 lớn hơn work-area.
            var work = System.Windows.SystemParameters.WorkArea;
            if (Height > work.Height) Height = work.Height;
            if (Width > work.Width) Width = work.Width;

            // Đảm bảo vị trí nằm TRONG vùng làm việc (phòng khi CenterScreen đặt ra ngoài do multi-monitor
            // / DPI). Nếu lệch, ép lại giữa vùng làm việc.
            if (Left < work.Left || Left + Width > work.Left + work.Width ||
                Top < work.Top || Top + Height > work.Top + work.Height)
            {
                Left = work.Left + (work.Width - Width) / 2;
                Top = work.Top + (work.Height - Height) / 2;
            }
        };
        Loaded += async (_, _) => await InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        // Engine ưu tiên — single source of truth trong EngineRegistry (đã gồm SpoolPrintEngine).
        // KHÔNG đăng ký thêm SpoolPrintEngine ở đây: bản trùng làm chuỗi fallback chạy lại shell
        // lần hai → in trùng cả file khi engine trước lỗi giữa chừng.
        EngineRegistry.RegisterAll(_queue);
        RestorePendingJobs();
        LoadPrinters();
        _queue.MaxRetries = 2;
        InitWatchFolders();   // T2.6: theo dõi thư mục lưu từ lần chạy trước
        _ = CheckForUpdatesSilentAsync();   // kiểm tra bản mới nền khi app mở — thông báo vào bell nếu có
        SeedTestFilesIfRequested();         // test hook PRINTONATOR_TEST_SEED — seed hàng đợi tất định
        SeedTestApprovalIfRequested();      // test hook PRINTONATOR_TEST_APPROVAL=1 — chỉ khi env set, không ảnh hưởng production
        UpdateApprovalBar();                // trạng thái duyệt ban đầu (job Mcp khôi phục / test seed)
        await Task.CompletedTask;
    }

    /// <summary>T2.6: khởi tạo theo dõi thư mục — nạp cấu hình watch.json, mở watcher cho từng thư mục.</summary>
    private void InitWatchFolders()
    {
        try
        {
            WatchFolderService.MigrateIfNeeded();
            var cfg = WatchFolderService.LoadConfig();
            if (cfg is null || string.IsNullOrWhiteSpace(cfg.Folder) || !cfg.Enabled) { /* không có gì để watch */ }
            _watchService = new WatchFolderService(_queue, Dispatcher, _lifeCts.Token);
            _watchService.Toast = ShowToast;
            if (cfg is not null && !string.IsNullOrWhiteSpace(cfg.Folder) && cfg.Enabled)
                _watchService.StartWatch(cfg.Folder);
        }
        catch { _watchService = null; }
    }

    /// <summary>
    /// Test hook: PRINTONATOR_TEST_SEED="path1;path2" → thêm đúng các file đó vào hàng đợi lúc khởi
    /// động (như user kéo thả). Dùng cho UI test: paste qua clipboard phụ thuộc focus/STA của test-host
    /// nên flaky; seed qua env là đường tất định, CHỈ chạy khi env set.
    /// </summary>
    private void SeedTestFilesIfRequested()
    {
        var raw = Environment.GetEnvironmentVariable("PRINTONATOR_TEST_SEED");
        if (string.IsNullOrWhiteSpace(raw)) return;
        var paths = raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                       .Where(File.Exists)
                       .ToList();
        if (paths.Count == 0) return;
        try { AddFiles(paths); }
        catch { /* test seed lỗi — bỏ qua, không làm hỏng app */ }
    }

    /// <summary>
    /// Test hook: PRINTONATOR_TEST_APPROVAL=1 → tạo 1 job Mcp giả (temp .txt) chờ duyệt để kiểm
    /// tra màn duyệt job AwaitingApproval. CHỈ chạy khi env set — production không bao giờ gọi.
    /// </summary>
    private void SeedTestApprovalIfRequested()
    {
        if (Environment.GetEnvironmentVariable("PRINTONATOR_TEST_APPROVAL") != "1") return;
        try
        {
            var path = Path.Combine(Path.GetTempPath(), $"printonator_test_approval_{Guid.NewGuid():N}.txt");
            File.WriteAllText(path, "Printonator test approval job — delete me.");
            var job = new PrintJob
            {
                FilePath = path,
                FileName = Path.GetFileName(path),
                Format = "TXT",
                Config = DefaultConfigFor(DefaultPaperFor("TXT")),
                Source = JobSource.Mcp,
            };
            _queue.AddForApproval(new[] { job });
        }
        catch { /* test seed lỗi (vd mất quyền temp) — bỏ qua, không làm hỏng app */ }
    }

    /// <summary>
    /// Khôi phục hàng đợi in từ lần chạy trước (queue.json). Lọc bỏ file không còn tồn tại.
    /// Job người dùng → AddOnly (Queued, chờ bấm in); job từ AI (MCP) → AddForApproval giữ trạng thái
    /// chờ duyệt (AwaitingApproval). Vì PrintJob.State không set được từ UI nên restore = tạo job MỚI.
    /// </summary>
    private void RestorePendingJobs()
    {
        var restored = QueueStore.Load();
        if (restored.Count == 0) return;

        var jobs = restored
            .Where(e => File.Exists(e.FilePath))   // lọc file không còn tồn tại
            .Select(e => new PrintJob
            {
                FilePath = e.FilePath,
                FileName = e.FileName,
                Format = e.Format,
                Config = e.Config,
                Source = e.Source,
                CreatedAt = e.CreatedAt,
                HasPerFilePrinter = e.HasPerFilePrinter,
            }).ToList();
        if (jobs.Count == 0) return;

        var approval = jobs.Where(j => j.Source == JobSource.Mcp).ToList();
        var rest = jobs.Except(approval).ToList();
        if (approval.Count > 0) _queue.AddForApproval(approval);
        if (rest.Count > 0) _queue.AddOnly(rest);
        UpdateFooter();
        ShowToast(L10n.F(Keys.Persist.RestoredToast, jobs.Count));
    }

    /// <summary>Chạy update check nền ngay khi mở app (không làm phiền nếu không có bản mới).</summary>
    private async Task CheckForUpdatesSilentAsync()
    {
        await Task.Run(async () =>
        {
            try
            {
                var info = await new UpdateChecker(CurrentVersion()).CheckAsync(CancellationToken.None);
                if (info is null) return; // không có bản mới — im lặng
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    AddNotification(NotificationKind.Update, L10n.F(Keys.Notify.UpdateAvailable, info.Version),
                        info.Name, act: () => PromptAndInstallUpdate(info));
                }));
            }
            catch { /* lỗi mạng — im lặng, không làm hỏng app */ }
        });
    }

    /// <summary>Phiên bản app hiện tại (đọc assembly).</summary>
    private static Version CurrentVersion()
        => System.Reflection.Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 1, 0);

    private void LoadPrinters()
    {
        // Chạy QUÉT MÁY IN NGOÀI UI thread — máy in MẠNG/LAN bị firewall (vd Avast) chặn có thể
        // làm GetPrintQueues/GetPrintCapabilities treo; chạy nền + timeout để UI không đứng hình.
        // MỌI kết cục (thành công / rỗng / timeout / lỗi) đều dispatch ApplyPrinterList — không bao
        // giờ để dropdown rỗng câm (lỗi cũ: catch rỗng → không banner, không retry, rỗng vĩnh viễn).
        var gen = ++_printerScanGeneration;
        _ = Task.Run(async () =>
        {
            try
            {
                var r = await Task.Run(() => new PrinterService().ListPrinters())
                                   .WaitAsync(TimeSpan.FromSeconds(20));   // backstop cho GetPrintQueues() tự treo
                DispatchApplyPrinterList(gen, r);
            }
            catch (TimeoutException)
            {
                DispatchApplyPrinterList(gen, null, MakePrinterScanError(null));
            }
            catch (Exception ex)
            {
                DispatchApplyPrinterList(gen, null, MakePrinterScanError(ex));
            }
        });
    }

    /// <summary>Dispatch kết quả scan lên UI thread (nếu scan còn mới — scan cũ không ghi đè).
    /// Rỗng = lỗi → banner + nút Retry, không để im.</summary>
    private void DispatchApplyPrinterList(int gen, Result<List<PrinterInfo>>? r, PrintError? err = null)
    {
        if (gen != _printerScanGeneration) return;                    // scan cũ bỏ qua — không ghi đè
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (r is not null && r.Value is { Count: > 0 })
                    ApplyPrinterList(r.Value, null);
                else
                    ApplyPrinterList(null, err ?? r?.Error ?? MakePrinterScanError(null));
            }));
        }
        catch { /* window đóng giữa chừng — bỏ qua */ }
    }

    private static PrintError MakePrinterScanError(Exception? ex) => new()
    {
        Code = ErrorCodes.SpoolerFailed,
        Category = PrintErrorCategory.Printer,
        Message = L10n.S(Keys.Banner.PrinterScanError),
        Hint = L10n.S(Keys.Banner.PrinterScanHint),
        Detail = ex?.Message ?? "",
    };

    /// <summary>Áp danh sách máy in lên combo (trên UI thread).
    /// Quan trọng: nếu scan thất bại / trả RỖNG (vd máy in mạng bị firewall chặn) →
    /// GIỮ danh sách máy in đã có sẵn, KHÔNG làm trống dropdown (như trước).</summary>
    private void ApplyPrinterList(List<PrinterInfo>? printers, PrintError? err)
    {
        if (printers is null || printers.Count == 0)
        {
            // Không scan được → giữ nguyên danh sách combo hiện tại; nếu có lỗi cụ thể thì báo nhẹ.
            if (err is not null && PrinterCombo.Items.Count == 0)
                ShowBanner(err.Code, err.Message, err.Hint);
            return;
        }
        Printers.Clear();
        Printers.Add(ToolbarDefaultPrinter);
        foreach (var p in printers) Printers.Add(p);

        // Toolbar combo: máy in thật + lệnh 🔄 scan cuối list (⚙🖨 giờ nằm inline từng hàng).
        _toolbarPrinters.Clear();
        foreach (var p in printers) _toolbarPrinters.Add(p);
        _toolbarPrinters.Add(CmdScanItem);
        PrinterCombo.ItemsSource = _toolbarPrinters;

        RefreshPerFileComboSelections();

        // Máy in bị treo / bị firewall chặn → vẫn hiện (mục "Không phản hồi…") + báo vàng để user biết
        // tại sao list thiếu máy, và có nút Retry (không để im như trước).
        var unresponsive = printers.Count(p =>
            !p.IsAvailable && p.StatusDetail?.StartsWith("Không phản hồi", StringComparison.Ordinal) == true);
        if (unresponsive > 0)
            ShowBanner(ErrorCodes.SpoolerFailed,
                L10n.F(Keys.Banner.PrinterUnresponsive, unresponsive),
                L10n.S(Keys.Banner.PrinterUnresponsiveHint));

        // GIỮ máy in user đã chọn (theo TÊN, dùng record MỚI trong list mới) — KHÔNG tự đổi máy khi rescan.
        // Lỗi cũ: rescan tự reset về máy default → thường là "Microsoft Print to PDF" → mọi job in ra PDF.
        var prevName = SelectedPrinter?.Name;
        var kept = prevName is null ? null
            : printers.FirstOrDefault(p => p.Name.Equals(prevName, StringComparison.OrdinalIgnoreCase));
        if (kept is not null)
        {
            SelectedPrinter = kept;
            PrinterCombo.SelectedItem = kept;
            UpdatePrinterDot();
            return;
        }

        // Auto-pick ưu tiên máy VẬT LÝ (tránh tự chọn "Microsoft Print to PDF" khi default offline).
        // Hệ toàn máy ảo vẫn chọn được nhờ fallback cuối.
        SelectedPrinter = printers.FirstOrDefault(p => p.IsDefault && p.IsAvailable && !p.IsVirtual)
                      ?? printers.FirstOrDefault(p => p.IsDefault && p.IsAvailable)
                      ?? printers.FirstOrDefault(p => p.IsDefault && !p.IsVirtual)
                      ?? printers.FirstOrDefault(p => p.IsDefault)
                      ?? printers.FirstOrDefault(p => p.IsAvailable && !p.IsVirtual)
                      ?? printers.FirstOrDefault(p => p.IsAvailable)
                      ?? printers.FirstOrDefault(p => !p.IsVirtual)
                      ?? printers.FirstOrDefault();
        if (SelectedPrinter is not null) PrinterCombo.SelectedItem = SelectedPrinter;
        UpdatePrinterDot();
        ShowPrinterReminder();
    }

    // Nhắc khi khởi động: hiện "Kiểm tra máy in ✓" cạnh hộp chọn — hiện ổn định, KHÔNG tự ẩn theo thời gian,
    // chỉ ẩn khi user bấm ✕ (cờ _printerReminderDismissed để không hiện lại trong phiên).
    private bool _printerReminderDismissed;
    private void ShowPrinterReminder()
    {
        if (PrinterReminder is null || _printerReminderDismissed) return;
        PrinterReminder.Visibility = System.Windows.Visibility.Visible;
        PrinterReminder.Opacity = 1;
    }

    private void PrinterReminderClose_Click(object sender, RoutedEventArgs e)
    {
        _printerReminderDismissed = true;
        if (PrinterReminder is not null) PrinterReminder.Visibility = System.Windows.Visibility.Collapsed;
    }

    /// <summary>Cập nhật nhãn nút Preset: hiển thị tên profile đang áp (nếu có), ngược lại tên mặc định.
    /// Gọi sau khi áp preset / đổi default config / mở app.</summary>
    private void UpdatePresetButton()
    {
        var name = _defaultConfig?.ProfileName;
        PresetBtn.Content = string.IsNullOrWhiteSpace(name)
            ? L10n.S(Keys.Main.ManagePresetsButton)
            : $"{L10n.S(Keys.Main.ManagePresetsButton)}: {name}";
    }

    // ===== Lệnh máy in gộp vào dropdown (giảm nút toolbar) — 1 mục ảo cuối list =====
    // Là PrinterInfo sentinel (cùng ObservableCollection → binding giữ nguyên); IsVirtual=true → ẩn ⚙🖨 inline.
    private static readonly PrinterInfo CmdScanItem = new()
    {
        Name = "🔄 Scan printers…",
        IsAvailable = true,
        IsVirtual = true,
        StatusDetail = "",
    };

    private void OnJobsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => SyncCoverState();

    private void OnNotificationsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateNotificationBadge();

    private void PrinterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var item = PrinterCombo.SelectedItem;

        // Mục lệnh 🔄 (sentinel) → chạy scan, rồi khôi phục máy đang chọn (không đổi SelectedPrinter).
        if (ReferenceEquals(item, CmdScanItem))
        {
            PrinterCombo.SelectedItem = SelectedPrinter;
            ScanPrinters_Click(this, new RoutedEventArgs());
        }
        else if (item is PrinterInfo p)
        {
            // Máy in THẬT (hoặc "Theo máy") → đây là lựa chọn của user → cập nhật SelectedPrinter.
            SelectedPrinter = ReferenceEquals(p, ToolbarDefaultPrinter) ? null : p;
            UpdatePrinterDot();
        }
        else
        {
            UpdatePrinterDot();
        }
    }

    private void UpdatePrinterDot()
    {
        if (PrinterStatusDot is null) return; // XAML chưa dựng xong

        var p = SelectedPrinter;
        if (p is null)
        {
            PrinterStatusDot.Fill = Brushes.Red;
            PrinterStatusDot.ToolTip = L10n.S(Keys.Main.PrinterStatusDotNoPrinter);
            return;
        }
        PrinterStatusDot.Fill = p.IsAvailable ? Brushes.Green : Brushes.Red;
        PrinterStatusDot.ToolTip = p.StatusDetail is null
            ? L10n.F(Keys.Main.PrinterStatusReady, p.Name)
            : L10n.F(Keys.Main.PrinterStatusWithDetail, p.Name, p.StatusDetail);
    }

    // ===== Cột máy in per-file (T2.3): chọn máy riêng cho từng job; item 0 = "Theo máy thanh công cụ" = không ghi đè =====

    /// <summary>User đổi máy in trên combo của 1 dòng: máy thật → HasPerFilePrinter; item "Theo máy thanh công cụ" → bỏ per-file.</summary>
    private void PrinterPerFile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox combo) return;
        if (_syncingPerFileCombo) return;   // set bằng code (row refresh) — KHÔNG phải user chọn
        if (combo.DataContext is not PrintJob job) return;
        if (combo.SelectedItem is not PrinterInfo sel) return; // null khi container khởi tạo / Printers chưa nạp — không đụng job

        if (ReferenceEquals(sel, ToolbarDefaultPrinter))
        {
            job.HasPerFilePrinter = false;
            job.Config.PrinterName = null;   // ApplySelectedPrinter sẽ áp máy thanh công cụ
        }
        else
        {
            job.Config.PrinterName = sel.Name;
            job.HasPerFilePrinter = true;
        }
    }

    /// <summary>Row mới được dựng → chọn đúng item theo trạng thái per-file của job (thay thế null → combo không bị trống).</summary>
    private void PrinterPerFile_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ComboBox combo) return;

        // Chế độ Lite: collapse cột máy in per-file CỦA ROW NÀY (cột 8 content + 9 spacer — grid của
        // ItemTemplate nằm trong namescope riêng nên phải xử lý theo từng row được dựng, giống PagesPopup).
        if (!ModeResolver.IsFull)
        {
            if (combo.Parent is Grid rowGrid && rowGrid.ColumnDefinitions.Count > 9)
            {
                rowGrid.ColumnDefinitions[8].Width = new GridLength(0);
                rowGrid.ColumnDefinitions[9].Width = new GridLength(0);
            }
            return; // combo đã ở cột rộng 0 — không cần chọn item
        }

        if (combo.DataContext is not PrintJob job) return;
        SelectComboForJob(combo, job);
    }

    /// <summary>Đang đồng bộ combo bằng CODE (không phải user bấm) — chặn SelectionChanged ghi đè Config.PrinterName.
    /// JobList.Items.Refresh() dựng lại row GIỮA LÚC IN → combo set lại item 0 → handler cũ xoá PrinterName
    /// thành null → engine rơi về máy mặc định Windows (bug: chọn Canon LBP151 lại in sang LBP242/243).</summary>
    private bool _syncingPerFileCombo;

    /// <summary>Đồng bộ ComboBox của 1 row về đúng lựa chọn per-file của job (khớp tên máy in, fallback item toolbar).</summary>
    private void SelectComboForJob(ComboBox combo, PrintJob job)
    {
        _syncingPerFileCombo = true;
        try
        {
            if (job.HasPerFilePrinter && job.Config.PrinterName is not null)
            {
                var match = combo.Items.OfType<PrinterInfo>()
                    .FirstOrDefault(p => !ReferenceEquals(p, ToolbarDefaultPrinter)
                        && p.Name.Equals(job.Config.PrinterName, StringComparison.OrdinalIgnoreCase));
                if (match is not null) { combo.SelectedItem = match; return; }
            }
            // Chưa có / mất máy → item 0 (Theo máy thanh công cụ). ItemsSource chưa nạp → WPF để null, Refresh sau sẽ sửa.
            // Handler bị chặn bởi _syncingPerFileCombo nên phải TỰ đồng bộ job: máy per-file đã bị gỡ/đổi tên
            // → bỏ per-file để ApplySelectedPrinter áp máy thanh công cụ (nếu không, job in vào máy không tồn tại).
            // Chỉ làm khi danh sách máy đã nạp (Items.Count > 1) — lúc mới khởi tạo combo rỗng, không được xoá lựa chọn.
            if (job.HasPerFilePrinter && combo.Items.Count > 1)
            {
                job.HasPerFilePrinter = false;
                job.Config.PrinterName = null;
            }
            combo.SelectedItem = ToolbarDefaultPrinter;
        }
        finally { _syncingPerFileCombo = false; }
    }

    /// <summary>ApplyPrinterList nạp lại Printers → resync selection mọi combo per-file (row viirtualized chưa dựng thì Loaded lo).</summary>
    private void RefreshPerFileComboSelections()
    {
        foreach (var combo in FindVisualChildren<ComboBox>(JobList))
            if (combo.Name == "RowPrinterCombo" && combo.DataContext is PrintJob job)
                SelectComboForJob(combo, job);
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var sub in FindVisualChildren<T>(child)) yield return sub;
        }
    }

    /// <summary>Phím Delete (phím tắt, không có nút UI) — xóa các file đang chọn khỏi hàng đợi.</summary>
    private void DeleteSelection_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        var targets = JobList.SelectedItems.OfType<PrintJob>().ToList();
        if (targets.Count == 0) return;
        foreach (var job in targets)
            _queue.RemoveJob(job);
        UpdateFooter();
        ShowToast(L10n.F(Keys.Toast.DeletedFiles, targets.Count));
    }

    // ===== Select all (header cột checkbox) + popup trang in trên cột Pages =====

    /// <summary>Click checkbox chọn-tất-cả trên header: chưa chọn hết → chọn hết; đã chọn hết → bỏ chọn hết.
    /// (Dùng Click thay vì Checked/Unchecked để click lúc "indeterminate" luôn = CHỌN HẾT, đúng trực giác.)</summary>
    private void SelectAllChk_Click(object sender, RoutedEventArgs e)
    {
        var total = JobList.Items.Count;
        if (total == 0) { SyncSelectAllState(); return; }
        if (JobList.SelectedItems.Count >= total) JobList.UnselectAll();
        else JobList.SelectAll();
        SyncSelectAllState();
    }

    /// <summary>Đồng bộ checkbox header: ✓ khi chọn hết, ■ (indeterminate) khi chọn một phần, trống khi không chọn.</summary>
    private void SyncSelectAllState()
    {
        if (SelectAllChk is null) return; // XAML chưa dựng xong
        var total = JobList.Items.Count;
        var sel = JobList.SelectedItems.Count;
        SelectAllChk.IsChecked = total > 0 && sel >= total ? true : sel > 0 ? null : (bool?)false;
    }

    /// <summary>Bấm vào cell Pages → mở popup dưới chính cell đó, nạp trạng thái hiện tại của file.</summary>
    private void PagesCell_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement cell || cell.DataContext is not PrintJob job) return;
        if (cell.FindName("PagesPopup") is not Popup pop) return;

        var isAll = string.IsNullOrWhiteSpace(job.Config.PageRange)
                 || job.Config.PageRange.Equals("All", StringComparison.OrdinalIgnoreCase);
        if (cell.FindName("PRangeAll") is RadioButton allChk) allChk.IsChecked = isAll;
        if (cell.FindName("PRangeCustom") is RadioButton customChk) customChk.IsChecked = !isAll;
        if (cell.FindName("PRangeBox") is TextBox box)
            box.Text = isAll ? "" : job.Config.PageRange.Trim();

        // Đóng popup Pages đang mở (nếu khác) — track bằng FIELD, không duyệt container (ListBox grouped không đáng tin)
        if (_openPagePopup is not null && _openPagePopup != pop) _openPagePopup.IsOpen = false;
        _openPagePopup = pop;

        // Sheet cần in (Excel): probe danh sách sheet của file → hiện combo (ẩn nếu không phải Excel)
        _ = PopulateSheetComboAsync(cell, job);

        pop.IsOpen = true;
    }

    /// <summary>Đổi màu nút Print chính: null = style mặc định (RoundedBtn); hex = nền màu (Pause đỏ / Resume xanh lá).</summary>
    private void SetPrintButtonColor(string? hex)
    {
        _footer.SetPrintButtonColor(hex);
    }

    /// <summary>✕ Đóng popup Pages của dòng hiện tại.</summary>
    private void PagesClose_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.FindName("PagesPopup") is Popup pop)
        {
            pop.IsOpen = false;
            if (_openPagePopup == pop) _openPagePopup = null;
        }
    }

    /// <summary>Bấm chuột trái → CHỈ đóng popup Pages khi click vào phần tử THUỘC main window (row, toolbar…).
    /// Popup panel + dropdown của ComboBox sheet là CỬA SỔ RIÊNG — không nằm trong visual tree của main
    /// window → KHÔNG đóng (bấm combo sheet chọn được, không bị tắt).</summary>
    private void Window_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_openPagePopup is not { IsOpen: true }) return;
        if (e.OriginalSource is DependencyObject src && IsVisualDescendantOf(src, this))
            _openPagePopup.IsOpen = false;
    }

    private static bool IsVisualDescendantOf(DependencyObject node, DependencyObject ancestor)
    {
        while (node is not null)
        {
            if (node == ancestor) return true;
            node = System.Windows.Media.VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    /// <summary>Probe danh sách sheet của file Excel để hiện combo "Sheet cần in" trong popup ô Pages.</summary>
    private async Task PopulateSheetComboAsync(FrameworkElement cell, PrintJob job)
    {
        try
        {
            if (cell.FindName("PSheetLabel") is not System.Windows.Controls.TextBlock label
                || cell.FindName("PSheetCombo") is not ComboBox combo)
                return;

            var isExcel = job.Format is "XLS" or "XLSX" or "XLSM";
            if (!isExcel)
            {
                label.Visibility = Visibility.Collapsed;
                combo.Visibility = Visibility.Collapsed;
                return;
            }

            // LOADING STATE: hiện "Đang đọc sheet…" (disabled) ngay — probe .xls lần đầu ~3s
            label.Visibility = Visibility.Visible;
            combo.Visibility = Visibility.Visible;
            combo.IsEnabled = false;
            combo.Items.Clear();
            combo.Items.Add(new ComboBoxItem { Content = L10n.S(Keys.Common.SheetLoading), Tag = "__loading__" });
            combo.SelectedIndex = 0;

            var sheets = await OfficeComPrintEngine.ListSheetsAsync(job.FilePath);
            if (sheets.Length == 0)
            {
                label.Visibility = Visibility.Collapsed;
                combo.Visibility = Visibility.Collapsed;
                return;
            }
            combo.IsEnabled = true;
            combo.Items.Clear();
            combo.Items.Add(new ComboBoxItem { Content = L10n.S(Keys.Common.SheetAll), Tag = "" });
            foreach (var s in sheets)
                combo.Items.Add(new ComboBoxItem { Content = s, Tag = s });

            // Giữ lựa chọn đã lưu nếu còn trong danh sách
            var cur = job.Config.SheetName;
            var selected = string.IsNullOrEmpty(cur)
                ? combo.Items.OfType<ComboBoxItem>().FirstOrDefault()
                : combo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => string.Equals((string)i.Tag, cur, StringComparison.OrdinalIgnoreCase));
            if (selected is not null) combo.SelectedItem = selected;

            label.Visibility = Visibility.Visible;
            combo.Visibility = Visibility.Visible;
        }
        catch { }
    }

    /// <summary>Radio All/Khoảng-trang đổi → bật/tắt ô nhập tương ứng.</summary>
    private void PRangeMode_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb || rb.FindName("PRangeBox") is not TextBox box) return;
        var customActive = rb.Name == "PRangeCustom" && rb.IsChecked == true;
        box.IsEnabled = customActive;
        if (customActive) box.Focus();
    }

    /// <summary>Áp dụng lựa chọn trong popup: row nằm trong selection → áp cho CẢ nhóm (chuẩn Windows), không → chỉ row đó.</summary>
    private void PagesApply_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        if (fe.FindName("PagesPopup") is not Popup pop) return;
        if (pop.PlacementTarget is not FrameworkElement cell || cell.DataContext is not PrintJob job) return;

        var isAll = fe.FindName("PRangeAll") is RadioButton a && a.IsChecked == true;
        // Rỗng coi như All (khớp NormalizeRange trong PrintSettingsWindow)
        var range = isAll ? "All" : ((fe.FindName("PRangeBox") as TextBox)?.Text?.Trim() ?? "");
        if (range.Length == 0) range = "All";

        var targets = JobList.SelectedItems.Contains(job)
            ? JobList.SelectedItems.OfType<PrintJob>().ToList()
            : new List<PrintJob> { job };
        // Sheet cần in (Excel): "Tất cả" (rỗng) → in toàn bộ; còn lại tên sheet cụ thể
        var sheet = (fe.FindName("PSheetCombo") as ComboBox)?.SelectedItem is ComboBoxItem sci ? (string)sci.Tag : null;
        foreach (var j in targets)
        {
            j.Config.PageRange = range;
            j.Config.SheetName = string.IsNullOrEmpty(sheet) ? null : sheet;
        }

        pop.IsOpen = false;
        if (_openPagePopup == pop) _openPagePopup = null;
        JobList.Items.Refresh();
        var sheetTxt = string.IsNullOrEmpty(sheet) ? "" : L10n.F(Keys.Toast.AppliedPagesPopupSheet, sheet);
        ShowToast(L10n.F(Keys.Toast.AppliedPagesPopup, (range == "All" ? L10n.S(Keys.Main.PagesAllLower) : range), sheetTxt, targets.Count));
    }

    // ===== Add files (button + drag-drop) =====
    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        // Filter dựng TỪ SupportedExtensions (nguồn whitelist duy nhất) — không hardcode để tránh
        // lệch danh sách đuôi (trước đây thiếu .rtf/.xlsm/.csv/.ppt/.ppsx/.jpeg/.bmp/.gif/.webp)
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Multiselect = true,
            Filter = "Print files|" + string.Join(";", SupportedExtensions.Select(ext => "*" + ext)) + "|All files|*.*",
        };
        if (dlg.ShowDialog() != true) return;

        // Lọc lại sau dialog (đề phòng path nhập tay / chọn "All files"): file không hỗ trợ → đếm skipped + toast
        var supported = dlg.FileNames.Where(IsSupported).ToList();
        var skipped = dlg.FileNames.Length - supported.Count;
        if (supported.Count > 0)
            AddFiles(supported, skipped > 0
                ? L10n.F(Keys.Toast.AddedWithSkip, supported.Count, skipped)
                : null);
        else if (skipped > 0)
            ShowToast(L10n.F(Keys.Toast.SkippedFormat, skipped));
    }

    // ===== Copy-paste từ Explorer (Ctrl+V) — file HOẶC folder (tự quét toàn bộ + thư mục con) =====
    private void PasteFromClipboard_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        try
        {
            var toAdd = new List<string>();
            if (Clipboard.ContainsFileDropList())
                toAdd.AddRange(Clipboard.GetFileDropList().Cast<string>());
            else if (Clipboard.ContainsText())
            {
                foreach (var line in Clipboard.GetText().Split('\n'))
                {
                    var p = line.Trim().Trim('\r', '"', ' ');
                    if (p.Length > 0) toAdd.Add(p);
                }
            }
            if (toAdd.Count == 0) return;
            AddPaths(toAdd);
        }
        catch (Exception ex)
        {
            ShowBanner(ErrorCodes.FileNotFound, L10n.S(Keys.Banner.PasteError), ex.Message);
        }
    }

    /// <summary>
    /// Nguồn ingest DÙNG CHUNG (paste + drag&amp;drop): file → thêm thẳng nếu đuôi hỗ trợ; folder → quét đệ quy.
    /// Trả về (added, skippedUnsupported, skippedMissing, folderCount). File không hỗ trợ định dạng HOẶC đường
    /// dẫn không tồn tại → đếm vào skipped để toast "bỏ qua N file" — không bỏ qua im lặng (feedback trung thực).
    /// </summary>
    private (int Added, int SkippedUnsupported, int SkippedMissing, int FolderCount) AddPaths(IEnumerable<string> paths)
    {
        var toAdd = new List<string>();
        var unsupported = 0;
        var missing = 0;
        var folderCount = 0;
        foreach (var raw in paths)
        {
            var p = raw.Trim().Trim('\r', '"', ' ');
            if (p.Length == 0) continue;
            if (Directory.Exists(p))
            {
                var files = CollectFolderRecursive(p);
                if (files.Count > 0) { toAdd.AddRange(files); folderCount++; }
            }
            else if (File.Exists(p))
            {
                if (IsSupported(p)) toAdd.Add(p);
                else unsupported++;
            }
            else missing++; // path dán vào không tồn tại / đã hết hạn — đếm để báo trung thực, không im lặng
        }
        if (toAdd.Count > 0)
        {
            var baseText = folderCount > 0
                ? L10n.F(Keys.Toast.FilesAddedFromFolder, toAdd.Count, folderCount).TrimEnd('.')
                : L10n.F(Keys.Toast.FilesAdded, toAdd.Count).TrimEnd('.');
            AddFiles(toAdd, baseText + SkipSummary(unsupported, missing));
        }
        else if (unsupported > 0 || missing > 0)
        {
            ShowToast(L10n.F(Keys.Toast.SkippedOnly, SkippedList(unsupported, missing)));
        }
        return (toAdd.Count, unsupported, missing, folderCount);
    }

    /// <summary>Hậu tố toast: ", bỏ qua X..." / "." khi không có gì bị bỏ qua.</summary>
    private static string SkipSummary(int unsupported, int missing)
    {
        if (unsupported <= 0 && missing <= 0) return ".";
        return L10n.F(Keys.Toast.SkipSummarySome, SkippedList(unsupported, missing));
    }

    /// <summary>Ghép cụm "N file không hỗ trợ định dạng và M đường dẫn không tồn tại".</summary>
    private static string SkippedList(int unsupported, int missing)
    {
        var parts = new List<string>();
        if (unsupported > 0) parts.Add(L10n.F(Keys.Toast.SkippedUnsupported, unsupported));
        if (missing > 0) parts.Add(L10n.F(Keys.Toast.SkippedMissing, missing));
        return string.Join(L10n.S(Keys.Toast.SkippedListJoin), parts);
    }

    // ===== Drag & drop từ Explorer: kéo file/folder thả vào cửa sổ =====
    private void Root_DragEnter(object sender, DragEventArgs e)
    {
        if (!IsFileDrop(e)) return;
        DropHighlight.Visibility = Visibility.Visible;
    }

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (IsFileDrop(e))
        {
            e.Effects = DragDropEffects.Copy;   // chỉ kéo-thả ngoài app; không có drag source trong app
            e.Handled = true;
        }
        else e.Effects = DragDropEffects.None;
    }

    private void Root_DragLeave(object sender, DragEventArgs e)
    {
        // Root là drop-target DUY NHẤT trong cửa sổ (SearchBox đã tắt AllowDrop) nên
        // DragLeave chỉ bắn khi chuột thực sự rời cửa sổ — không cần counter chống flicker.
        if (!IsFileDrop(e)) return;
        DropHighlight.Visibility = Visibility.Collapsed;
    }

    private void Root_Drop(object sender, DragEventArgs e)
    {
        DropHighlight.Visibility = Visibility.Collapsed;
        if (!IsFileDrop(e)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            AddPaths(files);
        e.Handled = true;
    }

    private static bool IsFileDrop(DragEventArgs e) => e.Data.GetDataPresent(DataFormats.FileDrop);

    /// <summary>Đuôi file in được — nguồn DUY NHẤT cho whitelist (paste, drag&drop, quét thư mục).</summary>
    private static readonly HashSet<string> SupportedExtensions = new(
        [".pdf", ".docx", ".doc", ".rtf", ".xlsx", ".xls", ".xlsm", ".csv",
         ".pptx", ".ppt", ".ppsx", ".png", ".jpg", ".jpeg", ".tiff", ".bmp",
         ".gif", ".webp", ".txt"],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>File có định dạng in được? (Theo ĐUÔI — không cần file tồn tại.)</summary>
    private static bool IsSupported(string path) => SupportedExtensions.Contains(Path.GetExtension(path));

    /// <summary>Quét thư mục ĐỆ QUY, lấy mọi file định dạng in được; bỏ file ẩn/hệ thống/tạm (~$Ôoffice).</summary>
    private static List<string> CollectFolderRecursive(string root)
    {
        var result = new List<string>();
        var opt = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.Temporary,
        };
        try
        {
            foreach (var f in Directory.EnumerateFiles(root, "*", opt))
            {
                try
                {
                    var name = Path.GetFileName(f);
                    if (name.StartsWith("~$", StringComparison.Ordinal)) continue; // file khóa tạm của Office
                    if (IsSupported(f)) result.Add(f);
                }
                catch { /* 1 file lỗi (đang khóa/không đọc được) — bỏ qua FILE đó, KHÔNG làm hỏng cả thư mục */ }
            }
        }
        catch { /* thư mục gốc không đọc được — bỏ qua cả folder (hiếm) */ }
        return result;
    }

    // ===== Print settings (bảng cấu hình đầy đủ — thay PaperSetupDialog cũ) =====
    /// <summary>Nút "Print settings" trên toolbar: có selection → áp cho selection; không → đặt mặc định file mới.</summary>
    private void PrintSettings_Click(object sender, RoutedEventArgs e)
        => OpenPrintSettings(JobList.SelectedItems.OfType<PrintJob>().ToList());

    /// <summary>Nút "Cấu hình in…" trên BulkBar: chỉ mở khi có selection.</summary>
    private void BulkSettings_Click(object sender, RoutedEventArgs e)
        => OpenPrintSettings(JobList.SelectedItems.OfType<PrintJob>().ToList());

    /// <summary>Context menu "Cấu hình in (Item settings)…".</summary>
    private void CtxItemSettings_Click(object sender, RoutedEventArgs e)
        => OpenPrintSettings(GetTargetJobs(sender));

    /// <summary>Bấm trực tiếp ô "Settings" của 1 dòng → mở cấu hình in của ĐÚNG file đó.</summary>
    private void SettingsCell_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PrintJob job)
            OpenPrintSettings(new List<PrintJob> { job });
    }

    /// <summary>
    /// Mở bảng cấu hình in đầy đủ (PrintSettingsWindow).
    /// Có target → áp cho các file đó; không → đặt config MẶC ĐỊNH cho file mới.
    /// </summary>
    private void OpenPrintSettings(IReadOnlyList<PrintJob> targets)
    {
        // Máy in cho form = máy in của CHÍNH các file sắp in, không phải máy toolbar: job có máy riêng GIỮ
        // máy đó lúc in (ApplySelectedPrinter chỉ đè khi !HasPerFilePrinter). Mở form bằng máy toolbar làm
        // Lite mode ẩn Màu/2 mặt theo khả năng của máy SAI, và "Lấy theo máy in" điền cài đặt máy đó vào job
        // (job HP màu in ra đen trắng/1 mặt/khổ Canon). Nhiều máy khác nhau → null (form hiện đủ option, nút
        // "Lấy theo máy in" disabled) — trung thực hơn là đoán một máy.
        var perFilePrinters = targets
            .Where(t => t.HasPerFilePrinter && !string.IsNullOrWhiteSpace(t.Config.PrinterName))
            .Select(t => t.Config.PrinterName!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var printer = perFilePrinters.Count switch
        {
            0 => SelectedPrinter,   // không file nào có máy riêng → máy toolbar đúng là máy sẽ in
            1 => Printers.FirstOrDefault(p => p.Name.Equals(perFilePrinters[0], StringComparison.OrdinalIgnoreCase)),
            _ => null,              // không đoán: form hiện đủ option, nút Lấy theo máy in disabled
        };

        var dlg = new PrintSettingsWindow(targets, targets.Count > 0 ? targets[0].Config : _defaultConfig, printer)
        {
            Owner = this,
        };
        if (dlg.ShowDialog() != true) return;

        if (targets.Count > 0)
        {
            foreach (var job in targets)
                dlg.Result.CopyInto(job.Config);
            JobList.Items.Refresh();
            ShowToast(L10n.F(Keys.Toast.AppliedConfig, targets.Count));
        }
        else
        {
            dlg.Result.CopyInto(_defaultConfig);
            UpdatePresetButton();   // profile mới áp làm mặc định → nhãn nút Preset cập nhật
            ShowToast(L10n.S(Keys.Toast.DefaultConfig));
        }
    }

    /// <summary>Khổ giấy mặc định theo loại file (Penpot gap): bản vẽ A3, hóa đơn A5; còn lại theo file.</summary>
    private static string DefaultPaperFor(string format) => format switch
    {
        "DWG" or "DXF" or "PLT" or "DWT" => "A3",
        "TXT" or "CSV" => "A5", // hóa đơn/biên nhận dạng ngắn
        // Office (Excel/Word/PPT) + PDF có CẤU HÌNH IN SẴN trong file (khổ giấy/chiều/print area) → GIỮ NGUYÊN
        // (AsDocument = "theo tài liệu"). Ép A4/portrait làm PDF/in ra sai so với file (bug v0.1.6).
        // PDF: file đã có khổ từng trang — ép A4 mặc định làm "in pdf to pdf" phải render browser
        // (ra file mới + UI Chrome) thay vì copy thẳng file gốc (bug 2026-09-10).
        "XLS" or "XLSX" or "XLSM" or "DOC" or "DOCX" or "RTF" or "PPT" or "PPTX" or "PPS" or "PPSX" or "PDF" => PaperCatalog.AsDocument,
        _ => "A4",
    };

    /// <summary>Cấu hình mặc định cho file mới (giữ _defaultConfig, áp khổ giấy theo loại file).</summary>
    private PrintConfig DefaultConfigFor(string paper, string range = "All")
    {
        var cfg = _defaultConfig.Clone();
        cfg.PaperSize = paper;
        cfg.PageRange = range;
        // Preset JSON user sửa tay được (không qua dialog validate 1..999) → chặn ở đây trước khi tới spooler.
        cfg.Copies = Math.Clamp(cfg.Copies, 1, 999);
        // KHÔNG gán cfg.Duplex (=false): bool ghi đè làm mất DuplexMode=AsPrinter ("theo máy in")
        // mà user đã chọn trong _defaultConfig — CopyInto(_defaultConfig) đã giữ nguyên enum (Major #2 fix).
        cfg.PrinterName ??= SelectedPrinter?.Name;
        return cfg;
    }

    private List<PrintJob> AddFiles(IEnumerable<string> paths, string? toast = null)
    {
        var added = 0;
        var dup = 0;
        var jobsAdded = new List<PrintJob>();
        foreach (var p in paths)
        {
            try
            {
                if (!File.Exists(p)) { ShowBanner(ErrorCodes.FileNotFound, L10n.F(Keys.Banner.FileNotFound, p), ""); continue; }
                // Dedup: cùng file (path không phân biệt hoa thường) đã có trong danh sách → KHÔNG tạo row 2
                if (_queue.Jobs.Any(j => j.FilePath.Equals(p, StringComparison.OrdinalIgnoreCase))) { dup++; continue; }
                var fmt = Path.GetExtension(p).TrimStart('.').ToUpperInvariant();
                var job = new PrintJob
                {
                    FilePath = p,
                    FileName = Path.GetFileName(p),
                    Format = fmt,
                    Config = DefaultConfigFor(DefaultPaperFor(fmt)),
                };
                _queue.AddOnly(job);   // thêm nhưng không tự in — user bấm Print mới in
                jobsAdded.Add(job);
                added++;
            }
            catch (Exception ex)
            {
                ShowBanner(ErrorCodes.FileCorrupted, L10n.F(Keys.Banner.FileAddError, Path.GetFileName(p)), ex.Message);
            }
        }
        UpdateFooter();
        if (added > 0)
        {
            var msg = toast ?? L10n.F(Keys.Toast.FilesAdded, added);
            if (dup > 0) msg += L10n.F(Keys.Toast.DedupSuffix, dup);
            ShowToast(msg);
        }
        else if (dup > 0)
        {
            ShowToast(L10n.F(Keys.Toast.NoDuplicates, dup));
        }
        return jobsAdded;
    }

    // ===== Shell context menu (T2.8) — public wrapper cho App.OnStartup (instance 1 nhận file từ shell) =====
    /// <summary>Thêm file từ shell (menu chuột phải / open-with). Đã lọc tồn tại + bỏ cờ "--print" ở App.</summary>
    /// <summary>Thêm file từ shell (chuột phải / cold start). Trả về CHÍNH các job vừa thêm —
    /// đường <c>--print</c> chỉ được in chúng, không được in cả hàng đợi (file user đã xếp sẵn
    /// từ trước, kể cả hàng đợi khôi phục từ queue.json).</summary>
    public IReadOnlyList<PrintJob> AddFilesFromExternal(IEnumerable<string> paths, string source)
        => AddFiles(paths.ToList(), source);

    /// <summary>In ngay các file vừa thêm từ shell (khi có cờ --print) — đường thực thi chung với nút Print.
    /// CHỈ in job vừa thêm: trước đây lọc mọi job Queued nên chuột phải 1 PDF khi hàng đợi còn file
    /// sẽ in cả hàng đợi ra giấy.</summary>
    public void PrintAddedFromExternal(IEnumerable<PrintJob> addedJobs)
    {
        var ids = addedJobs.Select(j => j.Id).ToHashSet();
        var jobs = _queue.Jobs.Where(j => ids.Contains(j.Id) && j.State == JobState.Queued).ToList();
        if (jobs.Count > 0) StartPrintBatch(jobs, L10n.S(Keys.Shell.PrintTaskName));
    }

    // ===== Multi-select helpers =====
    private void OnSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        var count = JobList.SelectedItems.Count;
        BulkCountText.Text = L10n.F(Keys.Main.BulkCountFormat, count);
        BulkBar.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SyncSelectAllState();
        UpdateFooter(); // in-ngữ-cảnh: nút Print (N) cập nhật theo selection
        if (count > 0)
        {
            FooterHint.Text = L10n.S(Keys.Main.FooterHintSelection);
            var first = JobList.SelectedItems.OfType<PrintJob>().FirstOrDefault();
            BulkSummaryText.Text = first is null
                ? ""
                : L10n.F(Keys.Main.BulkSummaryFormat, first.Config.SummaryText);
        }
    }

    // ===== Context menu =====
    private PrintJob? ContextJob(object sender)
    {
        if (sender is FrameworkElement { DataContext: PrintJob job }) return job;
        if (sender is MenuItem { DataContext: PrintJob j }) return j;
        return null;
    }

    /// <summary>
    /// Danh sách job mà menu chuột phải nên tác động.
    /// Chuẩn Windows: nếu file được click nằm trong vùng đã chọn → áp dụng cho TOÀN BỘ selection;
    /// nếu không (click phải vào file chưa chọn) → chỉ file đó.
    /// </summary>
    private List<PrintJob> GetTargetJobs(object sender)
    {
        var clicked = ContextJob(sender);
        if (clicked is null) return new List<PrintJob>();

        var selected = JobList.SelectedItems.OfType<PrintJob>().ToList();
        if (selected.Contains(clicked) && selected.Count > 0)
            return OrderByDisplay(selected).ToList();   // click phải vào file trong nhóm → cả nhóm, theo thứ tự hiển thị
        return new List<PrintJob> { clicked }; // click phải file lẻ → chỉ file đó
    }

    // Cập nhật tiêu đề menu theo số file đang chọn (ContextMenu.Opened)
    private void RowContextMenu_Opening(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.ContextMenu is not ContextMenu menu) return;
        var n = GetTargetJobs(fe).Count;

        if (menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Name == "CtxOpen") is { } open)
            open.Header = n > 1 ? L10n.F(Keys.Main.CtxOpenPlural, n) : L10n.S(Keys.Main.CtxOpen);
        if (menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Name == "CtxEdit") is { } edit)
            edit.Header = n > 1 ? L10n.F(Keys.Main.CtxEditPlural, n) : L10n.S(Keys.Main.CtxEdit);
        if (menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Name == "CtxPrint") is { } print)
            print.Header = n > 1 ? L10n.F(Keys.Main.CtxPrintPlural, n) : L10n.S(Keys.Main.CtxPrint);
        if (menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Name == "CtxItemSettings") is { } itemSettings)
            itemSettings.Header = n > 1 ? L10n.F(Keys.Main.CtxItemSettingsPlural, n) : L10n.S(Keys.Main.CtxItemSettings);
        if (menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Name == "CtxRemove") is { } remove)
            remove.Header = n > 1 ? L10n.F(Keys.Main.CtxRemovePlural, n) : L10n.S(Keys.Main.CtxRemove);
    }

    private void CtxOpen_Click(object sender, RoutedEventArgs e)
    {
        foreach (var job in GetTargetJobs(sender))
            OpenFileCommand.Execute(job);
    }

    private void CtxEdit_Click(object sender, RoutedEventArgs e)
    {
        foreach (var job in GetTargetJobs(sender))
            OpenFileCommand.Execute(job); // mở app gốc; watcher tự nạp bản mới
    }

    private void CtxPrint_Click(object sender, RoutedEventArgs e)
    {
        var targets = GetTargetJobs(sender);
        if (targets.Count == 0) return;
        // In nhanh qua context menu — KHÔNG xác nhận in-lại/pre-flight (thao tác trực tiếp),
        // nhưng dùng CHUNG đường thực thi với nút Print (tránh DRY: sửa chỗ nọ quên chỗ kia).
        ShowToast(L10n.F(Keys.Toast.CtxPrintQueued, targets.Count));
        ApplySelectedPrinter(targets);
        StartPrintBatch(targets.ToList(), L10n.F(Keys.Main.ActionThisBatch, targets.Count));
    }

    private void CtxPageRange_Click(object sender, RoutedEventArgs e)
    {
        var targets = GetTargetJobs(sender);
        if (targets.Count == 0) return;
        // Nếu có DOCX section → dialog dùng file đầu tiên có section; cấu hình áp cả nhóm
        var first = targets.FirstOrDefault(j => j.Sections.Count > 0) ?? targets[0];
        var dlg = new PageRangeDialog(first) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            foreach (var job in targets)
                job.Config.PageRange = dlg.PageRange;
            JobList.Items.Refresh();
            ShowToast(L10n.F(Keys.Toast.AppliedPageRangeCtx, dlg.PageRange, targets.Count));
        }
    }

    private void CtxRemove_Click(object sender, RoutedEventArgs e)
    {
        var targets = GetTargetJobs(sender);
        foreach (var job in targets)
            _queue.RemoveJob(job);   // lock an toàn, tránh race
        UpdateFooter();
    }

    // Nút print duy nhất (ngữ cảch): có chọn → in các file Selected đang Queued; không chọn → in tất cả Queued.
    private void PrintMain_Click(object sender, RoutedEventArgs e)
    {
        // Chưa xác nhận máy in (banner "Kiểm tra máy in" còn hiển thị) → KHÔNG cho in.
        // Bắt buộc bấm ✕ tắt reminder trước (tránh in lộn máy khi máy mặc định bị đổi).
        if (PrinterReminder.Visibility == System.Windows.Visibility.Visible)
        {
            ShowBanner(ErrorCodes.PrinterNotFound, L10n.S(Keys.Main.PrinterReminderRequired), L10n.S(Keys.Main.PrinterReminderRequiredHint));
            PrinterReminderClose.Focus();
            return;
        }

        // Nút 3 trạng thái: đang tạm dừng → Resume; đang in → Pause (lỡ bấm in thì dừng ngay); rảnh → in
        if (_queue.IsPaused)
        {
            _queue.Resume();
            UpdateFooter();
            ShowToast(L10n.S(Keys.Toast.Resumed));
            return;
        }
        if (Jobs.Any(j => j.State is JobState.Converting or JobState.Spooling))
        {
            _queue.Pause();
            UpdateFooter();
            ShowToast(L10n.S(Keys.Toast.Paused));
            return;
        }

        // In theo thứ tự đang HIỂN THỊ (sort + nhóm thư mục) — không theo thứ tự chèn vào Jobs.
        var selected = OrderByDisplay(JobList.SelectedItems.OfType<PrintJob>())
            .Where(j => j.State == JobState.Queued).ToList();
        if (selected.Count > 0)
        {
            PrintJobs(selected, L10n.F(Keys.Main.ActionSelectedFiles, selected.Count));
            return;
        }

        // Không chọn → in tất cả job ĐÁNG IN (Queued + Done/Error/Cancelled — để print all có thể
        // in lại file đã in khi user đồng ý qua confirm). PrintJobs sẽ hỏi nếu có file Done.
        var ready = OrderByDisplay(Jobs.Where(j => j.State is JobState.Queued or JobState.Done or JobState.Error or JobState.Cancelled)).ToList();
        if (ready.Count == 0)
        {
            ShowBanner(ErrorCodes.NoFilesSelected, L10n.S(Keys.Banner.NoFilesSelected), L10n.S(Keys.Banner.PrintAllHint));
            return;
        }
        PrintJobs(ready, L10n.F(Keys.Main.ActionAllFiles, ready.Count));
    }

    // Hủy lô: hủy toàn bộ job chờ in (Queued + AwaitingApproval) + job đang in (Converting/Spooling)
    private void CancelBatch_Click(object sender, RoutedEventArgs e)
    {
        var pending = Jobs
            .Where(j => j.State is JobState.Queued or JobState.AwaitingApproval or JobState.Converting or JobState.Spooling)
            .ToList();
        if (pending.Count == 0) { ShowToast(L10n.S(Keys.Stop.BatchNothingToCancel)); return; }

        var running = pending.Count(j => j.State is JobState.Converting or JobState.Spooling);
        var icon = running > 0 ? MessageBoxImage.Warning : MessageBoxImage.Question;
        var message = running > 0
            ? L10n.F(Keys.Stop.CancelConfirm, pending.Count) + "\n" + L10n.S(Keys.Stop.CancelRunning)
            : L10n.F(Keys.Stop.CancelConfirm, pending.Count);
        var ask = MessageBox.Show(message,
            L10n.S(Keys.Stop.CancelBatch), MessageBoxButton.YesNo, icon);
        if (ask != MessageBoxResult.Yes) return;

        _queue.CancelPending();                       // job Queued → Cancelled
        foreach (var j in pending)                    // các job còn lại chưa bị đổi state bởi CancelPending
        {
            if (j.State == JobState.AwaitingApproval) _queue.RejectJob(j);
            else if (j.State is JobState.Converting or JobState.Spooling) _queue.CancelJob(j);
        }
        ShowToast(L10n.S(Keys.Stop.BatchCancelled));
        UpdateFooter();
    }

    // ===== Màn duyệt job AwaitingApproval (job từ AI/MCP chờ người duyệt) =====

    /// <summary>Cập nhật thanh duyệt: ẩn khi không có job chờ duyệt, hiện + đếm khi có.</summary>
    private void UpdateApprovalBar()
    {
        if (ApprovalBar is null) return; // XAML chưa dựng xong
        var n = _queue.Jobs.Count(j => j.State == JobState.AwaitingApproval);
        ApprovalBar.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        ApprovalCount.Text = $"({L10n.N(n)})";   // "(N)" — số file đang chờ duyệt
    }

    /// <summary>Duyệt TẤT CẢ job chờ duyệt (xác nhận trước) — đẩy vào hàng đợi để in.</summary>
    private void ApproveAll_Click(object sender, RoutedEventArgs e)
    {
        var pending = _queue.Jobs.Where(j => j.State == JobState.AwaitingApproval).ToList();
        if (pending.Count == 0) return;
        var ask = MessageBox.Show(L10n.F(Keys.Approve.ApproveAllConfirm, pending.Count),
            L10n.S(Keys.Approve.Title), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ask != MessageBoxResult.Yes) return;

        var approved = 0;
        foreach (var job in pending)
            if (_queue.ApproveJob(job)) approved++;
        ShowToast(L10n.F(Keys.Approve.ApprovedToast, approved));
    }

    /// <summary>Từ chối TẤT CẢ job chờ duyệt (xác nhận trước) — chuyển Cancelled, không in.</summary>
    private void RejectAll_Click(object sender, RoutedEventArgs e)
    {
        var pending = _queue.Jobs.Where(j => j.State == JobState.AwaitingApproval).ToList();
        if (pending.Count == 0) return;
        var ask = MessageBox.Show(L10n.F(Keys.Approve.RejectAllConfirm, pending.Count),
            L10n.S(Keys.Approve.Title), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ask != MessageBoxResult.Yes) return;

        var rejected = 0;
        foreach (var job in pending)
            if (_queue.RejectJob(job)) rejected++;
        ShowToast(L10n.F(Keys.Approve.RejectedToast, rejected));
    }

    /// <summary>✕ đóng thanh duyệt (chỉ ẩn tạm — job chờ duyệt vẫn còn trong danh sách).</summary>
    private void ApprovalClose_Click(object sender, RoutedEventArgs e)
        => ApprovalBar.Visibility = Visibility.Collapsed;

    private void PrintJobs(List<PrintJob> jobs, string action)
    {
        // PrintJobsAsync có cover/merge (await trong orchestrator) — fire-and-forget giống WaitBatchDoneAsync
        _ = _orchestrator.PrintJobsAsync(jobs, action);
    }

    /// <summary>Sắp xếp lại batch theo thứ tự đang HIỂN THỊ (sort + nhóm thư mục của user), không theo
    /// thứ tự chèn vào Jobs — WPF sort/group nằm ở View, Jobs giữ thứ tự chèn ban đầu → nếu không ép,
    /// in tuần tự chạy sai thứ tự mắt thấy ("file dưới cùng in trước"). Quét đệ quy qua các nhóm:
    /// top-to-bottom đúng như list đang hiện.</summary>
    private IEnumerable<PrintJob> OrderByDisplay(IEnumerable<PrintJob> jobs)
    {
        return _orchestrator.OrderByDisplay(jobs);
    }

    /// <summary>Đường thực thi CHUNG cho mọi lệnh in (nút Print, In file này…) — ĐÚNG 1 nơi việc
    /// đẩy job, refresh, và fire completion. Trước đây tách rời ở từng nút → sửa chỗ này quên chỗ
    /// kia (vd completion chỉ chạy cho nút Print, không cho context menu).</summary>
    private void StartPrintBatch(List<PrintJob> ready, string action)
    {
        _orchestrator.StartPrintBatch(ready, action);
    }

    /// <summary>Đang chuẩn bị lô (gộp file / đếm trang / dựng bìa) — khoá nút in + báo ngay để user
    /// không bấm lại (bấm lặp = in trùng tờ bìa).</summary>
    private void OnPreparingChanged()
    {
        var busy = _orchestrator.IsPreparing;
        PrintMainBtn.IsEnabled = !busy;
        // Toast CHỈ khi đang chuẩn bị VÀ không có hộp thoại nào sắp hiện: hộp xác nhận in lại /
        // xác nhận lô lớn sẽ che toast, toast hết hạn sau 4s trong lúc user đang trả lời modal →
        // báo "đang chuẩn bị" trong khi thật ra đang chờ bấm. Nút khoá + footer đã đủ tín hiệu.
        if (busy && !_orchestrator.WillPromptBeforePrint(_orchestrator.PreparingJobs)) ShowToast(L10n.S(Keys.Toast.Preparing));
        UpdateFooter();
    }

    /// <summary>Ép máy in đang chọn lên job — máy in thanh công cụ luôn thắng máy cũ đã ghi trong config.</summary>
    private void ApplySelectedPrinter(IEnumerable<PrintJob> jobs)
    {
        _orchestrator.ApplySelectedPrinter(jobs);
    }

    private void RetryConnection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string code)
        {
            switch (code)
            {
                case ErrorCodes.SpoolerFailed:
                case ErrorCodes.PrinterNotFound:
                    LoadPrinters();
                    break;
                    // Các mã lỗi sau này có thể thêm handler riêng
            }
        }
        else
        {
            LoadPrinters(); // fallback: quét máy in
        }
        HideBanner();
    }

    /// <summary>Nút 🔄 Scan trong dropdown: quét lại máy in nền, đổ thẳng vào toolbar combo
    /// (trạng thái + khả năng + giữ máy đang chọn đều do ApplyPrinterList lo — không cần cửa sổ riêng).</summary>
    private void ScanPrinters_Click(object sender, RoutedEventArgs e) => LoadPrinters();

    /// <summary>Nút ⚙ Printing Preferences (inline mỗi hàng dropdown): mở dialog driver cho CHÍNH máy in của hàng đó.</summary>
    private void PrinterPrefs_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not PrinterInfo p)
        {
            ShowBanner(ErrorCodes.PrinterNotFound, L10n.S(Keys.Main.PrinterStatusDotNoPrinter), "");
            return;
        }
        var r = PrinterDialogs.OpenPrintingPreferences(p.Name);
        if (!r.IsSuccess) ShowBanner(r.Error!.Code, r.Error.Message, r.Error.Hint);
    }

    /// <summary>Nút 🖨 Printer Properties (inline mỗi hàng dropdown): mở cửa sổ properties cho CHÍNH máy in của hàng đó.</summary>
    private void PrinterProps_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not PrinterInfo p)
        {
            ShowBanner(ErrorCodes.PrinterNotFound, L10n.S(Keys.Main.PrinterStatusDotNoPrinter), "");
            return;
        }
        var r = PrinterDialogs.OpenPrinterProperties(p.Name);
        if (!r.IsSuccess) ShowBanner(r.Error!.Code, r.Error.Message, r.Error.Hint);
    }

    /// <summary>T2.6: mở cửa sổ quản lý thư mục theo dõi.</summary>
    private void WatchFolders_Click(object sender, RoutedEventArgs e)
    {
        if (_watchService is null) return;   // watch không khởi tạo được — không có gì để quản lý
        var dlg = new WatchFolderWindow(_watchService) { Owner = this };
        dlg.ShowDialog();
    }

    /// <summary>Nút "Cấu hình" (Presets) — mở trình quản lý preset; chọn Áp dụng → cập nhật config mặc định cho file mới,
    /// và nếu có file đang chọn thì copy preset vào config từng file đó.</summary>
    private void ManagePresets_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new PresetManagerWindow { Owner = this };
        dlg.ShowDialog();

        // "No profile" → BỎ preset: reset config mặc định về trống (không còn áp profile nào).
        if (dlg.ClearProfile)
        {
            new PrintConfig().CopyInto(_defaultConfig);
            UpdatePresetButton();
            var targets = JobList.SelectedItems.OfType<PrintJob>().ToList();
            foreach (var job in targets) new PrintConfig().CopyInto(job.Config);
            JobList.Items.Refresh();
            ShowToast(L10n.S(Keys.Preset.NoProfileApplied));
            return;
        }
        if (dlg.SelectedPreset is null) return;

        var cfg = dlg.SelectedPreset.ToPrintConfig();
        cfg.CopyInto(_defaultConfig);
        UpdatePresetButton();   // hiển thị tên preset vừa áp lên nút
        var selected = JobList.SelectedItems.OfType<PrintJob>().ToList();
        if (selected.Count > 0)
        {
            foreach (var job in selected)
                cfg.CopyInto(job.Config);
            JobList.Items.Refresh();
        }
        ShowToast(L10n.S(Keys.Preset.Applied));
    }

    /// <summary>Nút Info (footer góc phải) — mở cửa sổ về changelog, license, liên hệ.</summary>
    private void Info_Click(object sender, RoutedEventArgs e)
        => AboutWindow.Show(this);

    // Mở/đóng popover thông báo khi bấm bell; khi mở → đánh dấu tất cả ĐÃ ĐỌC (badge về 0).
    private void BellToggle_Changed(object sender, RoutedEventArgs e)
    {
        NotifPopup.IsOpen = BellToggle.IsChecked == true;
        if (BellToggle.IsChecked == true)
        {
            foreach (var n in Notifications) n.Read = true;
            UpdateNotificationBadge();   // badge = unread (0)
        }
    }

    private void OnJobStateChanged(PrintJob job)
    {
        // BeginInvoke (async, KHÔNG block) — OnJobStateChanged fire từ DRAIN THREAD (threadpool).
        // Dispatcher.Invoke (sync) block drain thread chờ UI thread → UI bận (modal PrintDoneWindow,
        // MessageBox, spam click) → drain treo vô thời hạn, job "Converting mãi" không in tiếp.
        // (Fix race: đổi Invoke → BeginInvoke — mọi nơi khác trong MainWindow đều dùng BeginInvoke.)
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (job.State == JobState.Error && job.Error is not null)
                ShowBanner(job.Error.Code, job.Error.Message, job.Error.Hint);
            // T2.7: job về trạng thái cuối (Done/Error/Cancelled) → ghi lịch sử in (im lặng nếu lỗi lưu)
            if ((job.State is JobState.Done or JobState.Error or JobState.Cancelled) && job.FinishedAt is not null)
            {
                // Ghi NỀN: HistoryStore.Append đọc + parse + ghi lại toàn bộ file (tới 1000 entry)
                // cho MỖI job — chạy trong BeginInvoke là chặn UI 50 lần khi in lô 50 file.
                var entry = new HistoryEntry(job.FileName, job.FilePath, job.State, job.Error?.Code,
                    job.FinishedAt.Value, job.StartedAt, job.Config.Copies, job.PageCount, job.Source);
                var watchDone = job.Source == JobSource.WatchFolder && job.State == JobState.Done;
                var fileName = job.FileName;
                _ = Task.Run(() =>
                {
                    try { HistoryStore.Append(entry); }
                    catch { /* lưu lịch sử lỗi (disk full, file bị khóa...) — không làm hỏng vòng đời job */ }
                });
                // Printing server: máy dùng chung — báo 1 file in xong ngay lập tức (không chờ cả lô).
                if (watchDone)
                    AddNotification(NotificationKind.Done,
                            L10n.F(Keys.Watch.PrintedTitle, fileName),
                            L10n.F(Keys.Watch.PrintedDetail, DateTime.Now.ToString("HH:mm")));
            }
            // Máy chung tự động: job watch in xong → GỠ NGAY khỏi hàng đợi (không ở lại vô hạn,
            // không chặn dedup file in lại). Job người dùng KHÔNG bị xóa — popup 'In xong' quyết.
            if (job.Source == JobSource.WatchFolder && job.State == JobState.Done)
                _queue.RemoveJob(job);
            // Refresh dòng để binding trạng thái (✓ Done / màu lỗi) cập nhật — PrintJob không INPC
            JobList.Items.Refresh();
            UpdateFooter();
            UpdateApprovalBar();
        }));
    }

    private void OnAllCompleted(IReadOnlyList<PrintJob> completed)
    {
        // Dùng BeginInvoke (bất đồng bộ, KHÔNG block) — completion fire từ threadpool/waiter.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var done = completed.Count;
            // Thông báo vào danh sách bell (KHÔNG còn card đơn bị ghi đè — mỗi lô một item).
            AddNotification(NotificationKind.Done,
                L10n.F(Keys.Notify.BatchDone, done),
                $"{DateTime.Now:HH:mm}");
            ShowToast(L10n.F(Keys.Toast.BatchDone, done));

            // Chỉ hiện popup "In xong" nếu không phải watch job (máy chung tự động — không cần xác nhận xóa file).
            var allWatch = completed.All(j => j.Source == JobSource.WatchFolder);
            if (!allWatch)
            {
                var remove = PrintDoneWindow.Show(this, done, Jobs.ToList(), AppVersion);
                if (remove)
                {
                    var removes = Jobs.Where(j => j.State == JobState.Done).ToList();
                    foreach (var j in removes) _queue.RemoveJob(j);
                    JobList.Items.Refresh();
                }
            }

            UpdateFooter();
        }));
    }

    /// <summary>Lô in bị DỪNG do 1 file lỗi (stop-on-error): các file sau giữ Queued chờ Resume.
    /// Báo rõ file lỗi + còn bao nhiêu file chờ — KHÔNG báo "in xong" (không đúng), KHÔNG treo chờ.</summary>
    private void OnBatchStopped(int done, PrintJob? failed)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var waiting = Jobs.Count(j => j.State == JobState.Queued);
            var name = failed?.FileName ?? L10n.S(Keys.Common.FileFallback);
            AddNotification(NotificationKind.Warning,
                L10n.F(Keys.Notify.BatchStopped, name),
                L10n.F(Keys.Notify.BatchStoppedDetail, done, waiting));
            ShowToast(L10n.F(Keys.Toast.BatchStopped, name, done, waiting));
            UpdateFooter();
        }));
    }

    /// <summary>Thêm một thông báo vào danh sách bell; cập nhật badge = số chưa đọc.</summary>
    private void AddNotification(NotificationKind kind, string title, string detail, Action? act = null)
    {
        Notifications.Add(new AppNotification(kind, title, detail, act));
    }

    /// <summary>Badge bell = số thông báo chưa đọc; ẩn khi không có gì. Cũng sync trạng thái rỗng.</summary>
    private void UpdateNotificationBadge()
    {
        _footer.UpdateNotificationBadge();
    }

    /// <summary>Bấm 1 item thông báo: đánh dấu đọc + chạy hành động (vd download/install update).</summary>
    private void NotifItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is Guid id)
        {
            var n = Notifications.FirstOrDefault(x => x.Id == id);
            if (n is null) return;
            n.Read = true;
            UpdateNotificationBadge();
            n.Act?.Invoke();
        }
        e.Handled = true;
    }

    /// <summary>Nút "Kiểm tra bản mới" trong bell — chạy update check nền, thêm thông báo nếu có bản mới.</summary>
    private async void BellCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        BellBadgeBorder.Visibility = Visibility.Visible;
        BellBadge.Text = "…";
        var info = await new UpdateChecker(CurrentVersion()).CheckAsync(CancellationToken.None);
        if (info is null)
        {
            AddNotification(NotificationKind.Warning, L10n.S(Keys.Notify.UpdateLatest), AppVersion);
            return;
        }
        AddNotification(NotificationKind.Update, L10n.F(Keys.Notify.UpdateAvailable, info.Version),
            info.Name, act: () => PromptAndInstallUpdate(info));
    }

    /// <summary>Xác nhận + tải + xác thực SHA-256 + chạy installer (GUI, không cài im lặng).</summary>
    private async void PromptAndInstallUpdate(UpdateInfo info)
    {
        var ask = MessageBox.Show(
            L10n.F(Keys.Banner.UpdateConfirm, info.Version, info.Notes), L10n.S(Keys.Banner.UpdateConfirmTitle),
            MessageBoxButton.YesNo, MessageBoxImage.Information);
        if (ask != MessageBoxResult.Yes) return;

        var path = await info.DownloadAsync(CancellationToken.None);
        if (path is null) { MessageBox.Show(L10n.S(Keys.Banner.UpdateDownloadFail), "Printonator", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        if (!await info.VerifySha256Async(path, info.InstallerSha256))
        {
            MessageBox.Show(L10n.S(Keys.Banner.UpdateChecksumFail), "Printonator", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!info.LaunchInstaller(path))
            MessageBox.Show(L10n.S(Keys.Banner.UpdateLaunchFail), "Printonator", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private static string AppVersion =>
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    // ===== Tick "Tự xóa file đã in" + lưu cài đặt UI =====
    /// <summary>
    /// Dọn process MỒ CÔI do các engine in để lại, khi đóng app (defensive — gom triệt để).
    /// Chỉ giết process KHÔNG có cửa sổ (windowless): Word/Excel/PowerPoint headless mồ côi mà COM
    /// hay printto để lại, và Chrome/Edge headless in (CDP) — KHÔNG bao giờ đụng trình duyệt/Office
    /// THẬT user đang mở (cái có cửa sổ, MainWindowTitle != ""). Đó là thứ làm máy nặng vài trăm
    /// process sau nhiều lô in.
    /// </summary>
    private static void CleanupOrphanPrintProcesses()
    {
        string[] officeFamilies = ["WINWORD", "EXCEL", "POWERPNT"];
        foreach (var name in officeFamilies)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(name))
                    if (string.IsNullOrEmpty(p.MainWindowTitle))   // headless mồ côi, không cửa sổ
                        KillProcess(p);
            }
            catch { }
        }

        // Dọn MỒ CÔI chỉ do app này tạo: headless Chrome/Edge/msedgewebview2 mà engine in spawn
        // (đăng ký PID vào BrowserPrintEngine.SpawnedBrowserPids). KHÔNG quét mù theo tên —
        // tránh giết tab/browser THẬT của user. Dọn đúng PID → máy user không bị nặng vì orphan.
        foreach (var pid in BrowserPrintEngine.SpawnedBrowserPids.Keys.ToList())
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                // PID có thể đã bị Windows tái sử dụng cho process KHÁC từ lâu → chỉ kill khi tên
                // vẫn là browser headless (chrome/msedge) và process còn sống.
                var name = p.ProcessName;
                if (!name.Equals("chrome", StringComparison.OrdinalIgnoreCase)
                    && !name.Equals("msedge", StringComparison.OrdinalIgnoreCase)
                    && !name.Equals("msedgewebview2", StringComparison.OrdinalIgnoreCase)) continue;
                KillProcess(p);
            }
            catch { }
        }
        BrowserPrintEngine.SpawnedBrowserPids.Clear();

        static void KillProcess(Process p)
        {
            // KHÔNG entireProcessTree: cây của headless browser dùng user-data-dir riêng, nhưng nếu PID
            // bị tái sử dụng cho browser THẬT của user thì kill cả cây sẽ đóng tab đang làm việc.
            try { p.Kill(); p.WaitForExit(3000); } catch { }
        }
    }

    private void UpdateFooter()
    {
        _footer.UpdateFooter();
    }

    /// <summary>Empty state (Kéo thả file...) hiện khi hàng đợi trống VÀ không đang tìm kiếm.</summary>
    private void UpdateEmptyState()
    {
        _footer.UpdateEmptyState();
    }

    // ===== Trang bìa (VIỆC 1 + 2): chip "Bìa" trên toolbar + dòng bìa đầu danh sách =====

    /// <summary>
    /// Đồng bộ trạng thái bìa với hàng đợi. Đây là NƠI DUY NHẤT ghi cờ Config.CoverPage (không có nguồn
    /// sự thật thứ 2). Gọi ở mọi chỗ danh sách đổi (hook Jobs.CollectionChanged + các chỗ UpdateFooter).
    /// Bìa là thuộc tính cấp LÔ (PrintBatchOrchestrator kiểm ready.Any(j => j.Config.CoverPage)) → ép
    /// cùng một giá trị cho MỌI job. Lite mode ÉP TẮT: tick bìa đã bỏ khỏi Cài đặt in nên ở Lite không
    /// còn đường tắt — hàng đợi lưu từ Full mode còn cờ sẽ in bìa mà user không thấy control nào.
    /// </summary>
    private void SyncCoverState()
    {
        if (CoverToggleBtn is null) return;   // XAML chưa dựng xong

        // Lô < 2 file không in bìa (khớp điều kiện ready.Count >= 2 trong orchestrator)
        if (Jobs.Count < 2) { _coverEnabled = false; _coverUserSet = false; }
        else if (!_coverUserSet) { _coverEnabled = true; }

        var show = ModeResolver.IsFull && Jobs.Count >= 2;
        foreach (var j in Jobs)
            j.Config.CoverPage = _coverEnabled && ModeResolver.IsFull;

        CoverToggleBtn.IsChecked = _coverEnabled;
        CoverToggleBtn.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        CoverRow.Visibility = show && _coverEnabled ? Visibility.Visible : Visibility.Collapsed;
        CoverRowSummary.Text = L10n.F(Keys.Main.CoverRowSummary, Jobs.Count);

        if (Jobs.Count == 0 && CoverNameBox is not null && CoverNameBox.Text.Length > 0)
            CoverNameBox.Text = "";   // hàng đợi trống → xóa tên lô cũ (TextChanged đặt lại BatchName = null)
    }

    /// <summary>Chip "Bìa" trên toolbar — user tự bật/tắt cho lô hiện tại.</summary>
    private void CoverToggle_Click(object sender, RoutedEventArgs e)
    {
        _coverUserSet = true;
        _coverEnabled = CoverToggleBtn.IsChecked == true;
        SyncCoverState();
        ShowToast(L10n.S(_coverEnabled ? Keys.Toast.CoverEnabled : Keys.Toast.CoverDisabled));
    }

    /// <summary>Tên lô in → orchestrator dùng làm tiêu đề trang bìa.
    /// Tên lô CHỈ sống trong phiên: KHÔNG lưu vào PrintConfig/queue.json — đóng app mở lại thì
    /// ô này trống và bìa dùng lại fallback tên thư mục / ngày giờ. Đừng thêm field persist lại.</summary>
    private void CoverNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _orchestrator.BatchName = CoverNameBox.Text;   // rỗng → orchestrator tự fallback tên thư mục / ngày giờ
    }

    /// <summary>Enter trong ô tên lô = chốt giá trị, trả focus về danh sách (không auto-focus ô này khi thêm file).</summary>
    private void CoverNameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        JobList.Focus();
        e.Handled = true;
    }

    /// <summary>2 chip Excel trên mỗi row (Fit cột / Tự xoay chiều giấy).
    /// Luật bulk giống PagesApply_Click: row nằm trong selection → áp cho mọi job Excel trong selection,
    /// không → chỉ row đó. Lọc j.IsExcel trước khi ghi — đừng ghi cờ Excel lên PDF/Word.</summary>
    private void RowExcelFlag_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton chip || chip.DataContext is not PrintJob job) return;
        if (chip.Tag is not string flag) return;
        var on = chip.IsChecked == true;

        var targets = JobList.SelectedItems.Contains(job)
            ? JobList.SelectedItems.OfType<PrintJob>().Where(j => j.IsExcel).ToList()
            : new List<PrintJob> { job };
        foreach (var j in targets)
        {
            if (flag == "FitToPageWide") j.Config.FitToPageWide = on;
            else if (flag == "AutoOrientation") j.Config.AutoOrientation = on;
        }

        // BẮT BUỘC refresh: PrintConfig không INPC nên binding OneWay không tự cập nhật.
        // BeginInvoke: bấm chip có thể đổi Visibility của chính nó giữa sự kiện Click → refresh ngay dễ nổ.
        Dispatcher.BeginInvoke(new Action(() => JobList.Items.Refresh()));
        if (targets.Count > 1)
        {
            var label = L10n.S(flag == "FitToPageWide" ? Keys.Main.ExcelFitWide : Keys.Main.ExcelAutoOrient);
            ShowToast(L10n.F(Keys.Toast.ExcelFlagApplied, label, targets.Count));
        }
    }

    // ===== Sort theo cột (user yêu cầu) =====
    private void Sort_Column(object sender, MouseButtonEventArgs e)
    {
        try
        {
            if (sender is not TextBlock header || header.Tag is not string column) return;

            if (_sortColumn == column)
                _sortDescending = !_sortDescending;
            else
            {
                _sortColumn = column;
                _sortDescending = false;
            }

            var view = CollectionViewSource.GetDefaultView(Jobs);
            using (view.DeferRefresh())
            {
                view.SortDescriptions.Clear();
                foreach (var p in SortPaths(column))
                    view.SortDescriptions.Add(new SortDescription(p, _sortDescending ? ListSortDirection.Descending : ListSortDirection.Ascending));
            }
            UpdateSortHeaderArrows();
        }
        catch (Exception ex)
        {
            // Lỗi sort không được làm crash app — fallback về thứ tự thêm vào
            ShowBanner(ErrorCodes.SpoolerFailed, L10n.S(Keys.Banner.SortError), ex.Message);
        }
    }

    private static IEnumerable<string> SortPaths(string column) => column switch
    {
        "Pages" => ["PageCount"],
        // Property PHẲNG trên PrintJob — ListCollectionView không resolve path lồng "Config.Copies"
        "Settings" => ["SortCopies", "SortPaper"],
        "Status" => ["State"],
        _ => ["FileName"],
    };

    private void UpdateSortHeaderArrows()
    {
        ResetHeader(SortName, L10n.S(Keys.Main.ColName));
        ResetHeader(SortPages, L10n.S(Keys.Main.ColPages));
        ResetHeader(SortSettings, L10n.S(Keys.Main.ColSettings));
        ResetHeader(SortStatus, L10n.S(Keys.Main.ColStatus));

        var target = _sortColumn switch
        {
            "Pages" => SortPages,
            "Settings" => SortSettings,
            "Status" => SortStatus,
            _ => SortName,
        };
        if (target is not null)
            target.Text += _sortDescending ? " ▼" : " ▲";

        void ResetHeader(TextBlock? tb, string label)
        {
            if (tb is not null) tb.Text = label;
        }
    }

    // ===== Search header (Penpot gap: icon ⌕) =====
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var q = SearchBox.Text?.Trim() ?? "";
        var view = CollectionViewSource.GetDefaultView(Jobs);
        view.Filter = string.IsNullOrEmpty(q)
            ? null
            : o => o is PrintJob j && j.FileName.Contains(q, StringComparison.OrdinalIgnoreCase);
        UpdateEmptyState(); // tìm không ra → không hiện nhầm empty state "kéo thả"
    }

    // ===== Toast success (Penpot gap) =====
    private void ShowToast(string message)
    {
        _footer.ShowToast(message);
    }

    private void FadeToast(double to)
    {
        _footer.FadeToast(to);
    }

    private void ShowBanner(string? code, string message, string detail)
    {
        _footer.ShowBanner(code, message, detail);
    }
    private void HideBanner() => _footer.HideBanner();

    /// <summary>✕ đóng banner — luôn cho phép đóng, không phụ thuộc Retry.</summary>
    private void BannerClose_Click(object sender, RoutedEventArgs e) => HideBanner();

    public ICommand OpenFileCommand => new RelayCommand<PrintJob>(job =>
    {
        if (job is null) return;
        try
        {
            Process.Start(new ProcessStartInfo(job.FilePath) { UseShellExecute = true });
            // Theo dõi file đổi → reload bản mới (đúng yêu cầu: in luôn bản mới nhất)
            _ = Task.Run(async () =>
            {
                var last = File.GetLastWriteTimeUtc(job.FilePath);
                try
                {
                    await Task.Delay(8000, _lifeCts.Token);
                    _lifeCts.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) { return; } // app đóng — im lặng
                if (!File.Exists(job.FilePath)) return;
                var now = File.GetLastWriteTimeUtc(job.FilePath);
                if (now <= last) return;
                job.WasReloaded = true;
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
                Dispatcher.Invoke(() => { JobList.Items.Refresh(); ShowToast(L10n.F(Keys.Toast.FileReloaded, job.FileName)); });
            });
        }
        catch (Exception ex)
        {
            ShowBanner(ErrorCodes.FileNotFound, L10n.F(Keys.Banner.FileOpenError, job.FileName), ex.Message);
        }
    });
}

/// <summary>Relay command đơn giản (không cần thư viện MVVM).</summary>
public sealed class RelayCommand<T> : ICommand
{
    private readonly Action<T?> _execute;
    public RelayCommand(Action<T?> execute) => _execute = execute;
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => _execute((T?)parameter);
}

/// <summary>Group header: đường dẫn folder đầy đủ → tên leaf ("C:\a\b" → "b").</summary>
public sealed class FolderLeafConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
    {
        if (value is string s && !string.IsNullOrWhiteSpace(s))
        {
            var leaf = s.TrimEnd('\\', '/');
            var name = Path.GetFileName(leaf);
            if (!string.IsNullOrEmpty(name)) return name;
        }
        return L10n.S(Keys.Main.FolderLeafFallback);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        => throw new NotSupportedException();
}
/// <summary>Nhãn trạng thái job → chuỗi đã dịch (State.Queued/Done/...). Thay cho PrintJob.StateText,
/// vốn trả tên enum thô nên UI 5 ngôn ngữ hiện "Queued/Converting/Spooling" bằng tiếng Anh.</summary>
public sealed class StateLabelConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        => value is Printonator.Core.Models.JobState st ? StateLabels.Text(st) : "";

    public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        => throw new NotSupportedException();
}
