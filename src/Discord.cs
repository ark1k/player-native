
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
    // 管道 IO 專用鎖：背景線程揸住做 Connect/讀寫（最長幾秒），
    // UI 線程 Update/Clear 只掂 _lock，唔再俾 Discord 慢反堵凍結。
    private readonly object _pipeLock = new();
    private NamedPipeClientStream? _pipe;
    private string _lastKey = "";
    // 時間軸去重：seek/變速唔改 key 其餘部分，舊版俾去重擋住唔
    // 重送，Discord 時間軸停喺舊位置。記低上次送出嘅時間錨點
    // （now - pos/rate，正常播放不變）同倍率，錨點郁超過 2 秒
    // 或倍率變咗就當要重送。
    private long _lastTimelineAnchor;
    private double _lastRate = 1.0;
    private string _lastTriedClientId = "";
    private int _connectRetryAttempt;
    // 診斷：連接狀態同失敗原因，設定頁顯示
    public string State { get; private set; } = "未連接";
    public string LastError { get; private set; } = "";
    public DateTime LastSentAt { get; private set; } = DateTime.MinValue;
    // 封面診斷：來源/上載圖床/HTTP 狀態/驗證/Discord 回應，設定頁顯示
    public string CoverDiag { get; private set; } = "未試";
    private int _generation;
    private bool _disposed; // 跟 _generation 一齊喺 _lock 下面改
    // 送出串行佇列：Update/Clear 喺呼叫線程即刻入隊定序，背景逐個
    // 執行，執行嗰陣再核對 generation。舊版各自 Task.Run，快速切歌/
    // 暫停嗰陣舊活動可以遲過新活動/清除先寫入管道，畫面停舊歌；
    // 之後同 key 又俾去重擋住唔重送，永遠唔修正。
    private readonly object _sendChainLock = new();
    private System.Threading.Tasks.Task _sendChain =
        System.Threading.Tasks.Task.CompletedTask;

    private System.Threading.Tasks.Task<string?> EnqueueSend(
        int generation, Func<string?> send)
    {
        lock (_sendChainLock)
        {
            var task = _sendChain.ContinueWith(_ =>
            {
                lock (_lock)
                {
                    if (_disposed || generation != _generation)
                        return (string?)null; // 已被新活動/清除取代
                }
                try { return send(); }
                catch (Exception ex) { return ex.Message; }
            }, System.Threading.Tasks.TaskScheduler.Default);
            _sendChain = task;
            return task;
        }
    }
    private readonly Dictionary<string, (string Url, DateTime Expires)> _coverCache = new();
    // 歌路徑→已上載封面連結：暫停再播同一首（或暫停顯示）嗰陣
    // 第一個活動直接用快取連結，唔好先送預設圖再送封面——兩次
    // SET_ACTIVITY 密密送會俾 Discord 限速/合併，第二下封面要等
    // 一陣先顯示，睇落好似重新 upload。快取連結未過期就一次送啱。
    private readonly Dictionary<string,
        (string Url, DateTime Expires, string Hash)> _trackCoverUrl = new();

    private (string Url, DateTime Expires)? CachedTrackCoverUrl(
        string trackPath)
    {
        lock (_coverCache)
        {
            if (_trackCoverUrl.TryGetValue(trackPath, out var hit)
                && hit.Expires > DateTime.UtcNow)
                return (hit.Url, hit.Expires);
            _trackCoverUrl.Remove(trackPath);
            return null;
        }
    }

    private int _coverRefreshGeneration = -1;

    // 封面連結到期前刷新：長歌/長暫停播過圖床 TTL（約 50 分鐘，
    // tmpfiles 4 分鐘）舊版冇人再上載，Discord 卡封面變破圖
    // 直到切歌。到期前 2 分鐘清走死連結+去重 key 再 Update，
    // 觸發重新上載；期間切歌/清除 generation 變咗就唔做。
    private void ScheduleCoverRefresh(Track track, bool enabled,
        bool showWhenPaused, bool uploadCover,
        Func<Track, (byte[]? Jpeg, string Diag)> coverJpegProvider,
        Func<(double Pos, double Dur, bool Paused)>? liveState,
        int generation, DateTime expires)
    {
        lock (_lock)
        {
            if (_disposed || generation != _generation
                || _coverRefreshGeneration == generation) return;
            _coverRefreshGeneration = generation;
        }
        var delay = expires - TimeSpan.FromMinutes(2) - DateTime.UtcNow;
        if (delay < TimeSpan.FromSeconds(30))
            delay = TimeSpan.FromSeconds(30);
        if (delay > TimeSpan.FromHours(2)) return;
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await System.Threading.Tasks.Task.Delay(delay);
            lock (_lock)
            {
                if (_disposed || generation != _generation) return;
                _lastKey = "";
                _coverRefreshGeneration = -1;
            }
            ForgetTrackCover(track.Path);
            var (pos, dur, paused) =
                liveState?.Invoke() ?? (0, 0, false);
            Update(track, paused, pos, dur, enabled, showWhenPaused,
                uploadCover, coverJpegProvider, liveState);
        });
    }

    private void RememberTrackCover(string trackPath, string hash,
        string url, DateTime expires)
    {
        lock (_coverCache)
        {
            // 順手清過期，封頂免成個音樂庫嘅連結一直留喺記憶體
            foreach (string k in _trackCoverUrl
                .Where(kv => kv.Value.Expires <= DateTime.UtcNow)
                .Select(kv => kv.Key).ToList())
                _trackCoverUrl.Remove(k);
            _trackCoverUrl[trackPath] = (url, expires, hash);
            while (_trackCoverUrl.Count > 128)
                _trackCoverUrl.Remove(_trackCoverUrl.Keys.First());
        }
    }

    // hash 快取封頂+清過期：舊版只入唔出，播幾多首唔同封面
    // 就留幾多條連結喺記憶體。
    private void RememberHashCover(string hash, string url,
        DateTime expires)
    {
        lock (_coverCache)
        {
            foreach (string k in _coverCache
                .Where(kv => kv.Value.Expires <= DateTime.UtcNow)
                .Select(kv => kv.Key).ToList())
                _coverCache.Remove(k);
            _coverCache[hash] = (url, expires);
            while (_coverCache.Count > 128)
                _coverCache.Remove(_coverCache.Keys.First());
        }
    }

    private void ForgetTrackCover(string trackPath)
    {
        lock (_coverCache)
        {
            // 連 hash 快取一齊清：連結死咗/被拒嗰陣唔清，重新上載
            // 嗰步會再攞返同一條死連結，永遠修唔返。
            if (_trackCoverUrl.TryGetValue(trackPath, out var hit))
                _coverCache.Remove(hit.Hash);
            _trackCoverUrl.Remove(trackPath);
        }
    }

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
        string asset = DiscordDetailsSettings
            .SanitizeAssetKey(details.AssetKey);
        // 填 none = 明確唔要預設圖；舊版清空 Asset Key 一律送
        // 預設圖，用戶冇辦法熄走佢。
        if (asset.Equals("none", StringComparison.OrdinalIgnoreCase))
            return null;
        if (asset.Length > 0 && !asset.Any(char.IsWhiteSpace)) return asset;
        return EffectiveClientId(details) == BuiltinClientId
            ? DefaultAssetKey : null;
    }

    public void Update(Track? track, bool paused, double posSecs, double durSecs,
        bool enabled, bool showWhenPaused, bool uploadCover,
        Func<Track, (byte[]? Jpeg, string Diag)> coverJpegProvider,
        Func<(double Pos, double Dur, bool Paused)>? liveState = null)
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
            details.HideDetails, details.ShowTime, details.ShowCover,
            details.StatusText.Trim(),
            line1 ?? "", line2 ?? "", line3 ?? "",
            fallbackImage ?? "", details.Badge.Trim(),
            details.AppName.Trim(),
            // 指紋用自訂 ID 原文（留空=內置），唔將內置 ID 寫入任何字串
            details.ClientId.Trim());
        double rate = AppSettings.EffectivePlaySpeed;
        long anchor = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            - (long)(Math.Clamp(posSecs, 0, Math.Max(durSecs, 0)) / rate);
        int generation;
        lock (_lock)
        {
            if (_disposed) return;
            bool timelineSame = paused || !details.ShowTime
                || (Math.Abs(anchor - _lastTimelineAnchor) <= 2
                    && Math.Abs(rate - _lastRate) < 0.001);
            if (key == _lastKey && timelineSame
                && _pipe?.IsConnected == true
                && _connectedClientId == clientId) return;
            _lastKey = key;
            _lastTimelineAnchor = anchor;
            _lastRate = rate;
            generation = ++_generation;
        }
        // 呢首歌封面連結仲喺快取（暫停再播/切返嚟）就第一個活動
        // 直接送封面，唔行預設圖→封面兩步，免第二次更新俾
        // Discord 限速拖慢、封面遲遲唔出。
        var cachedCover = uploadCover && details.ShowCover
            && !details.HideDetails
            ? CachedTrackCoverUrl(track.Path) : null;
        string? cachedCoverUrl = cachedCover?.Url;
        // 即刻入串行佇列定序（唔等背景線程排程），執行時核對
        // generation：已被切歌/暫停取代就唔送，唔會覆蓋新活動。
        var initialSend = EnqueueSend(generation, () =>
            SendActivity(track, paused, posSecs, durSecs,
                details.ShowCover && !details.HideDetails
                    ? cachedCoverUrl ?? fallbackImage : null,
                details, clientId, generation));
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            // 即刻送活動（快取封面/預設圖），唔好等封面上傳；
            // 未有快取先上載好再更新封面。
            string? err = await initialSend;
            lock (_lock) { if (generation != _generation) return; }
            if (err != null && err.Contains("未連接"))
            {
                // Discord 未開/啱啱開：排程重試，唔使等用戶切歌先
                // 再試（舊版 backoff 期間乜都唔做）。重試用
                // liveState 攞最新位置，唔用舊 pos 計時間軸。
                ScheduleConnectRetry(track, enabled, showWhenPaused,
                    uploadCover, coverJpegProvider, liveState,
                    generation, key);
                return;
            }
            if (err == null) _connectRetryAttempt = 0;
            if (cachedCoverUrl != null && err == null)
            {
                // 快取封面第一下已送啱，唔使再解碼/上載/送第二次
                CoverDiag = $"快取封面連結直接送出（{new Uri(cachedCoverUrl).Host}）";
                ScheduleCoverRefresh(track, enabled, showWhenPaused,
                    uploadCover, coverJpegProvider, liveState,
                    generation, cachedCover!.Value.Expires);
                return;
            }
            if (cachedCoverUrl != null && err != null)
            {
                // 快取連結被拒（圖床提早刪檔等）：清走死連結，
                // 跌落下面重新上載，唔好下次再用返同一條。
                ForgetTrackCover(track.Path);
                CoverDiag = $"快取封面活動被拒：{err}，重新上載";
            }
            else if (err != null) CoverDiag = $"預設圖活動被拒：{err}";
            if (!uploadCover || !details.ShowCover || details.HideDetails)
            {
                CoverDiag = details.HideDetails
                    ? "隱藏詳細信息，只顯示正在播放音樂"
                    : !details.ShowCover
                        ? "專輯封面已關閉，只顯示文字"
                        : fallbackImage == null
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
                var (url, coverExpires) =
                    await GetCoverUrlAsync(track, coverJpegProvider);
                lock (_lock) { if (generation != _generation) return; }
                if (string.IsNullOrEmpty(url)) continue;
                err = await EnqueueSend(generation, () =>
                    SendActivity(track, paused, posSecs, durSecs,
                        url, details, clientId, generation));
                if (err == null)
                {
                    CoverDiag += "；Discord 已接受封面活動";
                    ScheduleCoverRefresh(track, enabled,
                        showWhenPaused, uploadCover,
                        coverJpegProvider, liveState, generation,
                        coverExpires);
                    return;
                }
                CoverDiag += $"；Discord 拒絕封面活動：{err}";
                // 可能係更新限速：等一陣用同一連結再送一次
                await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(3));
                lock (_lock) { if (generation != _generation) return; }
                err = await EnqueueSend(generation, () =>
                    SendActivity(track, paused, posSecs, durSecs,
                        url, details, clientId, generation));
                if (err == null)
                {
                    CoverDiag += "；重送已接受";
                    ScheduleCoverRefresh(track, enabled,
                        showWhenPaused, uploadCover,
                        coverJpegProvider, liveState, generation,
                        coverExpires);
                    return;
                }
                CoverDiag += $"；重送仍被拒：{err}，改送預設圖";
                await EnqueueSend(generation, () =>
                    SendActivity(track, paused, posSecs, durSecs,
                        fallbackImage, details, clientId, generation));
                return;
            }
        });
    }

    // 封面釘選/清除後強制重送：去重 key 冇包封面內容，唔清 key
    // 下一次 Update 會俾去重擋住，Discord 繼續顯示舊封面。
    // 歌→連結對照一齊清（同專輯組員可能借用咗舊封面），hash
    // 快取保留：新封面 hash 唔同自然重新上載，同一張就命中。
    public void ForceResend()
    {
        lock (_lock) { _lastKey = ""; _lastTimelineAnchor = 0; }
        lock (_coverCache) _trackCoverUrl.Clear();
    }

    private void ScheduleConnectRetry(Track track, bool enabled,
        bool showWhenPaused, bool uploadCover,
        Func<Track, (byte[]? Jpeg, string Diag)> coverJpegProvider,
        Func<(double Pos, double Dur, bool Paused)>? liveState,
        int generation, string key)
    {
        if (++_connectRetryAttempt > 15) return; // 約 5 分鐘後放棄，等下次操作
        var delay = _nextConnectTry - DateTime.UtcNow
            + TimeSpan.FromSeconds(1);
        if (delay < TimeSpan.FromSeconds(3)) delay = TimeSpan.FromSeconds(3);
        if (delay > TimeSpan.FromSeconds(25)) delay = TimeSpan.FromSeconds(25);
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await System.Threading.Tasks.Task.Delay(delay);
            lock (_lock)
            {
                // 期間切歌/清除/改設定就唔好用舊參數重送
                if (_disposed || generation != _generation
                    || _lastKey != key) return;
            }
            var (pos, dur, paused) = liveState?.Invoke() ?? (0, 0, false);
            Update(track, paused, pos, dur, enabled, showWhenPaused,
                uploadCover, coverJpegProvider, liveState);
        });
    }

    public void Clear()
    {
        string clientId;
        int generation;
        bool shouldSend;
        lock (_lock)
        {
            // 無論送唔送清除幀都要升 generation：舊版 _lastKey 空+
            // 未連接就直接 return，封面上載中嘅舊活動 generation
            // 冇失效，上載完會喺暫停之後將舊歌送返出嚟。
            shouldSend = !_disposed
                && (_lastKey != "" || _pipe?.IsConnected == true);
            _lastKey = "";
            generation = ++_generation;
            clientId = _connectedClientId.Length > 0
                ? _connectedClientId
                : EffectiveClientId(DiscordDetailsSettings.Load());
        }
        if (!shouldSend) return;
        // 同 Update 一條串行佇列定序：清除唔會俾遲到嘅舊活動覆蓋，
        // 之後嘅新活動亦唔會俾呢幀清走（generation 已被取代就跳過）。
        _ = EnqueueSend(generation, () => SendFrame(1, new
        {
            cmd = "SET_ACTIVITY",
            args = new { pid = Environment.ProcessId, activity = (object?)null },
            nonce = Guid.NewGuid().ToString(),
        }, clientId, generation));
    }

    private async System.Threading.Tasks.Task<(string? Url,
        DateTime Expires)> GetCoverUrlAsync(
        Track track, Func<Track, (byte[]? Jpeg, string Diag)> provider)
    {
        byte[]? jpeg; string providerDiag;
        try { (jpeg, providerDiag) = provider(track); }
        catch (Exception ex) { jpeg = null; providerDiag = $"封面取得例外：{ex.GetType().Name} {ex.Message}"; }
        if (jpeg == null || jpeg.Length == 0)
        {
            CoverDiag = $"封面取得失敗：{providerDiag}";
            return (null, DateTime.MinValue);
        }
        // 快取按封面內容 hash：同專輯共用封面唔使逐首重複上載；
        // 只快取成功，失敗唔入快取（舊版失敗後同首歌永遠唔再試）。
        string cacheKey = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(jpeg));
        (string Url, DateTime Expires)? cacheHit = null;
        lock (_coverCache)
        {
            if (_coverCache.TryGetValue(cacheKey, out var hit)
                && hit.Expires > DateTime.UtcNow)
                cacheHit = hit;
        }
        if (cacheHit != null)
        {
            // 記低歌→連結，下次暫停再播第一下直接送封面
            RememberTrackCover(track.Path, cacheKey,
                cacheHit.Value.Url, cacheHit.Value.Expires);
            CoverDiag = $"{providerDiag}；{jpeg.Length / 1024}KB；快取連結（{new Uri(cacheHit.Value.Url).Host}）";
            return (cacheHit.Value.Url, cacheHit.Value.Expires);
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
                // 每個圖床自己逾時：一個 hang 住唔好等足 HttpClient
                // 嘅 12 秒先試下一個，封面嗰陣已經遲晒。
                using var uploadCts = new CancellationTokenSource(
                    TimeSpan.FromSeconds(8));
                var (status, text) = await PostMultipartAsync(
                    a.Url, a.Fields, a.FileField, jpeg, uploadCts.Token);
                string? url = text.Split('\n').Select(l => l.Trim())
                    .FirstOrDefault(l => a.Prefixes.Any(p => l.StartsWith(p)));
                if (url == null)
                {
                    errors.Add($"{a.Name} HTTP {status} 無有效連結（{Snippet(text)}）");
                    continue;
                }
                using var verifyCts = new CancellationTokenSource(
                    TimeSpan.FromSeconds(5));
                var (ok, detail) = await VerifyImageAsync(url, verifyCts.Token);
                if (!ok)
                {
                    errors.Add($"{a.Name} 連結驗證失敗（{detail}）");
                    continue;
                }
                var expires = DateTime.UtcNow.AddMinutes(a.TtlMin);
                RememberHashCover(cacheKey, url, expires);
                RememberTrackCover(track.Path, cacheKey, url, expires);
                CoverDiag = $"{providerDiag}；{jpeg.Length / 1024}KB；已上載 {a.Name} 並驗證";
                return (url, expires);
            }
            catch (Exception ex)
            {
                errors.Add($"{a.Name} 上載失敗：{ex.GetType().Name} {ex.Message}");
            }
        }
        try
        {
            using var uploadCts = new CancellationTokenSource(
                TimeSpan.FromSeconds(8));
            var (status, text) = await PostMultipartAsync(
                "https://tmpfiles.org/api/v1/upload",
                Array.Empty<(string, string)>(), "file", jpeg,
                uploadCts.Token);
            using var doc = JsonDocument.Parse(text);
            string? view = doc.RootElement.GetProperty("data").GetProperty("url").GetString();
            if (string.IsNullOrEmpty(view))
            {
                errors.Add($"tmpfiles HTTP {status} 無有效連結（{Snippet(text)}）");
            }
            else
            {
                using var viewCts = new CancellationTokenSource(
                    TimeSpan.FromSeconds(5));
                string html = await Http.GetStringAsync(view, viewCts.Token);
                var m = System.Text.RegularExpressions.Regex.Match(
                    html, @"https://tmpfiles\.org/dl/[^""'<\s]+");
                if (!m.Success)
                {
                    errors.Add("tmpfiles 檢視頁找不到直圖連結");
                }
                else
                {
                    string url = m.Value.Replace("&amp;", "&");
                    using var verifyCts = new CancellationTokenSource(
                        TimeSpan.FromSeconds(5));
                    var (ok, detail) = await VerifyImageAsync(url, verifyCts.Token);
                    if (ok)
                    {
                        var expires = DateTime.UtcNow.AddMinutes(4);
                        RememberHashCover(cacheKey, url, expires);
                        RememberTrackCover(track.Path, cacheKey, url, expires);
                        CoverDiag = $"{providerDiag}；{jpeg.Length / 1024}KB；已上載 tmpfiles 並驗證";
                        return (url, expires);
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
        return (null, DateTime.MinValue);
    }

    private static string Snippet(string text)
    {
        string t = text.Trim().Replace("\r", " ").Replace("\n", " ");
        return t.Length <= 80 ? t : t[..80] + "…";
    }

    private static async System.Threading.Tasks.Task<(int Status, string Text)> PostMultipartAsync(
        string url, (string, string)[] fields, string fileField, byte[] jpeg,
        CancellationToken token)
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
        using var resp = await Http.SendAsync(req, token);
        return ((int)resp.StatusCode,
            await resp.Content.ReadAsStringAsync(token));
    }

    private static async System.Threading.Tasks.Task<(bool Ok, string Detail)> VerifyImageAsync(
        string url, CancellationToken token)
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
                HttpCompletionOption.ResponseHeadersRead, token);
            string ct = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (!resp.IsSuccessStatusCode)
                return (false, $"HTTP {(int)resp.StatusCode}，content-type {ct}");
            byte[] head = new byte[16];
            int read = 0;
            using var stream = await resp.Content.ReadAsStreamAsync(token);
            while (read < head.Length)
            {
                int n = await stream.ReadAsync(
                    head.AsMemory(read, head.Length - read), token);
                if (n == 0) break;
                read += n;
            }
            bool magic = read >= 3
                && ((head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
                    || (read >= 4 && head[0] == 0x89 && head[1] == 0x50
                        && head[2] == 0x4E && head[3] == 0x47));
            return ct.StartsWith("image/") || magic
                ? (true, $"HTTP {(int)resp.StatusCode}，{ct}")
                : (false, $"HTTP {(int)resp.StatusCode}，content-type {ct}，開頭不是圖片");
        }
        catch (Exception ex)
        {
            return (false, $"{ex.GetType().Name} {ex.Message}");
        }
    }

    private string? SendActivity(Track track, bool paused, double pos,
        double dur, string? image, DiscordDetailsSettings details,
        string clientId, int generation)
    {
        // 逐級退讓：Discord 拒絕某欄（name/status_display_type/
        // small_image/large_image）唔好成張卡停喺舊歌，剝走嗰欄再送，
        // 其餘設定照送。未連接就唔好逐級重試燒管道。
        string? err = null;
        for (int strip = 0; strip <= 4; strip++)
        {
            var activity = BuildActivity(track, paused, pos, dur, image,
                details, strip);
            err = SendFrame(1, new
            {
                cmd = "SET_ACTIVITY",
                args = new { pid = Environment.ProcessId, activity },
                nonce = Guid.NewGuid().ToString(),
            }, clientId, generation);
            if (err == null) return null;
            if (err.Contains("未連接") || err.Contains("已變更")) return err;
        }
        return err;
    }

    private static Dictionary<string, object?> BuildActivity(
        Track track, bool paused, double pos, double dur, string? image,
        DiscordDetailsSettings details, int strip)
    {
        var (line1, line2, line3) = details.BuildLines(track, paused);
        string statusKind = details.StatusText.Trim().ToLowerInvariant();
        // status_display_type：0=name 1=state 2=details（Discord 官方）。
        // 狀態揀第3行嗰陣 Discord 冇 large_text 選項，將第3行放
        // state、第2行放 large_text，會員名單先顯示到第3行。
        string? state = line2;
        string? largeText = line3;
        int statusType = statusKind switch
        {
            "app" => 0,
            "line2" => 1,
            "line3" => 1,
            _ => 2,
        };
        if (statusKind == "line3" && !details.HideDetails)
        {
            state = line3;
            largeText = line2;
        }
        var activity = new Dictionary<string, object?> { ["type"] = 2 };
        string appName = details.AppName.Trim();
        if (strip < 1 && appName.Length > 0)
            activity["name"] = PadDiscordText(Truncate(appName));
        if (strip < 1)
            activity["status_display_type"] = statusType;
        // Discord details/state/name/large_text/small_text 要
        // 2–128 字：1 字（例如歌名得一個字）成張活動被拒。
        // 補零寬空格到 2 字，顯示唔受影響。
        if (line1 != null) activity["details"] = PadDiscordText(line1);
        if (state != null) activity["state"] = PadDiscordText(state);
        if (details.ShowTime && !details.HideDetails && !paused && dur > 1
            && strip < 4)
        {
            double rate = AppSettings.EffectivePlaySpeed;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            double clampedPos = Math.Clamp(pos, 0, dur);
            long start = now - (long)(clampedPos / rate);
            long end = now + (long)Math.Ceiling((dur - clampedPos) / rate);
            if (end > start)
                activity["timestamps"] = new { start, end };
        }
        if (!details.HideDetails && strip < 4)
        {
            var assets = new Dictionary<string, object?>();
            if (details.ShowCover && !string.IsNullOrEmpty(image)
                && strip < 3)
                assets["large_image"] = image;
            if (largeText != null)
                assets["large_text"] = PadDiscordText(largeText);
            string badge = details.Badge.Trim();
            string? smallImage = badge.ToLowerInvariant() switch
            {
                "" or "none" => null,
                "app" => FallbackImage(details),
                "playing" => "playing",
                _ => badge.Any(char.IsWhiteSpace) ? null : badge,
            };
            if (!string.IsNullOrEmpty(smallImage) && strip < 2)
            {
                assets["small_image"] = smallImage;
                string smallText = appName.Length > 0 ? appName : "Music Player";
                assets["small_text"] =
                    PadDiscordText(Truncate(smallText));
            }
            if (assets.Count > 0) activity["assets"] = assets;
        }
        return activity;
    }

    private DateTime _nextConnectTry = DateTime.MinValue;

    private bool EnsureConnected(string clientId,
        bool onlyIfConnected = false)
    {
        lock (_pipeLock)
        {
            // Dispose 之後唔准再連：清除幀只用現有管道送，
            // 冇連接就唔好為咗清除而重新連接（舊版 Dispose
            // 送清除幀經 EnsureConnected 可以重連返）。
            lock (_lock) { if (_disposed && !onlyIfConnected) return false; }
            if (onlyIfConnected)
                return _pipe?.IsConnected == true
                    && _connectedClientId == clientId;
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
            // 改啱 Client ID 要即刻重試：舊 ID 失敗留低嘅 backoff
            // 唔應該擋住新 ID（舊版要等足 60 秒）。
            if (clientId != _lastTriedClientId)
                _nextConnectTry = DateTime.MinValue;
            _lastTriedClientId = clientId;
            // Discord 冇開嗰陣逐個 pipe 試要 3 秒；失敗後 20 秒先再試
            // （排程重試會喺到期後自動再嚟），唔好每次切歌都燒 3 秒，
            // 後開 Discord 亦唔使等成分鐘。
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
                        _nextConnectTry = DateTime.UtcNow.AddSeconds(20);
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
            _nextConnectTry = DateTime.UtcNow.AddSeconds(20);
            State = "連接失敗（Discord 未開？）";
            return false;
        }
    }

    // 回傳 null = Discord 接受；否則回傳拒絕原因（診斷用）。
    private string? SendFrame(int opcode, object payload, string clientId,
        int generation, bool onlyIfConnected = false)
    {
        try
        {
            if (!EnsureConnected(clientId, onlyIfConnected))
                return "Discord 未連接";
            string? response;
            lock (_pipeLock)
            {
                // 等鎖期間可能已因 ID 變更重連：舊活動唔好寫入新管道。
                if (_connectedClientId != clientId)
                    return "Client ID 已變更，略過舊活動";
                WriteFrameLocked(opcode, payload);
                response = ReadFrameLocked();
            }
            if (opcode == 1) LastSentAt = DateTime.Now;
            string? error = ParseErrorResponse(response);
            if (error != null)
            {
                // ERROR 回應都要清去重 key：舊版淨例外先清，
                // Discord 拒絕之後同 key 永遠俾去重擋住唔重送，
                // 卡停喺舊歌/冇卡。淨清自己嗰代，唔清新歌 key。
                lock (_lock)
                {
                    if (generation == _generation) _lastKey = "";
                }
            }
            return error;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            State = "已斷開";
            lock (_pipeLock)
            {
                try { _pipe?.Dispose(); } catch { }
                _pipe = null;
                _connectedClientId = "";
            }
            // 淨係清返自己嗰代嘅去重 key：送出期間已切歌嘅話，
            // 唔好清走新歌 key 令佢之後俾誤判/重送。
            lock (_lock)
            {
                if (generation == _generation) _lastKey = "";
            }
            return ex.Message;
        }
    }

    private static string Truncate(string s)
        => s.Length <= 128 ? s : s[..127] + "…";

    private static string PadDiscordText(string s)
        => s.Length == 1 ? s + "\u200B" : s;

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
            // 逾時唔可以當冇回應繼續用同一管道：遲到嘅回應會俾
            // 下一次讀當成新回應，串流錯位之後全部讀錯。拋例外
            // 令呼叫方斷開重連，管道連同未完成讀取一齊 dispose。
            _ = task.ContinueWith(t => _ = t.Exception,
                System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
            if (!task.Wait(TimeSpan.FromSeconds(2)))
                throw new TimeoutException("Discord 回應逾時，斷開重連");
            int n = task.Result;
            if (n == 0) throw new IOException("pipe closed");
            read += n;
        }
        return true;
    }

    public void Dispose()
    {
        string clientId;
        int generation;
        bool wasConnected;
        lock (_lock)
        {
            if (_disposed) return;
            // 先失效所有排隊中/上載中嘅舊活動，唔好 Dispose 之後
            // 佇列仲送出甚至重新連接管道。
            _disposed = true;
            _lastKey = "";
            generation = ++_generation;
            wasConnected = _pipe?.IsConnected == true;
            clientId = _connectedClientId;
        }
        try
        {
            // 同步送清除幀（經 _pipeLock 同進行中送出串行），
            // 唔好入佇列等程式閂咗先送。
            if (wasConnected && clientId.Length > 0)
                SendFrame(1, new
                {
                    cmd = "SET_ACTIVITY",
                    args = new
                    {
                        pid = Environment.ProcessId,
                        activity = (object?)null,
                    },
                    nonce = Guid.NewGuid().ToString(),
                }, clientId, generation, onlyIfConnected: true);
        }
        catch { }
        lock (_pipeLock)
        {
            try { _pipe?.Dispose(); } catch { }
            _pipe = null;
            _connectedClientId = "";
        }
    }
}
