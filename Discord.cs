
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
    // 封面診斷：來源/上載圖床/HTTP 狀態/驗證/Discord 回應，設定頁顯示
    public string CoverDiag { get; private set; } = "未試";
    private int _generation;
    private readonly Dictionary<string, (string Url, DateTime Expires)> _coverCache = new();
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };

    // 目前管道用緊邊個 Client ID 握手（內置定自訂）：自訂 ID 變更
    // 要斷開重連，唔可以喺舊 ID 嘅管道繼續送。值永遠唔入診斷/UI。
    private string _connectedClientId = "";

    // 自訂 ID 純數字先用；留空/格式唔啱用內置（唔顯示、唔報告）。
    private static string EffectiveClientId(DiscordDetailsSettings details)
    {
        string custom = details.ClientId.Trim();
        return custom.Length > 0 && custom.All(char.IsDigit)
            ? custom : BuiltinClientId;
    }

    // 預設圖：自訂 AssetKey 優先；冇填而用自訂 ID 嗰陣唔好送內置
    // 程式嘅 asset key（喺自訂程式後台唔存在，會變破圖），寧願冇圖
    // 等封面上載。用內置 ID 先至用內置預設圖。
    private static string? FallbackImage(DiscordDetailsSettings details)
    {
        string asset = details.AssetKey.Trim();
        if (asset.Length > 0 && !asset.Any(char.IsWhiteSpace)) return asset;
        return EffectiveClientId(details) == BuiltinClientId
            ? DefaultAssetKey : null;
    }

    public void Update(Track? track, bool paused, double posSecs, double durSecs,
        bool enabled, bool showWhenPaused, bool uploadCover,
        Func<Track, (byte[]? Jpeg, string Diag)> coverJpegProvider)
    {
        if (!enabled || track == null || (paused && !showWhenPaused))
        {
            Clear();
            return;
        }
        // 細節設定每次送出前讀最新：設定頁改完經 watcher 觸發
        // UpdateIntegrations 嚟到呢度，唔使等切歌。去重 key 要包埋
        // 細節指紋，唔係改咗行文/ID/AssetKey 會俾舊 key 擋住唔重送。
        var details = DiscordDetailsSettings.Load();
        string clientId = EffectiveClientId(details);
        string? fallbackImage = FallbackImage(details);
        var (line1, line2, line3) = details.BuildLines(track, paused);
        string key = string.Join("|", track.Path, paused, uploadCover,
            details.HideDetails, details.ShowTime,
            line1 ?? "", line2 ?? "", line3 ?? "",
            fallbackImage ?? "", details.Badge.Trim(),
            details.AppName.Trim(),
            // 指紋用自訂 ID 原文（留空=內置），唔將內置 ID 寫入任何字串
            details.ClientId.Trim());
        int generation;
        lock (_lock)
        {
            if (key == _lastKey && _pipe?.IsConnected == true
                && _connectedClientId == clientId) return;
            _lastKey = key;
            generation = ++_generation;
        }
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            // 即刻送活動（預設圖），唔好等封面上傳；上載好再更新封面。
            // 世代守衛：已切歌/清除就唔好用舊歌封面覆蓋新活動。
            string? err = SendActivity(track, paused, posSecs, durSecs,
                fallbackImage, details, clientId);
            if (err != null) CoverDiag = $"預設圖活動被拒：{err}";
            if (!uploadCover)
            {
                CoverDiag = fallbackImage == null
                    ? "封面上載已關閉，自訂 ID 未填 Asset Key，只顯示文字"
                    : "封面上載已關閉，只顯示預設圖";
                return;
            }
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (attempt > 0)
                {
                    await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(15));
                    lock (_lock) { if (generation != _generation) return; }
                }
                string? url = await GetCoverUrlAsync(track, coverJpegProvider);
                lock (_lock) { if (generation != _generation) return; }
                if (string.IsNullOrEmpty(url)) continue;
                err = SendActivity(track, paused, posSecs, durSecs,
                    url, details, clientId);
                if (err == null)
                {
                    CoverDiag += "；Discord 已接受封面活動";
                    return;
                }
                CoverDiag += $"；Discord 拒絕封面活動：{err}";
                // 可能係更新限速：等一陣用同一連結再送一次
                await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(3));
                lock (_lock) { if (generation != _generation) return; }
                err = SendActivity(track, paused, posSecs, durSecs,
                    url, details, clientId);
                if (err == null)
                {
                    CoverDiag += "；重送已接受";
                    return;
                }
                CoverDiag += $"；重送仍被拒：{err}，改送預設圖";
                SendActivity(track, paused, posSecs, durSecs,
                    fallbackImage, details, clientId);
                return;
            }
        });
    }

    public void Clear()
    {
        string clientId;
        lock (_lock)
        {
            if (_lastKey == "" && _pipe?.IsConnected != true) return;
            _lastKey = "";
            _generation++;
            clientId = _connectedClientId.Length > 0
                ? _connectedClientId
                : EffectiveClientId(DiscordDetailsSettings.Load());
        }
        _ = System.Threading.Tasks.Task.Run(() => SendFrame(1, new
        {
            cmd = "SET_ACTIVITY",
            args = new { pid = Environment.ProcessId, activity = (object?)null },
            nonce = Guid.NewGuid().ToString(),
        }, clientId));
    }

    private async System.Threading.Tasks.Task<string?> GetCoverUrlAsync(
        Track track, Func<Track, (byte[]? Jpeg, string Diag)> provider)
    {
        byte[]? jpeg; string providerDiag;
        try { (jpeg, providerDiag) = provider(track); }
        catch (Exception ex) { jpeg = null; providerDiag = $"封面取得例外：{ex.GetType().Name} {ex.Message}"; }
        if (jpeg == null || jpeg.Length == 0)
        {
            CoverDiag = $"封面取得失敗：{providerDiag}";
            return null;
        }
        // 快取按封面內容 hash：同專輯共用封面唔使逐首重複上載；
        // 只快取成功，失敗唔入快取（舊版失敗後同首歌永遠唔再試）。
        string cacheKey = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(jpeg));
        lock (_coverCache)
        {
            if (_coverCache.TryGetValue(cacheKey, out var hit)
                && hit.Expires > DateTime.UtcNow)
            {
                CoverDiag = $"{providerDiag}；{jpeg.Length / 1024}KB；快取連結（{new Uri(hit.Url).Host}）";
                return hit.Url;
            }
        }
        var errors = new List<string>();
        // 圖床次序跟舊版：Litterbox > Uguu > tmpfiles，逐個試、驗證係圖片
        var attempts = new (string Name, string Url, (string, string)[] Fields, string FileField, string[] Prefixes, int TtlMin)[]
        {
            ("Litterbox", "https://litterbox.catbox.moe/resources/internals/api.php",
                new[] { ("reqtype", "fileupload"), ("time", "1h") }, "fileToUpload",
                new[] { "https://litter.catbox.moe/" }, 50),
            ("Uguu", "https://uguu.se/upload?output=text",
                Array.Empty<(string, string)>(), "files[]",
                new[] { "https://uguu.se/", "https://a.uguu.se/" }, 50),
        };
        foreach (var a in attempts)
        {
            try
            {
                var (status, text) = await PostMultipartAsync(a.Url, a.Fields, a.FileField, jpeg);
                string? url = text.Split('\n').Select(l => l.Trim())
                    .FirstOrDefault(l => a.Prefixes.Any(p => l.StartsWith(p)));
                if (url == null)
                {
                    errors.Add($"{a.Name} HTTP {status} 無有效連結（{Snippet(text)}）");
                    continue;
                }
                var (ok, detail) = await VerifyImageAsync(url);
                if (!ok)
                {
                    errors.Add($"{a.Name} 連結驗證失敗（{detail}）");
                    continue;
                }
                lock (_coverCache)
                    _coverCache[cacheKey] = (url, DateTime.UtcNow.AddMinutes(a.TtlMin));
                CoverDiag = $"{providerDiag}；{jpeg.Length / 1024}KB；已上載 {a.Name} 並驗證";
                return url;
            }
            catch (Exception ex)
            {
                errors.Add($"{a.Name} 上載失敗：{ex.GetType().Name} {ex.Message}");
            }
        }
        try
        {
            var (status, text) = await PostMultipartAsync(
                "https://tmpfiles.org/api/v1/upload",
                Array.Empty<(string, string)>(), "file", jpeg);
            using var doc = JsonDocument.Parse(text);
            string? view = doc.RootElement.GetProperty("data").GetProperty("url").GetString();
            if (string.IsNullOrEmpty(view))
            {
                errors.Add($"tmpfiles HTTP {status} 無有效連結（{Snippet(text)}）");
            }
            else
            {
                string html = await Http.GetStringAsync(view);
                var m = System.Text.RegularExpressions.Regex.Match(
                    html, @"https://tmpfiles\.org/dl/[^""'<\s]+");
                if (!m.Success)
                {
                    errors.Add("tmpfiles 檢視頁找不到直圖連結");
                }
                else
                {
                    string url = m.Value.Replace("&amp;", "&");
                    var (ok, detail) = await VerifyImageAsync(url);
                    if (ok)
                    {
                        lock (_coverCache)
                            _coverCache[cacheKey] = (url, DateTime.UtcNow.AddMinutes(4));
                        CoverDiag = $"{providerDiag}；{jpeg.Length / 1024}KB；已上載 tmpfiles 並驗證";
                        return url;
                    }
                    errors.Add($"tmpfiles 連結驗證失敗（{detail}）");
                }
            }
        }
        catch (Exception ex)
        {
            errors.Add($"tmpfiles 上載失敗：{ex.GetType().Name} {ex.Message}");
        }
        CoverDiag = $"{providerDiag}；{jpeg.Length / 1024}KB；全部圖床失敗：" + string.Join("；", errors);
        return null;
    }

    private static string Snippet(string text)
    {
        string t = text.Trim().Replace("\r", " ").Replace("\n", " ");
        return t.Length <= 80 ? t : t[..80] + "…";
    }

    private static async System.Threading.Tasks.Task<(int Status, string Text)> PostMultipartAsync(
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
        req.Headers.Accept.ParseAdd("*/*");
        using var resp = await Http.SendAsync(req);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }

    private static async System.Threading.Tasks.Task<(bool Ok, string Detail)> VerifyImageAsync(string url)
    {
        // 驗證真係圖片：content-type 係 image/*，或者開頭係 JPEG/PNG
        // magic bytes（部分圖床回 octet-stream，舊版淨睇 content-type
        // 會誤殺成功上載）。Range 唔受支援就退回普通 GET 讀開頭。
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) MusicPlayer/1.0");
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 2047);
            using var resp = await Http.SendAsync(req,
                HttpCompletionOption.ResponseHeadersRead);
            string ct = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (!resp.IsSuccessStatusCode)
                return (false, $"HTTP {(int)resp.StatusCode}，content-type {ct}");
            byte[] head = new byte[16];
            int read = 0;
            using var stream = await resp.Content.ReadAsStreamAsync();
            while (read < head.Length)
            {
                int n = await stream.ReadAsync(head, read, head.Length - read);
                if (n == 0) break;
                read += n;
            }
            bool magic = read >= 3
                && ((head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
                    || (read >= 4 && head[0] == 0x89 && head[1] == 0x50
                        && head[2] == 0x4E && head[3] == 0x47));
            return ct.StartsWith("image/") || magic
                ? (true, $"HTTP {(int)resp.StatusCode}，{ct}")
                : (false, $"HTTP {(int)resp.StatusCode}，content-type {ct}，開頭唔係圖片");
        }
        catch (Exception ex)
        {
            return (false, $"{ex.GetType().Name} {ex.Message}");
        }
    }

    private string? SendActivity(Track track, bool paused, double pos,
        double dur, string? image, DiscordDetailsSettings details,
        string clientId)
    {
        // 三行文字跟用戶模板（BuildLines）；HideDetails 開咗三行都唔送，
        // 淨係留封面/時間。舊版寫死歌名/歌手/專輯，設定頁改咩都冇用。
        var (line1, line2, line3) = details.BuildLines(track, paused);
        var activity = new Dictionary<string, object?> { ["type"] = 2 };
        if (line1 != null) activity["details"] = line1;
        if (line2 != null) activity["state"] = line2;
        if (details.ShowTime && !paused && dur > 1)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long start = now - (long)Math.Clamp(pos, 0, dur);
            activity["timestamps"] = new { start, end = start + (long)dur };
        }
        var assets = new Dictionary<string, object?>();
        if (!string.IsNullOrEmpty(image)) assets["large_image"] = image;
        if (line3 != null) assets["large_text"] = line3;
        // 徽章（跟舊版 none/app/playing）：藝術品右下小圖。
        // app=程式圖標 asset、playing=播放中圖標 asset；填其他
        // 無空格文字當自訂 asset key。AppName 冇 activity 欄位
        // （程式名 Discord 後台定死），用作徽章懸停文字。
        string badge = details.Badge.Trim();
        string? smallImage = badge.ToLowerInvariant() switch
        {
            "" or "none" => null,
            "app" => FallbackImage(details),
            "playing" => "playing",
            _ => badge.Any(char.IsWhiteSpace) ? null : badge,
        };
        if (!string.IsNullOrEmpty(smallImage))
        {
            assets["small_image"] = smallImage;
            string smallText = details.AppName.Trim();
            if (smallText.Length > 0)
                assets["small_text"] = Truncate(smallText);
        }
        if (assets.Count > 0) activity["assets"] = assets;
        return SendFrame(1, new
        {
            cmd = "SET_ACTIVITY",
            args = new { pid = Environment.ProcessId, activity },
            nonce = Guid.NewGuid().ToString(),
        }, clientId);
    }

    private DateTime _nextConnectTry = DateTime.MinValue;

    private bool EnsureConnected(string clientId)
    {
        lock (_lock)
        {
            if (_pipe?.IsConnected == true
                && _connectedClientId == clientId)
                return true;
            if (_pipe?.IsConnected == true)
            {
                // Client ID 變更：舊管道係舊 ID 握手，活動會掛喺舊程式
                // 名下。斷開重連，唔好等重開程式先生效。
                try { _pipe.Dispose(); } catch { }
                _pipe = null;
                _connectedClientId = "";
                _nextConnectTry = DateTime.MinValue;
                State = "重新連接中（Client ID 已變更）";
            }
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
                    // 握手 opcode 0：用有效 ID（自訂優先，留空內置）
                    WriteFrameLocked(0, new { v = 1, client_id = clientId });
                    string? handshake = ReadFrameLocked();
                    string? handshakeError = ParseErrorResponse(handshake);
                    if (handshakeError != null)
                    {
                        // ID 唔啱 Discord 會拒握手：唔好當連咗之後每送
                        // 一次先失敗。錯誤訊息唔包 ID 本身。
                        LastError = $"Discord 拒絕連接：{handshakeError}";
                        try { _pipe.Dispose(); } catch { }
                        _pipe = null;
                        _connectedClientId = "";
                        _nextConnectTry = DateTime.UtcNow.AddSeconds(60);
                        State = "連接失敗（檢查自訂 Client ID）";
                        return false;
                    }
                    _connectedClientId = clientId;
                    State = "已連接";
                    LastError = "";
                    return true;
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    try { _pipe?.Dispose(); } catch { }
                    _pipe = null;
                    _connectedClientId = "";
                }
            }
            _nextConnectTry = DateTime.UtcNow.AddSeconds(60);
            State = "連接失敗（Discord 未開？）";
            return false;
        }
    }

    // 回傳 null = Discord 接受；否則回傳拒絕原因（診斷用）。
    private string? SendFrame(int opcode, object payload, string clientId)
    {
        try
        {
            if (!EnsureConnected(clientId)) return "Discord 未連接";
            string? response;
            lock (_lock)
            {
                // 等鎖期間可能已因 ID 變更重連：舊活動唔好寫入新管道。
                if (_connectedClientId != clientId)
                    return "Client ID 已變更，略過舊活動";
                WriteFrameLocked(opcode, payload);
                response = ReadFrameLocked();
            }
            if (opcode == 1) LastSentAt = DateTime.Now;
            return ParseErrorResponse(response);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            State = "已斷開";
            lock (_lock)
            {
                try { _pipe?.Dispose(); } catch { }
                _pipe = null;
                _connectedClientId = "";
                _lastKey = "";
            }
            return ex.Message;
        }
    }

    private static string Truncate(string s)
        => s.Length <= 128 ? s : s[..127] + "…";

    private static string? ParseErrorResponse(string? response)
    {
        if (string.IsNullOrEmpty(response)) return null;
        try
        {
            using var doc = JsonDocument.Parse(response);
            var root = doc.RootElement;
            string evt = root.TryGetProperty("evt", out var e)
                ? e.GetString() ?? "" : "";
            if (!evt.Equals("ERROR", StringComparison.OrdinalIgnoreCase))
                return null;
            if (root.TryGetProperty("data", out var data))
            {
                string msg = data.TryGetProperty("message", out var m)
                    ? m.GetString() ?? "" : "";
                string code = data.TryGetProperty("code", out var c)
                    ? c.ToString() : "";
                return $"{msg}（code {code}）".Trim();
            }
            return "Discord 回傳 ERROR";
        }
        catch { return null; }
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

    private string? ReadFrameLocked()
    {
        // 讀走回應，唔俾管道緩衝塞滿；逾時就當冇回應。
        // 用 ReadAsync+逾時，唔用 ReadTimeout 屬性（pipe stream
        // 唔一定支援，設定嗰陣可能直接拋例外令成條連接斷開）。
        byte[] header = new byte[8];
        if (!ReadExact(header, 8)) return null;
        int len = BitConverter.ToInt32(header, 4);
        if (len < 0 || len > 1_000_000) throw new IOException("bad frame");
        byte[] body = new byte[len];
        if (!ReadExact(body, len)) return null;
        return Encoding.UTF8.GetString(body);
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
