using Printonator.Core;
using Printonator.Core.Models;
using Xunit;

namespace Printonator.UITests;

/// <summary>
/// <c>PrintConfirmWindow.EstimateSheets</c> là cổng quyết định có bật hộp xác nhận "lô lớn" hay không.
/// Bản cũ tính job CHƯA BIẾT số trang là 1 tờ ⇒ 60 file TXT/CSV (PageCount = 0) ước ra 60 tờ, lọt
/// ngưỡng 100 tờ rồi in vài trăm tờ mà không hỏi. Bản mới dùng ngân sách bảo thủ như quota.
/// </summary>
public class EstimateSheetsTests
{
    private static PrintJob Job(int pageCount, int copies = 1, int pagesPerSheet = 1,
        string pageRange = "All", string format = "TXT") => new()
        {
            FilePath = @"C:\x." + format.ToLowerInvariant(),
            FileName = "x." + format.ToLowerInvariant(),
            Format = format,
            Config = new PrintConfig { PrinterName = "HP404", Copies = copies, PagesPerSheet = pagesPerSheet, PageRange = pageRange },
            PageCount = pageCount,
        };

    [Fact]
    public void KnownPageCount_UsesActualPages()
        => Assert.Equal(10, Printonator.UI.PrintConfirmWindow.EstimateSheets([Job(10)]));

    [Fact]
    public void CopiesMultiplySheets()
        => Assert.Equal(20, Printonator.UI.PrintConfirmWindow.EstimateSheets([Job(10, copies: 2)]));

    [Fact]
    public void NUpDividesSheetsRoundingUp()
        => Assert.Equal(3, Printonator.UI.PrintConfirmWindow.EstimateSheets([Job(10, pagesPerSheet: 4)]));

    [Fact]
    public void UnknownPageCount_ChargesConservativeBudget_NotOneSheet()
    {
        // Đây là hồi quy thật: 0 trang + in cả file phải tính UnknownPageBudget, không phải 1.
        var sheets = Printonator.UI.PrintConfirmWindow.EstimateSheets([Job(pageCount: 0)]);
        Assert.Equal(PrintQueue.UnknownPageBudget, sheets);
        Assert.True(sheets > 1, "Job chưa biết số trang không được tính là 1 tờ");
    }

    [Fact]
    public void ManyUnknownFiles_CrossTheLargeBatchGate()
    {
        // 60 file TXT chưa đếm trang: ước lượng phải VƯỢT 100 tờ để hộp xác nhận bật lên.
        var jobs = Enumerable.Range(0, 60).Select(_ => Job(0)).ToList();
        Assert.True(Printonator.UI.PrintConfirmWindow.EstimateSheets(jobs) > 100);
    }

    [Fact]
    public void ExplicitPageRange_WithUnknownCount_IsExactNotBudget()
    {
        // Range "1-5" là con số CHÍNH XÁC (5 trang) dù chưa biết file dài bao nhiêu — không cần ngân
        // sách bảo thủ. Ngân sách chỉ dành cho "in cả file mà chưa đếm được".
        Assert.Equal(5, Printonator.UI.PrintConfirmWindow.EstimateSheets([Job(0, pageRange: "1-5")]));
        // Nhưng in cả file thì vẫn bảo thủ.
        Assert.Equal(PrintQueue.UnknownPageBudget,
            Printonator.UI.PrintConfirmWindow.EstimateSheets([Job(0, pageRange: "All")]));
    }

    [Fact]
    public void EmptyBatch_IsZero()
        => Assert.Equal(0, Printonator.UI.PrintConfirmWindow.EstimateSheets([]));
}
