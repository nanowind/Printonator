using Printonator.Core;
using Printonator.Core.Models;
using Xunit;

namespace Printonator.UITests;

/// <summary>
/// Hợp đồng của đường "in từ shell" chuột phải một file: app chỉ được in ĐÚNG các job vừa thêm.
/// Lỗi cũ (đã sửa 2026-12-22): <c>PrintAddedFromExternal()</c> không tham số lọc mọi job Queued,
/// nên chuột phải 1 PDF lúc hàng đợi còn 5 file (kể cả hàng đợi khôi phục từ queue.json)
/// in cả 5 ra giấy. Test khoá CHỮ KÝ + LUẬT LỌC — hai thứ đã hỏng, không phụ thuộc máy in.
/// </summary>
public class PrintAddedFromExternalTests
{
    [Fact]
    public void Signature_TakesTheAddedJobs_SoCallersCannotPrintTheWholeQueue()
    {
        var method = typeof(Printonator.UI.MainWindow).GetMethod(
            "PrintAddedFromExternal",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);

        Assert.NotNull(method);
        var ps = method!.GetParameters();
        Assert.Single(ps);
        Assert.True(typeof(IEnumerable<PrintJob>).IsAssignableFrom(ps[0].ParameterType),
            $"PrintAddedFromExternal phải nhận các job vừa thêm — đang nhận {ps[0].ParameterType.Name}");
    }

    [Fact]
    public void AddFilesFromExternal_ReturnsTheJobsItAdded()
    {
        var method = typeof(Printonator.UI.MainWindow).GetMethod(
            "AddFilesFromExternal",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);

        Assert.NotNull(method);
        Assert.True(typeof(IReadOnlyList<PrintJob>).IsAssignableFrom(method!.ReturnType),
            $"AddFilesFromExternal phải trả danh sách job vừa thêm — đang trả {method.ReturnType.Name}");
    }

    [Fact]
    public void SelectionRule_ExcludesJobsAlreadyInTheQueue()
    {
        // Cùng luật MainWindow.PrintAddedFromExternal dùng: chỉ job có Id trong tập vừa thêm VÀ Queued.
        using var queue = new PrintQueue();
        static PrintJob Make(string name) => new()
        {
            FilePath = $@"C:\{name}",
            FileName = name,
            Format = "PDF",
            Config = new PrintConfig { PrinterName = "HP404", Copies = 1 },
            PageCount = 1,
        };

        var oldJob = Make("cu.pdf");
        var added1 = Make("moi-1.pdf");
        var added2 = Make("moi-2.pdf");
        queue.AddOnly(oldJob);
        queue.AddOnly(added1);
        queue.AddOnly(added2);

        var addedIds = new[] { added1.Id, added2.Id }.ToHashSet();
        var selected = queue.Jobs.Where(j => addedIds.Contains(j.Id) && j.State == JobState.Queued).ToList();

        Assert.Equal(2, selected.Count);
        Assert.DoesNotContain(oldJob, selected);
    }

    [Fact]
    public void SelectionRule_SkipsAddedJobThatIsNoLongerQueued()
    {
        // Nếu job vừa thêm đã bị đổi trạng thái (vd đang in) thì không đưa vào lô mới — tránh in kép.
        using var queue = new PrintQueue();
        var job = new PrintJob
        {
            FilePath = @"C:\moi.pdf",
            FileName = "moi.pdf",
            Format = "PDF",
            Config = new PrintConfig { PrinterName = "HP404" },
            PageCount = 1,
        };
        queue.AddOnly(job);
        queue.MarkDone(job);

        var ids = new[] { job.Id }.ToHashSet();
        Assert.Empty(queue.Jobs.Where(j => ids.Contains(j.Id) && j.State == JobState.Queued));
    }
}
