using Printonator.Core.Models;

namespace Printonator.Core.Tests;

/// <summary>
/// Page range khi CHƯA biết số trang (job vừa thêm, PageCount = 0).
///
/// Bug 2026-11-27: dialog chọn trang validate bằng cận `Math.Max(PageCount,1)` = 1 → file 10 trang
/// nhập "1-3" bị chặn "ngoài phạm vi (1-1)". Không ai đếm trang ở bước này, nên cận trên phải ĐỂ MỞ;
/// cận thật do engine kiểm sau khi đếm (Word) — và nếu vẫn không đếm được thì PHẢI báo lỗi,
/// không được in cả file.
/// </summary>
public sealed class PageRangeUnknownCountTests
{
    private static PrintJob Job(int pageCount, string range) => new()
    {
        FilePath = @"C:\x.docx",
        FileName = "x.docx",
        Format = "DOCX",
        PageCount = pageCount,
        Config = new PrintConfig { PageRange = range },
    };

    [Fact]
    public void Chua_biet_so_trang_van_cho_nhap_range_hop_le()
    {
        var r = Job(0, "1-3").ResolvePhysicalPages();
        Assert.True(r.IsSuccess, r.Error?.Message);
        Assert.Equal([1, 2, 3], r.Value);
    }

    [Fact]
    public void Chua_biet_so_trang_van_chan_cu_phap_sai()
    {
        Assert.False(Job(0, "1-").ResolvePhysicalPages().IsSuccess);
        Assert.False(Job(0, "abc").ResolvePhysicalPages().IsSuccess);
        Assert.False(Job(0, "1,,3").ResolvePhysicalPages().IsSuccess);
    }

    [Fact]
    public void Biet_so_trang_van_kiem_can_tren_nhu_cu()
    {
        var r = Job(10, "1-3").ResolvePhysicalPages();
        Assert.True(r.IsSuccess);
        Assert.False(Job(1, "2-3").ResolvePhysicalPages().IsSuccess);   // vượt cận thật → vẫn chặn
        Assert.False(Job(10, "1-20").ResolvePhysicalPages().IsSuccess);
    }

    [Fact]
    public void Khong_biet_so_trang_ma_nhap_last_van_bao_loi_ro()
    {
        var r = Job(0, "last").ResolvePhysicalPages();
        Assert.False(r.IsSuccess);
        Assert.Equal("INVALID_PAGE_RANGE", r.Error!.Code);
    }

    /// <summary>Cận trên để MỞ (int.MaxValue) không được thành đường cấp phát mảng khổng lồ:
    /// "1-999999999" phải bị từ chối NGAY, trước khi duyệt vòng lặp (bug do fix 2026-11-27 nới cận).</summary>
    [Theory]
    [InlineData("1-999999999")]
    [InlineData("1-1000000")]
    [InlineData("1-10001")]
    [InlineData("1-2147483647")]
    public void Range_khong_lo_het_bo_nho(string range)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = Job(0, range).ResolvePhysicalPages();
        sw.Stop();
        Assert.False(r.IsSuccess);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"mất {sw.ElapsedMilliseconds} ms — có dấu hiệu duyệt mảng lớn");
    }

    [Fact]
    public void Range_dai_nhung_hop_le_trong_tran_van_qua()
    {
        var r = Job(0, "1-10000").ResolvePhysicalPages();
        Assert.True(r.IsSuccess, r.Error?.Message);
        Assert.Equal(10000, r.Value!.Length);
    }
}
