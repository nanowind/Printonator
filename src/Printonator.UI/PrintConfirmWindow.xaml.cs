using System.Windows;
using Printonator.Core;
using Printonator.Core.Models;
using Printonator.UI.Localization;

namespace Printonator.UI;

/// <summary>
/// Hộp thoại xác nhận trước khi in HÀNG LOẠT — hiện tổng tờ ước tính + máy in + lưu ý
/// (trường hợp ApplySelectedPrinter sẽ ghi đè máy in của mọi job). Người dùng In/Hủy.
/// Hẹn giờ: chỉ HIỆN khi ước tính vượt ngưỡng (xem caller) — tránh làm chậm lô nhỏ.
/// </summary>
public partial class PrintConfirmWindow : Window
{
    public bool Confirmed { get; private set; }

    private PrintConfirmWindow()
    {
        InitializeComponent();
    }

    /// <summary>Ước tính tổng số TỜ in (page×copies, chia cho PagesPerSheet). "Ước tính" vì một số loại
    /// file (Office) chưa có page count chính xác.
    /// LÔ CHƯA BIẾT SỐ TRANG thì tính ngân sách bảo thủ <see cref="PrintQueue.UnknownPageBudget"/> chứ
    /// KHÔNG phải 1 — nếu tính 1, lô 60 file TXT/CSV (PageCount 0) ước ra 60 tờ, lọt cổng xác nhận 100 tờ
    /// rồi in vài trăm tờ mà không hỏi. Cùng ngữ nghĩa với quota của PrintGuard.</summary>
    public static int EstimateSheets(IEnumerable<PrintJob> jobs)
    {
        var total = 0;
        foreach (var j in jobs)
        {
            var copies = Math.Max(j.Config.Copies, 1);
            var perSheet = Math.Max(j.Config.PagesPerSheet, 1);

            int perCopy;
            var wholeDocument = string.IsNullOrWhiteSpace(j.Config.PageRange)
                                || j.Config.PageRange.Equals("All", StringComparison.OrdinalIgnoreCase);

            if (j.PageCount <= 0 && wholeDocument)
            {
                // Chưa biết số trang + in cả file → chính xác là "không biết", dùng ngân sách bảo thủ
                // (cùng ngân sách quota của PrintGuard) thay vì 1 tờ — nếu không, lô lớn lọt cổng xác nhận.
                perCopy = PrintQueue.UnknownPageBudget;
            }
            else
            {
                var pages = j.ResolvePhysicalPages();
                perCopy = pages.IsSuccess
                    ? Math.Max(pages.Value!.Length, 1)
                    : Math.Max(j.PageCount, PrintQueue.UnknownPageBudget);
            }

            total += (int)Math.Ceiling((double)perCopy * copies / perSheet);
        }
        return total;
    }

    /// <summary>Mở hộp thoại; trả về true khi người dùng bấm "In".</summary>
    public static bool Show(Window owner, string printer, IReadOnlyList<PrintJob> jobs, int sheets)
    {
        var dlg = new PrintConfirmWindow { Owner = owner };
        dlg.BodyText.Text = L10n.F(Keys.Confirm.Body, jobs.Count, L10n.N(sheets));
        dlg.PrinterNote.Text = L10n.F(Keys.Confirm.PrinterNote, printer, jobs.Count);
        dlg.ShowDialog();
        return dlg.Confirmed;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        Confirmed = true;
        DialogResult = true;
        Close();
    }
}