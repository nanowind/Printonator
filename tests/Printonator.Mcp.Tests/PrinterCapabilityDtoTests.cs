using Printonator.Core.Models;
using Printonator.Mcp;
using Xunit;

namespace Printonator.Mcp.Tests;

/// <summary>
/// Payload máy in phải phân biệt "driver báo không hỗ trợ" với "chưa đọc được". Trước đây chỉ có
/// `duplex`/`color` dạng bool nên cả hai cùng ra false, AI tưởng máy chắc chắn không làm được.
/// </summary>
public class PrinterCapabilityDtoTests
{
    private static PrinterInfo Printer(CapabilitySupport duplex, CapabilitySupport color) => new()
    {
        Name = "Test",
        DuplexSupport = duplex,
        ColorSupport = color,
    };

    [Fact]
    public void Unknown_khac_NotSupported_trong_payload()
    {
        var unknown = PrintTools.PrinterDto(Printer(CapabilitySupport.Unknown, CapabilitySupport.Unknown));
        var no = PrintTools.PrinterDto(Printer(CapabilitySupport.NotSupported, CapabilitySupport.NotSupported));

        Assert.Equal("unknown", unknown["duplexSupport"]);
        Assert.Equal("unknown", unknown["colorSupport"]);
        Assert.Equal("notSupported", no["duplexSupport"]);
        Assert.Equal("notSupported", no["colorSupport"]);

        // Bool cũ giữ nguyên hành vi: cả hai đều false, không được đổi (client cũ đang đọc trường này).
        Assert.Equal(false, unknown["duplex"]);
        Assert.Equal(false, no["duplex"]);
    }

    [Fact]
    public void Supported_ra_dung_ca_hai_dang()
    {
        var dto = PrintTools.PrinterDto(Printer(CapabilitySupport.Supported, CapabilitySupport.Supported));

        Assert.Equal("supported", dto["duplexSupport"]);
        Assert.Equal("supported", dto["colorSupport"]);
        Assert.Equal(true, dto["duplex"]);
        Assert.Equal(true, dto["color"]);
    }

    [Fact]
    public void CapabilityText_on_dinh_voi_ten_enum()
    {
        Assert.Equal("supported", PrintTools.CapabilityText(CapabilitySupport.Supported));
        Assert.Equal("notSupported", PrintTools.CapabilityText(CapabilitySupport.NotSupported));
        Assert.Equal("unknown", PrintTools.CapabilityText(CapabilitySupport.Unknown));
    }
}
