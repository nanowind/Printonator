using Printonator.Core.Models;
using Printonator.Core.Persistence;

namespace Printonator.Core.Presets;

/// <summary>
/// Lưu/đọc danh sách preset dạng JSON cục bộ.
/// Mặc định đặt tại %APPDATA%\Printonator\presets.json — truyền path khác trong test.
/// Singleton Default instance — 6 places creating new PresetStore() now use one shared instance.
/// ĐỒNG BỘ CHÉO TIẾN TRÌNH: UI và MCP server (tiến trình riêng) cùng sửa file này, nên mọi thao tác
/// đọc-sửa-ghi giữ một named mutex toàn máy — lock trong tiến trình không đủ.
/// </summary>
public sealed class PresetStore
{
    /// <summary>Shared singleton instance — use this instead of creating new PresetStore().</summary>
    public static PresetStore Default { get; } = new();

    private readonly string _path;
    private readonly object _sync = new();

    public PresetStore(string? path = null)
    {
        _path = path ?? Path.Combine(JsonFileStore.AppDataDir, "presets.json");
    }

    public List<Preset> Load()
    {
        lock (_sync)
        {
            return JsonFileStore.Load<Preset>(_path);
        }
    }

    public bool Save(Preset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (string.IsNullOrWhiteSpace(preset.Name)) return false;

        lock (_sync)
        {
            return Update(all =>
            {
                all.RemoveAll(p => p.Name.Equals(preset.Name, StringComparison.OrdinalIgnoreCase));
                all.Add(preset);
                all.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                return true;
            });
        }
    }

    public bool Delete(string name)
    {
        lock (_sync)
        {
            return Update(all => all.RemoveAll(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) > 0);
        }
    }

    /// <summary>
    /// Đọc-sửa-ghi dưới named mutex toàn máy. Trả true khi đã ghi.
    /// Đọc lỗi I/O tạm thời (tiến trình kia đang ghi, mất quyền) → KHÔNG ghi: biến "đọc lỗi" thành
    /// "xoá sạch presets" là mất dữ liệu thật. Mutation trả false = không có gì đổi → cũng không ghi.
    /// </summary>
    private bool Update(Func<List<Preset>, bool> mutate)
    {
        using var guard = CrossProcessMutex.Acquire();
        if (!JsonFileStore.TryLoad<Preset>(_path, out var all)) return false;
        if (!mutate(all)) return false;
        JsonFileStore.Save(_path, all);
        return true;
    }
}

/// <summary>
/// Named mutex toàn máy bọc đọc-sửa-ghi file cấu hình dùng chung giữa UI và MCP server.
/// Dùng được cả khi tiến trình không tạo được Global\ mutex (chính sách máy) — khi đó chỉ còn
/// lock trong tiến trình, ghi vẫn atomic nên không sinh JSON hỏng.
/// </summary>
internal static class CrossProcessMutex
{
    public static IDisposable Acquire(string name = @"Global\Printonator.Config", int timeoutMs = 3000)
    {
        Mutex? mutex = null;
        try
        {
            mutex = new Mutex(initiallyOwned: false, name);
            if (mutex.WaitOne(timeoutMs))
                return new Handle(mutex);
        }
        catch (UnauthorizedAccessException) { /* chính sách máy chặn Global\ — chạy tiếp không lock */ }
        catch (AbandonedMutexException) { return new Handle(mutex); }
        catch (WaitHandleCannotBeOpenedException) { }
        catch (IOException) { }

        mutex?.Dispose();
        return new Handle(null);
    }

    private sealed class Handle : IDisposable
    {
        private readonly Mutex? _mutex;
        public Handle(Mutex? mutex) => _mutex = mutex;

        public void Dispose()
        {
            if (_mutex is null) return;
            try { _mutex.ReleaseMutex(); } catch (ApplicationException) { /* không còn giữ */ }
            _mutex.Dispose();
        }
    }
}
