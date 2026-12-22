using System.Text.Json;
using Printonator.Core.Models;
using Printonator.Core.Persistence;
using Printonator.Core.Presets;
using Xunit;

namespace Printonator.Core.Tests;

/// <summary>
/// Kho JSON dùng chung giữa UI và MCP server (2 tiến trình). Các fact ở đây khoá đúng hợp đồng
/// chống mất dữ liệu: ghi atomic, đọc lỗi tạm thời KHÔNG được biến thành "xoá sạch file".
/// Trước 2026-12-22: catch-all rename file hợp lệ sang .corrupt-ts khi đọc trúng lúc đang ghi,
/// và File.WriteAllText trực tiếp nên tiến trình khác đọc được JSON bị cắt.
/// </summary>
public sealed class JsonFileStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "printonator-jsonstore-tests", Guid.NewGuid().ToString("N"));

    private string PathFor(string name = "store.json")
    {
        Directory.CreateDirectory(_dir);
        return Path.Combine(_dir, name);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void Save_LeavesNoTempFile()
    {
        var path = PathFor();
        JsonFileStore.Save(path, new List<string> { "a", "b" });

        Assert.True(System.IO.File.Exists(path));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp-*"));
    }

    [Fact]
    public void Save_ThenLoad_RoundTripsValues()
    {
        var path = PathFor();
        JsonFileStore.Save(path, new List<string> { "một", "hai" });

        Assert.Equal(["một", "hai"], JsonFileStore.Load<string>(path));
    }

    [Fact]
    public void Load_CorruptJson_IsRenamedAsideAndReturnsEmpty()
    {
        var path = PathFor();
        System.IO.File.WriteAllText(path, "{ this is not json ");

        Assert.Empty(JsonFileStore.Load<string>(path));
        Assert.True(JsonFileStore.TryLoad<string>(path, out var items));
        Assert.Empty(items);

        // Bản hỏng phải được GIỮ lại để chẩn đoán (không xoá mất bằng chứng).
        Assert.NotEmpty(Directory.GetFiles(_dir, "store.json.corrupt-*"));
    }

    [Fact]
    public void TryLoad_FileLockedForWriting_ReturnsFalseAndKeepsFile()
    {
        // Mô phỏng tiến trình kia đang ghi/giữ file: mở độc quyền thì cả ReadWithRetry lẫn File.Move
        // đều fail trong vài trăm ms → TryLoad phải trả FALSE (người gọi bỏ qua lần ghi).
        // Đây là điều kiện then chốt: trả true + list rỗng sẽ khiến Save ghi đè bằng danh sách mới
        // → mất toàn bộ preset/history.
        var path = PathFor();
        JsonFileStore.Save(path, new List<string> { "keep-me" });

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(JsonFileStore.TryLoad<string>(path, out _));
        }

        // Sau khi nhả, file cũ vẫn nguyên vẹn và đọc lại bình thường.
        Assert.Equal(["keep-me"], JsonFileStore.Load<string>(path));
        Assert.Empty(Directory.GetFiles(_dir, "*.corrupt-*"));
    }

    [Fact]
    public void Save_EmptyList_DeletesFile()
    {
        var path = PathFor();
        JsonFileStore.Save(path, new List<string> { "x" });
        Assert.True(System.IO.File.Exists(path));

        JsonFileStore.Save(path, new List<string>());
        Assert.False(System.IO.File.Exists(path));
    }

    [Fact]
    public void Load_MissingFile_IsEmptyAndNotAnError()
    {
        Assert.True(JsonFileStore.TryLoad<string>(PathFor("missing.json"), out var items));
        Assert.Empty(items);
    }
}

/// <summary>Đọc-sửa-ghi preset: lỗi đọc tạm thời KHÔNG được xoá danh sách preset hiện có.</summary>
public sealed class PresetStoreSafetyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "printonator-preset-tests", Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public PresetStoreSafetyTests()
    {
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "presets.json");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void Save_WhenFileUnreadable_DoesNotWipeExistingPresets()
    {
        var store = new PresetStore(_path);
        Assert.True(store.Save(new Preset { Name = "A", Copies = 2 }));
        Assert.True(store.Save(new Preset { Name = "B", Copies = 3 }));

        // File đang bị tiến trình khác giữ → Save phải KHÔNG ghi (không được ghi đè bằng 1 preset).
        using (new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            store.Save(new Preset { Name = "C", Copies = 1 });
        }

        var names = store.Load().Select(p => p.Name).ToArray();
        Assert.Contains("A", names);
        Assert.Contains("B", names);
        Assert.DoesNotContain("C", names);
    }

    [Fact]
    public void Save_ReplacesSameNameCaseInsensitively_AndKeepsFileValid()
    {
        var store = new PresetStore(_path);
        Assert.True(store.Save(new Preset { Name = "Hợp đồng", Copies = 2 }));
        Assert.True(store.Save(new Preset { Name = "hợp đồng", Copies = 5 }));

        var all = store.Load();
        Assert.Single(all);
        Assert.Equal(5, all[0].Copies);
        // File trên đĩa phải parse được ngay (ghi atomic) — không có JSON nửa chừng.
        // Đọc lại qua chính store (options có JsonStringEnumConverter) thay vì JsonSerializer mặc định.
        Assert.Single(store.Load());
    }
}
