
using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace MusicPlayerNative;

// Discord Rich Presence：跟舊版同一做法，經本機 IPC 管道送 SET_ACTIVITY。
// Application ID 內置，唔喺介面顯示。Discord 冇開就靜默，唔彈錯誤。
public sealed class DiscordPresence : IDisposable
{
    private const string BuiltinClientId = "1581058465831325840";
    private const string DefaultAssetKey = "frutiger_aero_icon";

    private readonly object _lock = new();
    private NamedPipeClientStream? _pipe;
    private string _lastKey = "";
    // 診斷：連接狀態同失敗原因，設定頁顯示
    public string State { get; private set; } = "未連接";
    public string LastError { get; private set; } = "";
    public DateTime LastSentAt { get; private set; } = DateTime.MinValue;
    private readonly Dictionary<string, (string Url, DateTime Expires)> _coverCache = new();
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };

    public void Update(Track? track, bool paused, double posSecs, double durSecs,
        bool enabled, bool showWhenPaused, bool uploadCover,
        Func<Track, byte[]?> coverJpegProvider)
    {
        if (!enabled || track == null || (paused && !showWhenPaused))
        {
            Clear();
            return;
        }
        string key = $"{track.Path}|{paused}|{uploadCover}";
        lock (_lock)
        {
            if (key == _lastKey && _pipe?.IsConnected == true) return;
            _lastKey = key;
        }
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            // 即刻送活動（預設圖），唔好等封面上傳——圖床慢/逾時
            // 舊版要等幾十秒先顯示，用戶以為 presence 唔 work。
            SendActivity(track, paused, posSecs, durSecs, DefaultAssetKey);
            if (uploadCover)
            {
                string? url = await GetCoverUrlAsync(track, coverJpegProvider);
                if (!string.IsNullOrEmpty(url))
                    SendActivity(track, paused, posSecs, durSecs, url);
            }
        });
    }

    public void Clear()
    {
        lock (_lock)
        {
            if (_lastKey == "" && _pipe?.IsConnected != true) return;
            _lastKey = "";
        }
        _ = System.Threading.Tasks.Task.Run(() => SendFrame(1, new
        {
            cmd = "SET_ACTIVITY",
            args = new { pid = Environment.ProcessId, activity = (object?)null },
            nonce = Guid.NewGuid().ToString(),
        }));
    }

    private async System.Threading.Tasks.Task<string?> GetCoverUrlAsync(
        Track track, Func<Track, byte[]?> provider)
    {
        lock (_coverCache)
        {
            if (_coverCache.TryGetValue(track.Path, out var hit)
                && hit.Expires > DateTime.UtcNow)
                return hit.Url;
        }
        byte[]? jpeg;
        try { jpeg = provider(track); } catch { jpeg = null; }
        if (jpeg == null || jpeg.Length == 0) return null;
        // 圖床次序跟舊版：Litterbox > Uguu > tmpfiles，逐個試、驗證係圖片
        var attempts = new (string Url, (string, string)[] Fields, string FileField, string[] Prefixes, int TtlMin)[]
        {
            ("https://litterbox.catbox.moe/resources/internals/api.php",
                new[] { ("reqtype", "fileupload"), ("time", "1h") }, "fileToUpload",
                new[] { "https://litter.catbox.moe/" }, 50),
            ("https://uguu.se/upload?output=text",
                Array.Empty<(string, string)>(), "files[]",
                new[] { "https://uguu.se/", "https://a.uguu.se/" }, 50),
        };
        foreach (var a in attempts)
        {
            try
            {
                string text = await PostMultipartAsync(a.Url, a.Fields, a.FileField, jpeg);
                string? url = text.Split('\n').Select(l => l.Trim())
                    .FirstOrDefault(l => a.Prefixes.Any(p => l.StartsWith(p)));
                if (url != null && await VerifyImageAsync(url))
                {
                    lock (_coverCache)
                        _coverCache[track.Path] = (url, DateTime.UtcNow.AddMinutes(a.TtlMin));
                    return url;
                }
            }
            catch { /* 試下一個圖床 */ }
        }
        try
        {
            string text = await PostMultipartAsync(
                "https://tmpfiles.org/api/v1/upload",
                Array.Empty<(string, string)>(), "file", jpeg);
            using var doc = JsonDocument.Parse(text);
            string? view = doc.RootElement.GetProperty("data").GetProperty("url").GetString();
            if (!string.IsNullOrEmpty(view))
            {
                string html = await Http.GetStringAsync(view);
                var m = System.Text.RegularExpressions.Regex.Match(
                    html, @"https://tmpfiles\.org/dl/[^""'<\s]+");
                if (m.Success)
                {
                    string url = m.Value.Replace("&amp;", "&");
                    if (await VerifyImageAsync(url))
                    {
                        lock (_coverCache)
                            _coverCache[track.Path] = (url, DateTime.UtcNow.AddMinutes(4));
                        return url;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static async System.Threading.Tasks.Task<string> PostMultipartAsync(
        string url, (string, string)[] fields, string fileField, byte[] jpeg)
    {
        using var form = new MultipartFormDataContent();
        foreach (var (k, v) in fields) form.Add(new StringContent(v), k);
        var file = new ByteArrayContent(jpeg);
        file.Headers.ContentType =
            new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
        form.Add(file, fileField, "cover.jpg");
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) MusicPlayer/1.0");
        using var resp = await Http.SendAsync(req);
        return await resp.Content.ReadAsStringAsync();
    }

    private static async System.Threading.Tasks.Task<bool> VerifyImageAsync(string url)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 2047);
            using var resp = await Http.SendAsync(req,
                HttpCompletionOption.ResponseHeadersRead);
            return resp.Content.Headers.ContentType?.MediaType?
                .StartsWith("image/") == true;
        }
        catch { return false; }
    }

    private void SendActivity(Track track, bool paused, double pos, double dur, string? image)
    {
        var activity = new Dictionary<string, object?>
        {
            ["details"] = Truncate(track.Title),
            ["type"] = 2,
        };
        if (!string.IsNullOrWhiteSpace(track.Artist))
            activity["state"] = Truncate(track.Artist);
        if (!paused && dur > 1)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long start = now - (long)Math.Clamp(pos, 0, dur);
            activity["timestamps"] = new { start, end = start + (long)dur };
        }
        var assets = new Dictionary<string, object?>();
        if (!string.IsNullOrEmpty(image)) assets["large_image"] = image;
        if (!string.IsNullOrWhiteSpace(track.Album))
            assets["large_text"] = Truncate(track.Album);
        if (assets.Count > 0) activity["assets"] = assets;
        SendFrame(1, new
        {
            cmd = "SET_ACTIVITY",
            args = new { pid = Environment.ProcessId, activity },
            nonce = Guid.NewGuid().ToString(),
        });
    }

    private static string Truncate(string s)
        => s.Length <= 128 ? s : s[..127] + "…";

    private DateTime _nextConnectTry = DateTime.MinValue;

    private bool EnsureConnected()
    {
        lock (_lock)
        {
            if (_pipe?.IsConnected == true) return true;
            // Discord 冇開嗰陣逐個 pipe 試要 3 秒；失敗後 60 秒先再試，
            // 唔好每次切歌/暫停都喺背景燒 3 秒。
            if (DateTime.UtcNow < _nextConnectTry) return false;
            for (int i = 0; i < 10; i++)
            {
                try
                {
                    var pipe = new NamedPipeClientStream(".", $"discord-ipc-{i}",
                        PipeDirection.InOut, PipeOptions.Asynchronous);
                    pipe.Connect(300);
                    _pipe = pipe;
                    // 握手 opcode 0
                    WriteFrameLocked(0, new { v = 1, client_id = BuiltinClientId });
                    ReadFrameLocked();
                    State = "已連接";
                    LastError = "";
                    return true;
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    try { _pipe?.Dispose(); } catch { }
                    _pipe = null;
                }
            }
            _nextConnectTry = DateTime.UtcNow.AddSeconds(60);
            State = "連接失敗（Discord 未開？）";
            return false;
        }
    }

    private void SendFrame(int opcode, object payload)
    {
        try
        {
            if (!EnsureConnected()) return;
            lock (_lock)
            {
                WriteFrameLocked(opcode, payload);
                ReadFrameLocked();
            }
            if (opcode == 1) LastSentAt = DateTime.Now;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            State = "已斷開";
            lock (_lock)
            {
                try { _pipe?.Dispose(); } catch { }
                _pipe = null;
                _lastKey = "";
            }
        }
    }

    private void WriteFrameLocked(int opcode, object payload)
    {
        byte[] body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        byte[] header = new byte[8];
        BitConverter.GetBytes(opcode).CopyTo(header, 0);
        BitConverter.GetBytes(body.Length).CopyTo(header, 4);
        _pipe!.Write(header, 0, 8);
        _pipe.Write(body, 0, body.Length);
        _pipe.Flush();
    }

    private void ReadFrameLocked()
    {
        // 讀走回應，唔俾管道緩衝塞滿；逾時就當冇回應。
        // 用 ReadAsync+逾時，唔用 ReadTimeout 屬性（pipe stream
        // 唔一定支援，設定嗰陣可能直接拋例外令成條連接斷開）。
        byte[] header = new byte[8];
        if (!ReadExact(header, 8)) return;
        int len = BitConverter.ToInt32(header, 4);
        if (len < 0 || len > 1_000_000) throw new IOException("bad frame");
        byte[] body = new byte[len];
        ReadExact(body, len);
    }

    private bool ReadExact(byte[] buffer, int count)
    {
        int read = 0;
        while (read < count)
        {
            var task = _pipe!.ReadAsync(buffer, read, count - read);
            if (!task.Wait(TimeSpan.FromSeconds(2))) return false;
            int n = task.Result;
            if (n == 0) throw new IOException("pipe closed");
            read += n;
        }
        return true;
    }

    public void Dispose()
    {
        try { Clear(); } catch { }
        lock (_lock)
        {
            try { _pipe?.Dispose(); } catch { }
            _pipe = null;
        }
    }
}
