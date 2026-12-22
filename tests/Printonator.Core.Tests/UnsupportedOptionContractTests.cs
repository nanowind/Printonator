using Printonator.Core;
using Printonator.Core.Models;
using Xunit;

namespace Printonator.Core.Tests;

/// <summary>
/// Hợp đồng "engine KHÔNG áp được option thì TỪ CHỐI, không in sai im lặng" — tầng queue/resolver.
/// (Phần shell printto nằm ở Printonator.Spool.Tests/SpoolPageRangeContractTests.cs.)
/// </summary>
public class UnsupportedOptionContractTests
{
    private static PrintJob Job(string pageRange = "All", PageParityFilter parity = PageParityFilter.All,
        string format = "PDF") => new()
        {
            FilePath = @"C:\khong-ton-tai.pdf",
            FileName = "khong-ton-tai.pdf",
            Format = format,
            Config = new PrintConfig { PrinterName = "HP404", PageRange = pageRange, Parity = parity },
            PageCount = 10,
        };

    [Theory]
    [InlineData("abc")]
    [InlineData("999")]
    [InlineData("0")]
    [InlineData("S9:1-3")]
    public async Task Queue_InvalidPageRange_FailsInsteadOfPrintingWholeFile(string range)
    {
        // Range không đọc được / vượt số trang / section không tồn tại: resolver CHECKED phải trả
        // lỗi, không trả null ("in cả file"). Lưu ý "5-1" là range ĐẢO và ĐƯỢC HỖ TRỢ (chuẩn hoá
        // thành 1..5) — đừng đưa vào đây, xem PageRangeTests.
        var job = Job(pageRange: range);
        var r = job.ResolvePhysicalPages();

        Assert.False(r.IsSuccess);
        await Task.CompletedTask;
    }

    [Theory]
    [InlineData("All")]
    [InlineData("")]
    public void WholeDocument_IsNotTreatedAsRange(string range)
    {
        // Đối chứng: All/rỗng KHÔNG bị chặn — nếu chặn cả All thì mọi job PDF đều chết.
        var pages = Job(pageRange: range).ResolvePhysicalPages();
        Assert.True(pages.IsSuccess);
        Assert.Equal(10, pages.Value!.Length);
    }
}
