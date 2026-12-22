using Printonator.Core;
using Printonator.Core.Models;
using Xunit;

namespace Printonator.Core.Tests;

/// <summary>
/// Test engine registry trong PrintQueue: chọn engine theo CanHandle(format),
/// ưu tiên thứ tự đăng ký; fallback engine đầu khi không ai nhận format.
/// </summary>
public class EngineRegistryTests
{
    [Fact]
    public async Task PickEngine_UsesFirstMatchingFormat()
    {
        var q = new PrintQueue();
        var office = new TestHelpers.FakeEngine(f => f is "DOCX" or "XLSX");
        var shell = new TestHelpers.FakeEngine(_ => true);
        q.RegisterEngine(office);
        q.RegisterEngine(shell);

        var docx = MakeJob("a.docx", "DOCX");
        q.Enqueue(docx);
        await TestHelpers.WaitUntilAsync(() => docx.State == JobState.Done);

        // KHOÁ ĐÚNG ENGINE NÀO CHẠY: trước đây test chỉ chờ Done nên đổi thứ tự đăng ký
        // (shell nhận trước) vẫn xanh — mà đó chính là thứ tự quyết định toàn bộ hành vi option.
        Assert.Equal(1, office.Calls);
        Assert.Equal(0, shell.Calls);

        var pdf = MakeJob("b.pdf", "PDF");
        q.Enqueue(pdf);
        await TestHelpers.WaitUntilAsync(() => pdf.State == JobState.Done);

        Assert.Equal(1, office.Calls);   // office CanHandle("PDF") = false → không nhận
        Assert.Equal(1, shell.Calls);    // shell nhận PDF
        q.Dispose();
    }

    [Fact]
    public async Task FallbackEngine_Used_WhenFormatUnmatched()
    {
        var q = new PrintQueue();
        var office = new TestHelpers.FakeEngine(f => f == "DOCX");
        var shell = new TestHelpers.FakeEngine(_ => true);
        q.RegisterEngine(office);
        q.RegisterEngine(shell);

        var pdf = MakeJob("b.pdf", "PDF");
        q.Enqueue(pdf);
        await TestHelpers.WaitUntilAsync(() => pdf.State == JobState.Done);
        Assert.Equal(JobState.Done, pdf.State);
        // Fallback phải dùng SHELL (engine duy nhất CanHandle) — không chỉ "có ai đó in xong".
        Assert.Equal(1, shell.Calls);
        Assert.Equal(0, office.Calls);
        q.Dispose();
    }

    [Fact]
    public async Task NoEngines_FailsWithEngineNotFound_InsteadOfFakingDone()
    {
        // HÀNH VI ĐÚNG: không có engine nào = không in được → phải báo ENGINE_NOT_FOUND.
        // Trước đây queue "demo" trả Ok(true) nên job Done mà không có tờ nào ra giấy — đúng lỗi
        // làm cold start qua shell menu báo "in xong" trong khi chưa đăng ký engine.
        var q = new PrintQueue(); // không engine nào
        var job = MakeJob("c.pdf", "PDF");

        q.Enqueue(job);
        await TestHelpers.WaitUntilAsync(() => job.State == JobState.Error);

        Assert.Equal(JobState.Error, job.State);
        Assert.Equal(ErrorCodes.EngineNotFound, job.Error?.Code);
        q.Dispose();
    }

    private static PrintJob MakeJob(string name, string format) => new()
    {
        FilePath = $"C:\\{name}",
        FileName = name,
        Format = format,
        Config = new PrintConfig { PrinterName = "HP404", Copies = 1 },
        PageCount = 3,
    };
}