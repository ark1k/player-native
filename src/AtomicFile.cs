using System.IO;
using System.Text;

namespace MusicPlayerNative;

// 原子寫檔共用：唯一 temp 名寫入、Flush(flushToDisk: true)
// 落碟先換名。舊版各處 path+".tmp" 共用名並發互踩，而且冇
// fsync——換名成功但內容仲喺 OS 快取，斷電/被殺可以留低
// 空檔或者舊內容，設定/音樂庫/讚好就咁唔見。
public static class AtomicFile
{
    public static void WriteAllText(string path, string content,
        Encoding? encoding = null)
    {
        string tmp = TempPath(path);
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew,
                       FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs,
                       encoding ?? new UTF8Encoding(false)))
            {
                writer.Write(content);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally { TryDelete(tmp); }
    }

    public static void WriteAllLines(string path,
        IEnumerable<string> lines, Encoding? encoding = null)
    {
        string tmp = TempPath(path);
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew,
                       FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs,
                       encoding ?? new UTF8Encoding(false)))
            {
                foreach (string line in lines)
                    writer.WriteLine(line);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally { TryDelete(tmp); }
    }

    public static void WriteAllBytes(string path, byte[] bytes)
    {
        string tmp = TempPath(path);
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew,
                       FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally { TryDelete(tmp); }
    }

    private static string TempPath(string path)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        return path + "." + Guid.NewGuid().ToString("N") + ".tmp";
    }

    private static void TryDelete(string tmp)
    {
        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
    }
}
