using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Printonator.Core.Persistence;

/// <summary>
/// Generic JSON file store — consolidates identical Load/Save/corrupt-rename patterns
/// from PresetStore, QueueStore, and HistoryStore.
/// Ghi ATOMIC (temp + Move) và KHÔNG bao giờ xoá dữ liệu chỉ vì một lần đọc lỗi tạm thời:
/// UI và MCP là 2 tiến trình cùng đọc/ghi %APPDATA%\Printonator\*.json.
/// </summary>
public static class JsonFileStore
{
    /// <summary>
    /// Default app data directory: %APPDATA%\Printonator
    /// </summary>
    public static string AppDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Printonator");

    /// <summary>
    /// Read JSON file into a list. Returns empty list on error.
    /// File corruption → rename to .corrupt-ts (preserves data for debugging).
    /// Dùng <see cref="TryLoad{T}"/> khi người gọi sắp GHI ĐÈ file — biết đọc lỗi để không xoá mất dữ liệu.
    /// </summary>
    public static List<T> Load<T>(string path) => TryLoad<T>(path, out var items) ? items : new List<T>();

    /// <summary>
    /// Đọc file JSON. Trả false CHỈ khi file tồn tại nhưng KHÔNG đọc được vì lỗi tạm thời
    /// (bị tiến trình khác đang ghi, mất quyền, ổ lỗi) — người gọi phải BỎ QUA lần ghi để không
    /// biến "đọc lỗi" thành "xoá sạch dữ liệu".
    /// JSON hỏng (hợp lệ về I/O) → đổi tên .corrupt-ts, trả true + list rỗng: ghi file mới là an toàn
    /// vì bản cũ đã được giữ lại nguyên vẹn bên cạnh.
    /// </summary>
    public static bool TryLoad<T>(string path, out List<T> items)
    {
        items = new List<T>();
        if (!File.Exists(path)) return true;

        string json;
        try
        {
            json = ReadWithRetry(path);
        }
        catch (Exception)
        {
            // Lỗi I/O (không phải nội dung hỏng) — KHÔNG rename, KHÔNG ghi đè.
            return false;
        }

        try
        {
            items = JsonSerializer.Deserialize<List<T>>(json, JsonOptions) ?? new List<T>();
            return true;
        }
        catch (JsonException)
        {
            // Nội dung hỏng thật → giữ bản cũ để chẩn đoán, cho phép ghi file mới.
            try { File.Move(path, $"{path}.corrupt-{DateTimeOffset.Now:yyyyMMddHHmmss}"); }
            catch { }
            return true;
        }
    }

    /// <summary>
    /// Đọc file với vài lần thử — tiến trình kia có thể đang thay file (Move) đúng lúc này.
    /// </summary>
    private static string ReadWithRetry(string path)
    {
        const int attempts = 4;
        for (var i = 1; ; i++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs);
                return reader.ReadToEnd();
            }
            catch (IOException) when (i < attempts)
            {
                System.Threading.Thread.Sleep(25 * i);
            }
            catch (UnauthorizedAccessException) when (i < attempts)
            {
                System.Threading.Thread.Sleep(25 * i);
            }
        }
    }

    /// <summary>
    /// Write list to JSON file. Creates directory if needed.
    /// Ghi ATOMIC: nội dung ra file .tmp rồi Move đè — người đọc (tiến trình khác) không bao giờ
    /// thấy JSON bị cắt giữa chừng, và file cũ chỉ mất khi file mới đã ghi xong.
    /// Deletes file if list is empty.
    /// </summary>
    public static void Save<T>(string path, List<T> items)
    {
        if (items.Count == 0)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(items, JsonOptions);
        var tmp = path + ".tmp-" + Environment.ProcessId;
        try
        {
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    /// <summary>
    /// Delete file if it exists. Best-effort.
    /// </summary>
    public static void Delete(string path)
    {
        if (File.Exists(path))
        {
            try { File.Delete(path); } catch { }
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };
}
