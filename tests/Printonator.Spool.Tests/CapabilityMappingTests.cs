using System.Collections.ObjectModel;
using System.Printing;
using Printonator.Core.Models;
using Printonator.Spool.Printing;

namespace Printonator.Spool.Tests;

/// <summary>
/// Ánh xạ khả năng driver → 3 trạng thái UI. Bug cũ: nhánh "Unknown" bị gộp vào "không hỗ trợ" thì UI
/// ẩn nhầm dòng Màu/Hai mặt của máy in thật sự hỗ trợ. Thứ tự nhánh là HỢP ĐỒNG, nên khoá từng trường hợp.
/// </summary>
public class CapabilityMappingTests
{
    private static ReadOnlyCollection<Duplexing> Duplex(params Duplexing[] values) => new(values);
    private static ReadOnlyCollection<OutputColor> Color(params OutputColor[] values) => new(values);

    [Fact]
    public void Duplex_rong_la_Unknown_khong_phai_KhongHoTro()
        => Assert.Equal(CapabilitySupport.Unknown,
            PrinterService.MapDuplexSupport(new ReadOnlyCollection<Duplexing>([])));

    [Fact]
    public void Duplex_null_la_Unknown()
        => Assert.Equal(CapabilitySupport.Unknown, PrinterService.MapDuplexSupport(null));

    [Fact]
    public void Duplex_chi_LongEdge_la_Supported()
        => Assert.Equal(CapabilitySupport.Supported, PrinterService.MapDuplexSupport(Duplex(Duplexing.TwoSidedLongEdge)));

    [Fact]
    public void Duplex_chi_ShortEdge_la_Supported()
        => Assert.Equal(CapabilitySupport.Supported, PrinterService.MapDuplexSupport(Duplex(Duplexing.TwoSidedShortEdge)));

    [Fact]
    public void Duplex_chi_Simplex_la_KhongHoTro()
        => Assert.Equal(CapabilitySupport.NotSupported, PrinterService.MapDuplexSupport(Duplex(Duplexing.OneSided)));

    [Fact]
    public void Duplex_Unknown_uu_tien_hon_KhongHoTro()
        => Assert.Equal(CapabilitySupport.Unknown, PrinterService.MapDuplexSupport(Duplex(Duplexing.OneSided, Duplexing.Unknown)));

    [Fact]
    public void Duplex_Unknown_ben_canh_Supported_van_la_Supported()
        => Assert.Equal(CapabilitySupport.Supported, PrinterService.MapDuplexSupport(Duplex(Duplexing.Unknown, Duplexing.TwoSidedLongEdge)));

    [Fact]
    public void Color_rong_la_Unknown()
        => Assert.Equal(CapabilitySupport.Unknown,
            PrinterService.MapColorSupport(new ReadOnlyCollection<OutputColor>([])));

    [Fact]
    public void Color_null_la_Unknown()
        => Assert.Equal(CapabilitySupport.Unknown, PrinterService.MapColorSupport(null));

    [Fact]
    public void Color_chi_Grayscale_la_KhongHoTro()
        => Assert.Equal(CapabilitySupport.NotSupported, PrinterService.MapColorSupport(Color(OutputColor.Grayscale)));

    [Fact]
    public void Color_chi_Grayscale_kem_Unknown_la_Unknown()
        => Assert.Equal(CapabilitySupport.Unknown, PrinterService.MapColorSupport(Color(OutputColor.Grayscale, OutputColor.Unknown)));

    [Fact]
    public void Color_Unknown_ben_canh_Color_van_la_Supported()
        => Assert.Equal(CapabilitySupport.Supported, PrinterService.MapColorSupport(Color(OutputColor.Unknown, OutputColor.Color)));
}
