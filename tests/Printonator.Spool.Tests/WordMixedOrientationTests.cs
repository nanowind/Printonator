using Printonator.Spool.Printing;

namespace Printonator.Spool.Tests;

/// <summary>
/// Tài liệu Word TRỘN CHIỀU (section dọc + section ngang). Word trả
/// <c>PageSetup.Orientation = wdUndefined</c> (9999999) ở cấp tài liệu cho file như vậy.
///
/// Ép chiều lên một tài liệu trộn chiều sẽ đổi chiều của MỌI section → Word phân trang lại
/// (đo thật 2026-11-27: 10 trang → 8) và trang ngang bị co vào tờ dọc. Sai cả tờ in lẫn page range:
/// user nhập "1-3" nhưng range bị validate với số trang đã reflow ("2-3 ngoài phạm vi 1-1").
///
/// Test này khoá phần THUẦN (không cần COM): nhận diện wdUndefined.
/// </summary>
public sealed class WordMixedOrientationTests
{
    /// <summary>Đối tượng giả lập thay cho COM Word — chỉ cần <c>PageSetup.Orientation</c>.
    /// PHẢI public: <see cref="OfficeComPrintEngine.WordDocumentHasMixedOrientation"/> nhận
    /// <c>dynamic</c> và runtime binder của assembly Spool không thấy được type private ở đây
    /// (binder ném → hàm catch → false, test xanh GIẢ).</summary>
    public sealed class FakeWordDoc(int orientation)
    {
        public FakePageSetup PageSetup { get; } = new(orientation);
    }

    public sealed class FakePageSetup(int orientation)
    {
        public int Orientation { get; set; } = orientation;
    }

    [Fact]
    public void WdUndefined_doc_la_tron_chieu()
    {
        // Số đo thật trên file BBNT ... QUATEST2.docx ngày 2026-11-27.
        Assert.Equal(9999999, OfficeComPrintEngine.WdUndefined);
        Assert.True(OfficeComPrintEngine.WordDocumentHasMixedOrientation(new FakeWordDoc(9999999)));
    }

    [Fact]
    public void Tai_lieu_dong_nhat_khong_bi_coi_la_tron_chieu()
    {
        Assert.False(OfficeComPrintEngine.WordDocumentHasMixedOrientation(new FakeWordDoc(0))); // dọc
        Assert.False(OfficeComPrintEngine.WordDocumentHasMixedOrientation(new FakeWordDoc(1))); // ngang
    }

    [Fact]
    public void Doc_loi_thi_coi_nhu_dong_nhat_giu_hanh_vi_cu()
    {
        // PageSetup ném (COM chết / property không có) → false, KHÔNG được làm hỏng job.
        Assert.False(OfficeComPrintEngine.WordDocumentHasMixedOrientation(new ThrowingDoc()));
    }

    public sealed class ThrowingDoc
    {
        public object PageSetup => throw new InvalidOperationException("COM chết");
    }
}
