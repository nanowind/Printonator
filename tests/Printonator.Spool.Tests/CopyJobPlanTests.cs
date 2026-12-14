using System.Drawing.Printing;
using Printonator.Core.Models;
using Printonator.Spool.Printing;

namespace Printonator.Spool.Tests;

/// <summary>
/// Test logic chia job theo bản in + 2 mặt (GdiPrintEngine.CopyJobPlan) — thuần tính toán, không cần máy in thật.
/// Quy tắc: in 2 mặt nhiều bản thì driver không gom được từng bộ nên phải tách mỗi bản một JOB
/// (ByPages cũng vô nghĩa trong ca đó); còn lại 1 job tự bơm N bản.
/// </summary>
public class CopyJobPlanTests
{
    [Fact]
    public void Simplex_2ban_mot_job_giu_ByPages()
    {
        // Simplex ép rõ ràng thắng driver đang bật 2 mặt: 1 job là đủ, gom theo trang vẫn đúng.
        var plan = GdiPrintEngine.CopyJobPlan(2, PrintDuplexMode.Simplex, Duplex.Vertical, wantsByPages: true);

        Assert.Equal((1, true), plan);
    }

    [Fact]
    public void AsPrinter_driver_2mat_2ban_tach_moi_ban_mot_job()
    {
        var plan = GdiPrintEngine.CopyJobPlan(2, PrintDuplexMode.AsPrinter, Duplex.Vertical, wantsByPages: false);

        Assert.Equal((2, false), plan);
    }

    [Fact]
    public void AsPrinter_driver_2mat_1ban_mot_job()
    {
        var plan = GdiPrintEngine.CopyJobPlan(1, PrintDuplexMode.AsPrinter, Duplex.Vertical, wantsByPages: false);

        Assert.Equal((1, false), plan);
    }

    [Fact]
    public void AsPrinter_driver_1mat_2ban_mot_job()
    {
        var plan = GdiPrintEngine.CopyJobPlan(2, PrintDuplexMode.AsPrinter, Duplex.Simplex, wantsByPages: false);

        Assert.Equal((1, false), plan);
    }

    [Fact]
    public void AsPrinter_driver_khong_ro_tra_0_coi_nhu_1mat()
    {
        // Driver chưa khai duplex ((Duplex)0) → coi như 1 mặt, không tách job.
        var plan = GdiPrintEngine.CopyJobPlan(2, PrintDuplexMode.AsPrinter, (Duplex)0, wantsByPages: false);

        Assert.Equal((1, false), plan);
    }

    [Fact]
    public void Duplex_ByPages_bi_ha_ve_theo_bo()
    {
        // 2 mặt nhiều bản tách job theo bản → "theo trang" không còn nghĩa, phải hạ về theo bộ.
        var plan = GdiPrintEngine.CopyJobPlan(3, PrintDuplexMode.LongEdge, Duplex.Simplex, wantsByPages: true);

        Assert.Equal((3, false), plan);
    }

    [Fact]
    public void ShortEdge_hanh_xi_nhu_LongEdge()
    {
        var shortEdge = GdiPrintEngine.CopyJobPlan(3, PrintDuplexMode.ShortEdge, Duplex.Simplex, wantsByPages: true);
        var longEdge = GdiPrintEngine.CopyJobPlan(3, PrintDuplexMode.LongEdge, Duplex.Simplex, wantsByPages: true);

        Assert.Equal(longEdge, shortEdge);
        Assert.Equal((3, false), shortEdge);

        // 1 bản thì 2 mặt vẫn chỉ 1 job (không có bộ nào để tách).
        Assert.Equal((1, true), GdiPrintEngine.CopyJobPlan(1, PrintDuplexMode.ShortEdge, Duplex.Simplex, wantsByPages: true));
    }

    [Fact]
    public void Copies_0_hoac_am_kep_ve_1()
    {
        Assert.Equal((1, true), GdiPrintEngine.CopyJobPlan(0, PrintDuplexMode.Simplex, Duplex.Simplex, wantsByPages: true));
        Assert.Equal((1, true), GdiPrintEngine.CopyJobPlan(-5, PrintDuplexMode.Simplex, Duplex.Simplex, wantsByPages: true));
    }

    [Fact]
    public void Duplex_Default_am_mot_coi_nhu_1mat()
    {
        // Duplex.Default (giá trị âm) không phải 2 mặt cụ thể → coi như 1 mặt, không tách job.
        var plan = GdiPrintEngine.CopyJobPlan(2, PrintDuplexMode.AsPrinter, Duplex.Default, wantsByPages: false);

        Assert.Equal((1, false), plan);
    }

    [Fact]
    public void TotalPages_tach_job_moi_ban_mot_bo()
    {
        Assert.Equal(1, GdiPrintEngine.TotalPages(2, 1, 2));
        Assert.Equal(3, GdiPrintEngine.TotalPages(2, 3, 2));
    }

    [Fact]
    public void TotalPages_mot_job_nhan_so_ban()
    {
        Assert.Equal(2, GdiPrintEngine.TotalPages(1, 1, 2));
        Assert.Equal(6, GdiPrintEngine.TotalPages(1, 3, 2));
        Assert.Equal(3, GdiPrintEngine.TotalPages(1, 3, 0)); // copies 0 kẹp về 1
    }

    [Fact]
    public void Bat_bien_Jobs_khong_vuot_so_ban_va_ByPages_chi_khi_mot_job()
    {
        PrintDuplexMode[] modes =
        [
            PrintDuplexMode.Simplex,
            PrintDuplexMode.LongEdge,
            PrintDuplexMode.ShortEdge,
            PrintDuplexMode.AsPrinter,
        ];
        Duplex[] drivers = [Duplex.Simplex, Duplex.Vertical, Duplex.Horizontal];

        foreach (var copies in new[] { 1, 2, 5 })
            foreach (var mode in modes)
                foreach (var driver in drivers)
                    foreach (var wantsByPages in new[] { false, true })
                    {
                        var (jobs, byPages) = GdiPrintEngine.CopyJobPlan(copies, mode, driver, wantsByPages);

                        Assert.True(jobs >= 1, $"copies={copies} mode={mode} driver={driver}: Jobs phải >= 1, được {jobs}");
                        Assert.True(jobs <= Math.Max(copies, 1), $"copies={copies} mode={mode} driver={driver}: Jobs {jobs} vượt số bản");
                        Assert.True(!byPages || jobs == 1, $"copies={copies} mode={mode} driver={driver}: ByPages chỉ hợp lệ khi 1 job, được {jobs} job");
                    }
    }
}
