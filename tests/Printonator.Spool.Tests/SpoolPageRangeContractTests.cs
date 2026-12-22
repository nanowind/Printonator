using Printonator.Core.Models;
using Printonator.Spool.Printing;
using Xunit;

namespace Printonator.Spool.Tests;

/// <summary>
/// Shell printto (engine CUỐI của mọi đường render) không có tham số trang: nhận page range rồi
/// in cả file và báo Done chính là lớp lỗi "in sai mà im lặng" mà UNSUPPORTED_OPTION sinh ra để chặn.
/// </summary>
public sealed class SpoolPageRangeContractTests
{
    private static PrintJob Job(PrintConfig cfg) => new()
    {
        FilePath = @"C:\khong-ton-tai.pdf",
        FileName = "khong-ton-tai.pdf",
        Format = "PDF",
        Config = cfg,
        PageCount = 10,
    };

    private static PrintConfig Cfg(string range = "All", PageParityFilter parity = PageParityFilter.All)
        => new() { PrinterName = "HP404", PageRange = range, Parity = parity };

    [Theory]
    [InlineData("3-5")]
    [InlineData("2")]
    [InlineData("1,3")]
    [InlineData("S2:1-3")]
    public async Task RejectsSpecificPageRange(string range)
    {
        // printto in CẢ file; nếu không chặn thì user xin 3 trang, nhận 10 trang, job báo Done.
        var r = await new SpoolPrintEngine().PrintAsync(Job(Cfg(range)), CancellationToken.None);

        Assert.False(r.IsSuccess);
        Assert.Equal(ErrorCodes.UnsupportedOption, r.Error!.Code);
    }

    [Theory]
    [InlineData("All")]
    [InlineData("")]
    public async Task WholeDocument_PassesTheGate(string range)
    {
        // Đối chứng: All/rỗng phải ĐI QUA gate (file không tồn tại → lỗi khác, KHÔNG phải UNSUPPORTED_OPTION).
        var r = await new SpoolPrintEngine().PrintAsync(Job(Cfg(range)), CancellationToken.None);

        Assert.NotEqual(ErrorCodes.UnsupportedOption, r.Error?.Code);
    }

}
