using System;
using System.IO;

namespace Printonator.Core.IO;

/// <summary>
/// IDisposable temporary directory that auto-deletes on dispose.
/// Replaces the 5 copy-pasted create-temp-dir + try/finally-delete patterns.
/// </summary>
public sealed class TempDir : IDisposable
{
    private readonly string _dirPath;
    private bool _disposed;

    private TempDir(string prefix)
    {
        _dirPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dirPath);
    }

    public string FullPath => _dirPath;

    public static TempDir Create(string prefix = "printonator-temp")
    {
        return new TempDir(prefix);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Vài lần thử: handler in (Word/Edge/Adobe) có thể còn đang mở file trong thư mục này —
        // xoá đúng lúc đó thất bại im lặng và để lại rác, hoặc tệ hơn là handler đọc file đã mất.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                if (!Directory.Exists(_dirPath)) return;
                Directory.Delete(_dirPath, recursive: true);
                return;
            }
            catch
            {
                if (attempt == 3) return; // best-effort
                System.Threading.Thread.Sleep(200 * attempt);
            }
        }
    }

    /// <summary>
    /// Creates a subdirectory inside the temp directory.
    /// </summary>
    public string CreateSubdir(string name)
    {
        var sub = System.IO.Path.Combine(_dirPath, name);
        Directory.CreateDirectory(sub);
        return sub;
    }
}