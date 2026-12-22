using Printonator.Core.Models;
using Printonator.Core.Safety;
using Xunit;

namespace Printonator.Core.Tests;

/// <summary>
/// Guard ĐƯỜNG DẪN của MCP — trước 2026-12-22 guard chỉ kiểm máy in, nên một agent bị prompt-inject
/// (hoặc process bất kỳ gọi 127.0.0.1:3939) in được cả %USERPROFILE%\Documents: kênh rò rỉ vật lý.
/// Quan trọng: kiểm UNC phải chạy TRƯỚC File.Exists, vì File.Exists(@"\\attacker\share\x") đã bắn SMB.
/// </summary>
public sealed class GuardPathTests
{
    private static McpGuardConfig Cfg(params string[] roots) => new() { AllowedRoots = roots };

    [Fact]
    public void UncPath_IsRejected()
        => Assert.Equal(ErrorCodes.UnsupportedFormat, Cfg().ValidatePath(@"\\attacker\share\secret.pdf")?.Code);

    [Fact]
    public void DevicePath_IsRejected()
        => Assert.Equal(ErrorCodes.UnsupportedFormat, Cfg().ValidatePath(@"\\.\pipe\evil")?.Code);

    [Fact]
    public void ForwardSlashUnc_IsRejected()
        => Assert.Equal(ErrorCodes.UnsupportedFormat, Cfg().ValidatePath("//server/share/a.pdf")?.Code);

    [Fact]
    public void LocalPath_WithNoRootsConfigured_IsAllowed()
        => Assert.Null(Cfg().ValidatePath(@"C:\Users\public\a.pdf"));

    [Fact]
    public void PathInsideAllowedRoot_IsAllowed()
    {
        var root = Path.Combine(Path.GetTempPath(), "printonator-root");
        Assert.Null(Cfg(root).ValidatePath(Path.Combine(root, "sub", "a.pdf")));
    }

    [Fact]
    public void PathOutsideAllowedRoot_IsRejected()
    {
        var root = Path.Combine(Path.GetTempPath(), "printonator-root");
        Assert.Equal(ErrorCodes.PrinterNoPermission,
            Cfg(root).ValidatePath(Path.Combine(Path.GetTempPath(), "other", "a.pdf"))?.Code);
    }

    [Fact]
    public void RootPrefixWithoutSeparator_DoesNotMatchSiblingDirectory()
    {
        // "C:\data\print" KHÔNG được cho qua file "C:\data\printer\x.pdf".
        // Dùng thư mục thật để GetFullPath không đổi nghĩa đường dẫn.
        var parent = Path.Combine(Path.GetTempPath(), "printonator-prefix-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(parent, "print");
        var sibling = Path.Combine(parent, "printer", "x.pdf");
        Directory.CreateDirectory(root);

        try
        {
            Assert.Equal(ErrorCodes.PrinterNoPermission, Cfg(root).ValidatePath(sibling)?.Code);
        }
        finally
        {
            try { Directory.Delete(parent, recursive: true); } catch { }
        }
    }
}
