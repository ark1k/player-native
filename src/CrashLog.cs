using System.IO;

namespace MusicPlayerNative;

// 啟動/運行崩潰記錄：之前完全冇全域例外處理，啟動拋例外就靜默
// 死，用戶只知「開唔到」，我哋連衰邊度都冇證據。而家所有未捕捉
// 例外寫入 %APPDATA%\Music Player Native\crash.log（唔寫歌資料夾、
// 唔寫舊版資料夾），寫入本身永遠唔拋例外，唔可以因為記錄崩潰
// 而再崩潰一次。檔案封頂約 512KB，滿咗保留最新一半。
public static class CrashLog
{
    private static readonly object Gate = new();

    public static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Music Player Native", "crash.log");

    public static void Write(string source, Exception? ex)
    {
        try
        {
            lock (Gate)
            {
                string path = LogPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string entry =
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}\r\n" +
                    $"{ex}\r\n\r\n";
                File.AppendAllText(path, entry);
                var info = new FileInfo(path);
                if (info.Length > 512 * 1024)
                {
                    string text = File.ReadAllText(path);
                    File.WriteAllText(path, text[(text.Length / 2)..]);
                }
            }
        }
        catch { /* 記錄失敗唔可以再拋例外 */ }
    }
}
