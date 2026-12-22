using Printonator.Core;
using Printonator.Core.Models;
using Xunit;

namespace Printonator.Core.Tests;

/// <summary>
/// Chuỗi fallback engine + stop-list của PrintQueue (<c>PrintOnceAsync</c>). Đây là nhánh
/// NGUY HIỂM NHẤT trong toàn bộ state machine: nếu một lỗi "mơ hồ" (timeout / option không áp được)
/// lọt xuống engine kế, shell sẽ in NGUYÊN FILE không cấu hình rồi báo Done — in sai mà im lặng.
/// Trước 2026-12-22 không có test nào khoá danh sách này.
/// </summary>
public class EngineFallbackTests
{
    private static PrintJob MakeJob(string name = "a.pdf", string format = "PDF") => new()
    {
        FilePath = $@"C:\{name}",
        FileName = name,
        Format = format,
        Config = new PrintConfig { PrinterName = "HP404", Copies = 1 },
        PageCount = 3,
    };

    /// <summary>Engine fail với MỘT mã lỗi cụ thể (đếm số lần được gọi).</summary>
    private sealed class FailWith : IPrintEngine
    {
        private readonly string _code;
        private readonly PrintErrorCategory _cat;
        public int Calls;
        public FailWith(string code, PrintErrorCategory cat = PrintErrorCategory.App)
        {
            _code = code;
            _cat = cat;
        }

        public bool CanHandle(string format) => true;
        public Task<Result<bool>> PrintAsync(PrintJob job, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(Result<bool>.Fail(new PrintError
            {
                Code = _code,
                Category = _cat,
                Message = "fail " + _code,
                Hint = "hint",
            }));
        }
    }

    [Theory]
    [InlineData(ErrorCodes.EngineTimeout)]
    [InlineData(ErrorCodes.OfficeAppBusy)]
    [InlineData(ErrorCodes.EngineFailed)]
    [InlineData(ErrorCodes.UnsupportedOption)]
    [InlineData(ErrorCodes.InvalidPageRange)]
    [InlineData(ErrorCodes.SectionNotFound)]
    [InlineData(ErrorCodes.FileNotFound)]
    [InlineData(ErrorCodes.FileCorrupted)]
    [InlineData(ErrorCodes.PrinterNotFound)]
    [InlineData(ErrorCodes.UnsupportedFormat)]
    public async Task AmbiguousOrExplicitFailure_DoesNotFallThroughToNextEngine(string code)
    {
        // Job CÓ THỂ đã vào spooler, hoặc option user chọn không áp được → engine kế chỉ có thể
        // in sai/trùng. Chuỗi phải DỪNG, job báo đúng mã lỗi ban đầu.
        var q = new PrintQueue();
        var first = new FailWith(code);
        var second = new FailWith(ErrorCodes.SpoolerFailed);
        q.RegisterEngine(first);
        q.RegisterEngine(second);
        var job = MakeJob();

        q.Enqueue(job);
        await TestHelpers.WaitUntilAsync(() => job.State == JobState.Error);

        Assert.Equal(JobState.Error, job.State);
        Assert.Equal(code, job.Error?.Code);
        Assert.Equal(1, first.Calls);
        Assert.Equal(0, second.Calls);   // KHÔNG rơi xuống engine kế
        q.Dispose();
    }

    [Fact]
    public async Task TransientSpoolerFailure_FallsThroughToNextEngine()
    {
        // Đối chứng: lỗi máy in/spooler RÕ RÀNG là "chưa in được gì" → được phép thử engine kế.
        var q = new PrintQueue();
        var first = new FailWith(ErrorCodes.SpoolerFailed, PrintErrorCategory.Printer);
        var second = new TestHelpers.FakeEngine();
        q.RegisterEngine(first);
        q.RegisterEngine(second);
        var job = MakeJob();

        q.Enqueue(job);
        await TestHelpers.WaitUntilAsync(() => job.State == JobState.Done);

        Assert.Equal(JobState.Done, job.State);
        Assert.Equal(1, first.Calls);
        Assert.Equal(1, second.Calls);
        q.Dispose();
    }

    [Fact]
    public async Task AllEnginesFail_ReportsLastEngineError()
    {
        var q = new PrintQueue();
        q.RegisterEngine(new FailWith(ErrorCodes.SpoolerFailed, PrintErrorCategory.Printer));
        q.RegisterEngine(new FailWith(ErrorCodes.SpoolerBusy, PrintErrorCategory.Printer));
        var job = MakeJob();

        q.Enqueue(job);
        await TestHelpers.WaitUntilAsync(() => job.State == JobState.Error);

        Assert.Equal(JobState.Error, job.State);
        Assert.Equal(ErrorCodes.SpoolerBusy, job.Error?.Code);
        q.Dispose();
    }
}
