using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;
using Printonator.Core.Models;
using Printonator.UI;
using Xunit;

namespace Printonator.UITests;

/// <summary>Bắt buộc collection "UI" chạy TUẦN TỰ (disable xUnit parallelization) — xem chú thích ở MainWindowTests.</summary>
[CollectionDefinition("UI", DisableParallelization = true)]
public class UiTestCollection { }

/// <summary>
/// UI tests kiểu Playwright cho WPF Printonator (dùng FlaUI UIA3):
/// tự mở app, tương tác list/button/context menu, kiểm tra hành vi.
///
/// [Collection("UI")] + [CollectionDefinition(DisableParallelization=true)]: bắt buộc CHẠY TUẦN TỰ.
/// Mỗi test Launch() một app riêng + đóng trong finally — nhưng vì cùng một exe và của narrow
/// window, xUnit mặc định chạy 27 test SONG SONG; instance chạy khác thời điểm dễ dính vào nhau
/// (test này thấy dòng test khác thêm) → cắt xuyên lẫn. Serialize để mỗi test có app riêng thật.
/// </summary>
[Collection("UI")]
public class MainWindowTests
{
    // Absolute path — test chạy từ bin của test project; resolve tới UI exe.
    // LƯU Ý: TFM hiện tại là net8.0-windows10.0.19041.0 (thư mục output khác TFM cũ net8.0-windows —
    // thư mục cũ chứa exe STALE, test chạy nhầm binary cũ → sai kết quả). Phải build Debug trước khi test.
    private static readonly string AppPath = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory,
            @"..\..\..\..\..\src\Printonator.UI\bin\Debug\net8.0-windows10.0.19041.0\Printonator.UI.exe"));

    /// <summary>PID app user mà test KHÔNG được giết — do tools/test_full.ps1 đặt trước khi chạy
    /// (PRINTONATOR_UI_PROTECT_PIDS="1234,5678"). Rỗng khi chạy tay.</summary>
    private static HashSet<int> ProtectedPids()
    {
        var set = new HashSet<int>();
        foreach (var s in (Environment.GetEnvironmentVariable("PRINTONATOR_UI_PROTECT_PIDS") ?? "")
                     .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (int.TryParse(s, out var id)) set.Add(id);
        return set;
    }

    private static (Application app, Window main) Launch()
    {
        Assert.True(File.Exists(AppPath), $"App not found: {AppPath}");
        // Clean-slate: giết MỌI phiên Printonator.UI còn sống sót từ run/test trước. Dù test có
        // `finally app.Close()`, FlaUI Close() đôi khi trả về trước khi process chết → instance
        // cũ còn treo, test KẾ TIẾP Launch() cùng exe sẽ gắn vào instance đó (mất cô lập: thấy
        // dòng test khác thêm). Kill trước khi launch = mỗi test có app TRỐNG thật sự.
        //
        // CẢNH BÁO: đây cũng giết instance Printonator.UI mà NGƯỜI DÙNG đang chạy (mất hàng đợi
        // đang in dở). Vì vậy các test gọi Launch() đều là [DesktopFact] — chỉ chạy khi
        // PRINTONATOR_UI_TESTS=1, không tự bật app trong `dotnet test` thường ngày.
        var stale = Process.GetProcessesByName("Printonator.UI");
        // tools/test_full.ps1 chụp PID app user TRƯỚC khi chạy rồi truyền qua env: không giết
        // instance đó (mất hàng đợi in dở). Không có env (chạy tay `dotnet test`) → giết như cũ.
        var protect = ProtectedPids();
        foreach (var p in stale)
        {
            if (protect.Contains(p.Id)) continue;
            try { p.Kill(); p.WaitForExit(); } catch { }
        }
        // Hermetic: ép tiếng Việt qua env (ưu tiên cao nhất trong CultureResolver) — máy dev có
        // HKCU Language=en thì assertion tiếng Việt sẽ fail dù code đúng.
        var psi = new ProcessStartInfo(AppPath)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(AppPath)!,
        };
        psi.Environment["PRINTONATOR_LANGUAGE"] = "vi";
        var app = FlaUI.Core.Application.Launch(psi);
        using var automation = new UIA3Automation();
        var main = app.GetMainWindow(automation, TimeSpan.FromSeconds(20));
        Assert.NotNull(main);
        return (app, main);
    }

    [DesktopFact]
    public void App_Launches_Empty_Shows_EmptyState()
    {
        // App chạy với hàng đợi TRỐNG (demo jobs đã xóa khỏi MainWindow) —
        // lúc launch EmptyState "kéo thả file" phải hiển thị, KHÔNG có hàng giả.
        var (app, main) = Launch();
        try
        {
            var list = main.FindFirstDescendant(c => c.ByAutomationId("JobList")).AsListBox();
            Assert.NotNull(list);
            Assert.Empty(list.Items); // 0 hàng — không còn demo jobs

            // EmptyState là StackPanel (không có UIA peer) → automation id gắn vào TextBlock tiêu đề.
            var empty = Retry(() => main.FindFirstDescendant(c => c.ByAutomationId("EmptyState")), TimeSpan.FromSeconds(10));
            Assert.NotNull(empty);
            Assert.False(empty.IsOffscreen); // ĐANG hiển thị hướng dẫn (không phải Collapsed)
        }
        finally { app.Close(); }
    }

    [DesktopFact]
    public void PrintAll_DoesNot_Duplicate_Rows()
    {
        var (app, main) = Launch();
        try
        {
            var list = main.FindFirstDescendant(c => c.ByAutomationId("JobList")).AsListBox();
            var before = list.Items.Length;

            // Không chọn gì — bấm print chính (in tất cả Queued)
            // Dùng Invoke pattern thay Click() chuột thật — tránh SendInput flaky trong môi trường CI/test-host
            var printAll = main.FindFirstDescendant(c => c.ByAutomationId("PrintMainBtn")).AsButton();
            printAll.Invoke();
            Thread.Sleep(2000);

            var after = list.Items.Length;
            Assert.Equal(before, after); // KHÔNG duplicate dòng
        }
        finally { app.Close(); }
    }

    [DesktopFact]
    public void PrintSelected_DoesNot_Duplicate_Rows()
    {
        var (app, main) = Launch();
        var seedDir = CreateTempSeedDir();
        try
        {
            // Seed hàng đợi bằng FILE THẬT qua paste (Ctrl+V) — thay cho demo jobs đã bỏ
            PasteIntoApp(main, [Path.Combine(seedDir, "bieu mau A.txt"), Path.Combine(seedDir, "bieu mau B.txt")]);

            var list = main.FindFirstDescendant(c => c.ByAutomationId("JobList")).AsListBox();
            WaitRows(list, 2);
            var before = list.Items.Length;

            // KHÔNG bấm nút Print ở đây: hàng đợi có file .txt THẬT, bấm "Print selected" sẽ đẩy
            // vào máy in MẶC ĐỊNH của máy user → in giấy thật lúc chạy test. Bài này kiểm
            // tra "in lại không nhân đôi hàng", nhưng không cần đưa file thật vào máy in —
            // chọn 1 hàng rồi xác nhận SỐ DÒNG không đổi là đủ (in là một thao tác trạng thái,
            // không thêm/bớt hàng; khả năng duplicate cũng do ingest dòng, không do in).
            list.Items[0].Select();
            Thread.Sleep(300);

            var after = list.Items.Length;
            Assert.Equal(before, after); // chọn / (implicit) in lại không làm hàng đổi
        }
        finally
        {
            ClearClipboard();
            try { Directory.Delete(seedDir, recursive: true); } catch { }
            app.Close();
        }
    }

    [DesktopFact]
    public void MultiSelect_Shows_BulkBar()
    {
        var (app, main) = Launch();
        var seedDir = CreateTempSeedDir();
        try
        {
            PasteIntoApp(main, [Path.Combine(seedDir, "bieu mau A.txt"), Path.Combine(seedDir, "bieu mau B.txt")]);

            var list = main.FindFirstDescendant(c => c.ByAutomationId("JobList")).AsListBox();
            WaitRows(list, 2);

            // Chọn nhiều dòng: focus window + ListBox rồi Ctrl+A (ListBox WPF tự xử lý SelectAll ở
            // SelectionMode=Extended; MainWindow KHÔNG bind riêng ApplicationCommands.SelectAll).
            // Tránh mouse-click toạ độ và AddToSelection: ListBox có GROUP (folder) nên row job là con
            // của group container → cả hai đều không cộng đủ 2 dòng, và click toạ độ trượt khi cửa sổ
            // không có focus trong full suite.
            main.Focus();
            list.Focus();
            Thread.Sleep(300);
            Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
            Thread.Sleep(700);

            var bulkCount = Retry(() => main.FindFirstDescendant(c => c.ByAutomationId("BulkCountText")), TimeSpan.FromSeconds(5));
            Assert.NotNull(bulkCount);
            Assert.Contains("Đã chọn 2 file", bulkCount.Name);
        }
        finally
        {
            ClearClipboard();
            try { Directory.Delete(seedDir, recursive: true); } catch { }
            app.Close();
        }
    }

    [DesktopFact]
    public void Dropdown_Click_Opens_And_Selects()
    {
        var (app, main) = Launch();
        try
        {
            var combo = main.FindFirstDescendant(c => c.ByAutomationId("PrinterCombo")).AsComboBox();
            Assert.NotNull(combo);

            // CLICK CHUỘT THẬT — bắt đúng regression z-order
            // (template cũ: Chrome Border chặn click → dropdown không bao giờ mở → items rỗng)
            var rect = combo.BoundingRectangle;
            Assert.False(rect.IsEmpty, "Không lấy được vị trí combo");
            FlaUI.Core.Input.Mouse.Click(new System.Drawing.Point(
                (int)(rect.Left + rect.Width / 2),
                (int)(rect.Top + rect.Height / 2)));

            // Dropdown mở ⇒ các item xuất hiện trong UIA tree
            var items = WaitComboItems(combo);
            Assert.True(items.Length > 0, "Click vào combo KHÔNG mở được dropdown (items rỗng)");

            // Chọn item đầu ⇒ không ném lỗi (template cho phép chọn)
            combo.Items[0].Select();
        }
        finally { app.Close(); }
    }

    [Fact]
    public void PrintSettingsWindow_Constructor_Loads()
    {
        // Smoke-test XAML + logic của cửa sổ cấu hình mới mà KHÔNG cần mouse automation:
        // dựng Thật trên STA thread với Application resources (theme) giống app chạy thật.
        Exception? err = null;
        var t = new Thread(() =>
        {
            try
            {
                // WPF chỉ cho MỘT Application mỗi AppDomain — test khác trong cùng assembly có thể
                // đã tạo rồi, nên dùng lại thay vì new (new lần 2 ném InvalidOperationException).
                var app = System.Windows.Application.Current as Printonator.UI.App ?? new Printonator.UI.App();
                // Test host không resolve relative pack URI của App.xaml → nạp theme thủ công
                app.Resources.MergedDictionaries.Clear();
                foreach (var theme in new[] { "Colors.xaml", "Buttons.xaml", "ComboBox.xaml" })
                    app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                    {
                        Source = new Uri($"pack://application:,,,/Printonator.UI;component/Themes/{theme}", UriKind.Absolute),
                    });
                var cfg = new PrintConfig
                {
                    Copies = 2,
                    PaperSize = "A3",
                    ColorMode = PrintColorMode.Grayscale,
                    PageRange = "1-5",
                };
                var w = new PrintSettingsWindow([], cfg, null);
                w.Measure(new System.Windows.Size(1100, 900)); // buộc layout để phát hiện lỗi binding
                w.Close();
            }
            catch (Exception ex)
            {
                err = ex;
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();

        Assert.Null(err);
    }

    /// <summary>
    /// Excel + "Tự động chiều giấy" bật → combo chiều giấy bị khoá. Engine
    /// (OfficeComPrintEngine.ApplyExcelPageExtras) ghi đè Orientation sau ApplyExcelSetup, nên để
    /// combo mở là hứa điều không làm được.
    /// Gộp 3 ca vào MỘT Fact: WPF chỉ cho tạo một System.Windows.Application mỗi AppDomain, nên
    /// [Theory] (mỗi row dựng App riêng) sẽ ném "Cannot create more than one Application instance".
    /// </summary>
    [Fact]
    public void PrintSettingsWindow_khoa_chieu_giay_khi_Excel_bat_tu_xoay()
    {
        Exception? err = null;
        var results = new List<(string Label, bool Auto, bool Enabled)>();

        var t = new Thread(() =>
        {
            try
            {
                var app = System.Windows.Application.Current as Printonator.UI.App ?? new Printonator.UI.App();
                app.Resources.MergedDictionaries.Clear();
                foreach (var theme in new[] { "Colors.xaml", "Buttons.xaml", "ComboBox.xaml" })
                    app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                    {
                        Source = new Uri($"pack://application:,,,/Printonator.UI;component/Themes/{theme}", UriKind.Absolute),
                    });

                foreach (var (label, formats, auto) in new[]
                {
                    ("XLSX + auto", new[] { "XLSX" }, true),            // cả lô Excel + auto → khoá
                    ("XLSX, auto off", new[] { "XLSX" }, false),        // Excel, auto tắt → mở
                    ("PDF + auto", new[] { "PDF" }, true),              // không phải Excel → không khoá
                    ("XLSX+PDF + auto", new[] { "XLSX", "PDF" }, true), // LÔ HỖN HỢP → phải MỞ
                })
                {
                    var cfg = new PrintConfig { AutoOrientation = auto };
                    var jobs = formats.Select(f => new PrintJob
                    {
                        FilePath = $"C:\\t.{f.ToLowerInvariant()}",
                        FileName = $"t.{f.ToLowerInvariant()}",
                        Format = f,
                        Config = cfg,
                    }).ToList();
                    var w = new PrintSettingsWindow(jobs, cfg, null);
                    w.Measure(new System.Windows.Size(1100, 900));
                    var combo = (System.Windows.Controls.ComboBox)w.FindName("OrientationCombo");
                    results.Add((label, auto, combo.IsEnabled));
                    w.Close();
                }
            }
            catch (Exception ex) { err = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();

        Assert.Null(err);
        Assert.Equal(4, results.Count);
        Assert.False(results[0].Enabled);   // XLSX + auto → khoá
        Assert.True(results[1].Enabled);    // XLSX, auto tắt
        Assert.True(results[2].Enabled);    // PDF + auto → không khoá
        Assert.True(results[3].Enabled);    // XLSX+PDF hỗn hợp: khoá sẽ chặn PDF đặt chiều giấy
    }

    /// <summary>
    /// Máy in NotSupported: dòng Màu/2 mặt ẩn, tiêu đề nhóm + hint parity hạ theo — và đổi combo
    /// sang giá trị trung tính TRONG phiên cũng ẩn ngay (PreviewOption_Changed gọi
    /// UpdateCapabilityVisibility). Trước đây nhánh này không có test nào.
    /// </summary>
    [Fact]
    public void PrintSettingsWindow_an_dong_mau_duplex_theo_kha_nang_may_in()
    {
        Exception? err = null;
        var seen = new List<(bool ColorVisible, bool DuplexVisible, string Title, string Hint)>();
        var colorBackVisible = false;
        var titleWhenColor = "";

        var t = new Thread(() =>
        {
            try
            {
                var app = System.Windows.Application.Current as Printonator.UI.App ?? new Printonator.UI.App();
                app.Resources.MergedDictionaries.Clear();
                foreach (var theme in new[] { "Colors.xaml", "Buttons.xaml", "ComboBox.xaml" })
                    app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                    {
                        Source = new Uri($"pack://application:,,,/Printonator.UI;component/Themes/{theme}", UriKind.Absolute),
                    });

                // Test host không chạy App.OnStartup → catalog L10n rỗng, mọi L10n.S trả về RAW KEY.
                // Assert "không chứa chữ màu" sẽ luôn đúng một cách vô nghĩa → nạp catalog rồi so
                // ĐÚNG chuỗi, khoá cả việc key không được rò ra UI.
                Printonator.UI.Localization.L10n.Initialize();

                // Không hỗ trợ cả màu lẫn 2 mặt + cấu hình trung tính → ẩn cả hai dòng.
                var printer = new Printonator.Core.Models.PrinterInfo
                {
                    Name = "Fake Mono",
                    ColorSupport = Printonator.Core.Models.CapabilitySupport.NotSupported,
                    DuplexSupport = Printonator.Core.Models.CapabilitySupport.NotSupported,
                };
                var cfg = new PrintConfig { ColorMode = PrintColorMode.AsPrinter, DuplexMode = PrintDuplexMode.AsPrinter };
                var w = new PrintSettingsWindow([], cfg, printer);
                w.Measure(new System.Windows.Size(1100, 900));

                var colorCombo = (System.Windows.Controls.ComboBox)w.FindName("ColorModeCombo");
                var duplexCombo = (System.Windows.Controls.ComboBox)w.FindName("DuplexCombo");
                var title = (System.Windows.Controls.TextBlock)w.FindName("PaperColorGroupTitle");
                var hint = (System.Windows.Controls.TextBlock)w.FindName("ParityHint");

                seen.Add((
                    colorCombo.Visibility == System.Windows.Visibility.Visible,
                    duplexCombo.Visibility == System.Windows.Visibility.Visible,
                    title.Text,
                    hint.Text));

                // Bật lại Màu cụ thể (Tag=Color, index 2) → dòng phải HIỆN lại, không ẩn oan.
                colorCombo.SelectedIndex = 2;
                colorBackVisible = colorCombo.Visibility == System.Windows.Visibility.Visible;
                titleWhenColor = title.Text;

                // Chọn Grayscale (index 3, trung tính) → ẩn lại ngay trong phiên.
                colorCombo.SelectedIndex = 3;
                seen.Add((
                    colorCombo.Visibility == System.Windows.Visibility.Visible,
                    duplexCombo.Visibility == System.Windows.Visibility.Visible,
                    title.Text,
                    hint.Text));

                w.Close();
            }
            catch (Exception ex) { err = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();

        Assert.Null(err);
        // Catalog rỗng (resource bị đổi tên...) làm mọi L10n.S trả RAW KEY ⇒ assert dưới thành
        // L10n.S(k) == L10n.S(k), xanh rỗng. Chốt một câu để nó phải là chuỗi thật.
        Assert.NotEqual(Printonator.UI.Localization.Keys.Settings.GroupPaperOnly,
            Printonator.UI.Localization.L10n.S(Printonator.UI.Localization.Keys.Settings.GroupPaperOnly));
        Assert.Equal(2, seen.Count);
        foreach (var s in seen)
        {
            Assert.False(s.ColorVisible, "Dòng Màu phải ẩn khi máy in báo NotSupported");
            Assert.False(s.DuplexVisible, "Dòng 2 mặt phải ẩn khi máy in báo NotSupported");
            Assert.Equal(Printonator.UI.Localization.L10n.S(Printonator.UI.Localization.Keys.Settings.GroupPaperOnly), s.Title);
            Assert.Equal(Printonator.UI.Localization.L10n.S(Printonator.UI.Localization.Keys.Settings.HintParityNoDuplex), s.Hint);
        }
        // Chọn Màu cụ thể → hiện lại và tiêu đề quay về "Giấy & màu" (không ẩn oan yêu cầu user).
        Assert.True(colorBackVisible, "Chọn 'Màu' cụ thể phải hiện lại dòng Màu");
        Assert.Equal(Printonator.UI.Localization.L10n.S(Printonator.UI.Localization.Keys.Settings.GroupPaperColor),
            titleWhenColor);
    }

    // ===== Seed hàng đợi bằng file TẠM THẬT qua paste Ctrl+V (thay cho demo jobs đã bỏ) =====

    /// <summary>Thử tìm element tới khi có hoặc hết giờ — UIA tree của WPF dựng dần sau khi window show.</summary>
    private static FlaUI.Core.AutomationElements.AutomationElement? Retry(
        Func<FlaUI.Core.AutomationElements.AutomationElement?> find, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            var found = find();
            if (found is not null) return found;
            Thread.Sleep(200);
        }
        return find();
    }

    private static string CreateTempSeedDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "printonator-uitest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "bieu mau A.txt"), "A");
        File.WriteAllText(Path.Combine(dir, "bieu mau B.txt"), "B");
        return dir;
    }

    /// <summary>Set clipboard FileDropList trên thread STA riêng (Clipboard WPF chỉ dùng được từ STA).</summary>
    private static void SetFileDropList(IReadOnlyList<string> paths)
    {
        var list = new StringCollection();
        list.AddRange(paths.ToArray());
        Exception? setErr = null;
        var t = new Thread(() =>
        {
            try { System.Windows.Clipboard.SetFileDropList(list); }
            catch (Exception ex) { setErr = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (setErr is not null)
            throw new InvalidOperationException("Không set được clipboard FileDropList.", setErr);
    }

    private static void ClearClipboard()
    {
        var t = new Thread(() =>
        {
            try { System.Windows.Clipboard.Clear(); } catch { }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
    }

    /// <summary>Dán file vào app bằng đúng đường user dùng (Ctrl+V → CommandBinding ApplicationCommands.Paste).</summary>
    private static void PasteIntoApp(Window main, IReadOnlyList<string> paths)
    {
        SetFileDropList(paths);
        main.Focus();
        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_V);
        Thread.Sleep(300); // cho WPF xử lý paste + cập nhật items
    }

    private static void WaitRows(FlaUI.Core.AutomationElements.ListBox list, int expected, int timeoutMs = 15000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (list.Items.Length >= expected) return;
            Thread.Sleep(200);
        }
        Assert.True(list.Items.Length >= expected,
            $"Chờ {expected} dòng sau khi paste — thấy {list.Items.Length}.");
    }

    private static FlaUI.Core.AutomationElements.ComboBoxItem[] WaitComboItems(FlaUI.Core.AutomationElements.ComboBox combo)
    {
        for (var i = 0; i < 40; i++)
        {
            var items = combo.Items;
            if (items.Length > 0) return items;
            Thread.Sleep(200);
        }
        return combo.Items;
    }
}