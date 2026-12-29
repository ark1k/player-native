using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MusicPlayerNative;

// 線上歌詞搜尋：由舊版 (music-player-windows/src/index.html) 嘅
// fetchOnlineLyrics / pickBestLyricResult / tryLrcCx / tryOvh 逐條規則移植，
// 唔好喺度自行放寬配對——舊版每一道把關都係入錯詞之後先加返嚟嘅。
//
// 來源次序（完整歌名搵到即停，唔多發請求，唔俾原版搶走已啱嘅詞）：
//   LRCLIB：1 完整歌名+歌手（有 emoji 照帶）→ 1.1 清潔核心名淨查
//           （延後模式，見下；冇 emoji 核心名嗰次查詢就係呢步）
//           → 1.5 冇 emoji 歌名+歌手 → 1.6 羅馬拼音歌手+清潔歌名
//           （舊版決定性一步，提早行，見下）→ 2 拆歌手逐段
//           → 3 淨歌名
//           → 4 剝括號歌名 → 5 清潔後綴歌名（空格/黐住 cover 名、Ver、feat.，
//             只喺清楚可分先剝）→ 5.5 清潔歌名+feat. 歌手（同步版可能
//             以 feat. 歌手做主歌手登記）→ 5.6 清潔歌名淨查（時長把關）
//           → 6 「 + 」合併歌名逐段（只限無歌手）
//           → 7 羅馬拼音歌名 → 8 羅馬拼音歌手
//   之後先 lrc.cx（同步優先，純文字延後），最後 lyrics.ovh 純文字。
// 延後後備次序：錯版本同步 > 純文字 > 完整羅馬拼音（行晒成條鏈先用返）。
//
// 嚴格配對（永遠唔淨靠歌名）：
//   - 候選歌手/專輯/歌名逐項評分；歌手明確唔啱又時長差 >5 秒直接拒絕；
//     同名歧義（≥3 個唔同時長接近嘅同名歌手、冇一個對得上）時歌手唔啱一律拒絕。
//   - 淨歌名/清潔歌名/拼音等後備步一律時長把關 ±5 秒；本曲時長未知就全部唔接受。
//   - 未知歌手（未知歌手/未知藝人/unknown/various artists）當無歌手：
//     第一步即淨歌名 + 時長把關，lrc.cx / lyrics.ovh 需要歌手所以跳過。
//   - 語言：原曲語言優先評分；外文錯配（泰米爾文入日文歌嗰類）硬拒絕；
//     CJK 歌成首羅馬拼音/成首英文詞拒絕，但稀疏/部分拼音/原文混雜寬鬆接受；
//     標籤全拉丁而搵到完整拼音版先延後搵原文版，真係冇先用拼音做最後後備。
//
// 用法：var text = await OnlineLyrics.SearchAsync(track, ct);
//       要診斷（設定頁顯示/截圖）用 SearchWithDiagnosticsAsync 嘅回傳，
//       LastDiagnostics 只係最近一次搜尋嘅副本，並發搜尋會互相覆蓋。
public static class OnlineLyrics
{
    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MusicPlayerNative/1.0 (online lyrics)");
        return http;
    }

    /// <summary>最近一次搜尋嘅逐步診斷（並發時以 SearchWithDiagnosticsAsync 回傳為準）。</summary>
    public static string LastDiagnostics { get; private set; } = "未搜尋";
    private static int _diagnosticsGen;

    /// <summary>冇真正上網搜尋嗰陣（例如編輯版純文字唔自動升級）
    /// 寫明原因入診斷，唔好留返上一首嘅舊診斷俾人誤判。</summary>
    public static void NoteDiagnostics(string note)
    {
        System.Threading.Interlocked.Increment(ref _diagnosticsGen);
        LastDiagnostics = note;
    }

    // LRCLIB 請求節流：實測連續即刻發查詢會俾 HTTP 429，
    // 決定性嗰步（清潔歌名淨查）一俾限流，成條鏈就出純文字，
    // 之後每一步再發只會令限流更耐。全部搜尋（目前歌＋預載
    // 下一首）共用一條隊，請求之間最少隔 600ms；429 就等
    // Retry-After（冇就退避 2 秒、5 秒）重試同一查詢兩次，
    // 重試都唔得就停發 LRCLIB 餘下步驟，唔再轟炸。
    private static readonly System.Threading.SemaphoreSlim LrclibGate =
        new(1, 1);
    private static DateTimeOffset _lastLrclibRequest =
        DateTimeOffset.MinValue;

    /// <summary>搜尋線上歌詞，回 LRC（同步）或純文字；搵唔到/全部被把關拒絕回 null。</summary>
    public static async Task<string?> SearchAsync(Track track, CancellationToken cancellationToken = default)
    {
        var (text, _, _, _, _) = await SearchWithDiagnosticsAsync(track, cancellationToken).ConfigureAwait(false);
        return text;
    }

    /// <summary>同 SearchAsync，另回來源名（LRCLIB 在線歌詞 / lrc.cx 在線歌詞 /
    /// lyrics.ovh 在線歌詞（純文字））、逐步診斷文字，同 Cacheable：
    /// 弱證據後備（配對欠佳延後、lrc.cx 無標籤、lyrics.ovh 淨語言
    /// 把關、CanBeatPlain 唔過嘅延後同步）照顯示但唔可以寫快取，
    /// 唔係入錯一次就永久毒快取。RateLimited：LRCLIB 429 重試後
    /// 仍失敗、搜尋未行完，呼叫方唔好當「試過搵唔到」記低。</summary>
    public static async Task<(string? Text, string Source, string Diagnostics, bool Cacheable, bool RateLimited)> SearchWithDiagnosticsAsync(
        Track track, CancellationToken cancellationToken = default,
        bool updateDiagnostics = true)
    {
        var ctx = new SearchContext(track);
        // 預載下一首唔寫診斷：之前預載搜尋遲開始就覆寫目前歌
        // 診斷，用戶截設定頁睇到嘅係下一首嘅搜尋，查唔到目前
        // 首點解出純文字。診斷淨留目前歌/親手重新搜尋嗰次。
        int diagGen = updateDiagnostics
            ? System.Threading.Interlocked.Increment(
                ref _diagnosticsGen)
            : -1;
        try
        {
            await RunChainAsync(ctx, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (updateDiagnostics
                && diagGen == System.Threading.Volatile.Read(
                    ref _diagnosticsGen))
                LastDiagnostics = ctx.DiagnosticsText();
        }
        return (ctx.AcceptedText, ctx.AcceptedSource, ctx.DiagnosticsText(),
            ctx.AcceptedCacheable, ctx.LrclibRateLimited);
    }

    // ---------- 搜尋鏈 ----------

    private static async Task RunChainAsync(SearchContext ctx, CancellationToken ct)
    {
        string title = ctx.Title, artist = ctx.Artist;
        if (title.Length == 0)
        {
            ctx.Log("歌名為空，跳過線上搜尋");
            return;
        }
        ctx.Log($"開始：歌名「{title}」歌手「{(artist.Length == 0 ? "(無/未知)" : artist)}」" +
                $"專輯「{ctx.Track.Album}」時長 {(ctx.Duration > 0 ? ctx.Duration.ToString("0.0", CultureInfo.InvariantCulture) + "s" : "未知")}");

        // 1) 歌名 + 歌手（無歌手即淨歌名，過時長把關）
        //    完整歌名查一次：有 emoji 照帶 emoji 查，emoji 計埋
        //    唔係剝走就算。
        if (await LrclibStepAsync(ctx, "LRCLIB 完整歌名+歌手", title, artist, durationGate: artist.Length == 0, ct).ConfigureAwait(false)) return;

        // 1.1) 清潔核心名淨查（延後模式）：同步版好多時以乾淨歌名
        //    +另一種文字系統嘅歌手名登記（主歌手原文名、同步版
        //    拼音名，feat. 名亦係另一種寫法），帶歌手嘅查詢全部
        //    只召回純文字版，要去到成條鏈第八個查詢（清潔淨查）
        //    先召回同步版，之後仲要行晒餘下步驟先顯示——中途
        //    切歌取消、逾時、限流任何一樣，結果就成份丟棄，
        //    永久出純文字。呢步提早用核心名淨查召回候選入後備
        //    池，延後模式唔即刻採用（唔搶走後面歌手啱嘅版本）；
        //    延後同步證據夠強（核心名全等、時長差 ≤5 秒、覆蓋
        //    ≥85%、贏到純文字後備）就即刻收尾，唔再發之後嘅
        //    請求。清潔名同原名一樣就跳過（第 3 步淨歌名已係
        //    同一查詢，而且位置唔後）。
        string cleaned = CleanSearchTitle(title, artist);
        if (artist.Length > 0 && cleaned.Length > 0
            && !cleaned.Equals(title, StringComparison.OrdinalIgnoreCase))
        {
            if (await LrclibStepAsync(ctx, "LRCLIB 清潔歌名淨查(提早)", cleaned, "", durationGate: true, ct, deferOnly: true, decisive: true).ConfigureAwait(false)) return;
        }

        // 1.5) 冇 emoji 歌名再查一次：同一首歌可以一邊登記帶
        //    emoji、一邊冇，完整名查唔到嗰陣冇 emoji 名先召回
        //    到。冇 emoji（同原名一樣）就跳過，唔重複查。
        string noEmojiTitle = StripEmojiTitle(title);
        if (noEmojiTitle.Length > 0
            && !noEmojiTitle.Equals(title, StringComparison.OrdinalIgnoreCase))
        {
            if (await LrclibStepAsync(ctx, "LRCLIB 冇emoji歌名+歌手", noEmojiTitle, artist, durationGate: artist.Length == 0, ct).ConfigureAwait(false)) return;
        }

        // 1.6) 羅馬拼音歌手 + 清潔歌名（舊版決定性一步，提早行）：
        //    有 emoji 嗰首舊版就係靠呢步搵到動態——歌手假名段
        //    轉拼音（吉本おじさん → ojisan）配清潔核心名查，來源
        //    淨返以拼音歌手登記嘅同步版，冇純文字正確版同佢爭，
        //    唔使靠後備池證據門檻贏純文字。之前呢步排到成條鏈
        //    第八個查詢，前面一俾限流（429 終止餘下 LRCLIB 步）
        //    或者中途取消，永遠行唔到呢步，掉返轉冇 emoji 嗰首
        //    第三步淨歌名就召回同步版、早早收尾，所以一邊得
        //    一邊唔得。而家提早到鏈頭，延後模式入池：
        //    證據夠強即收尾，唔搶後面歌手啱嘅版本；限流嗰陣
        //    呢步係決定性後備，照試一次（見 LrclibStepAsync
        //    decisive），唔俾前面嘅 429 殺走。冇假名歌手跳過，
        //    後面第 8 步拼音歌名試法照舊。
        string romajiArtistEarly = RomajiArtistName(artist);
        if (romajiArtistEarly.Length > 0 && cleaned.Length > 0)
        {
            if (await LrclibStepAsync(ctx, "LRCLIB 拼音歌手(提早)", cleaned, romajiArtistEarly, durationGate: true, ct, deferOnly: true, decisive: true).ConfigureAwait(false)) return;
        }

        // 2) 歌手標籤合併兩種寫法（原文名 / 拼音名等）：完整查詢失敗先逐段查，
        //    段數 <2 跳過；候選配對本身已接受任何一段對得上。
        var segs = ArtistSegments(artist);
        if (segs.Count >= 2)
        {
            foreach (string seg in segs)
            {
                if (await LrclibStepAsync(ctx, "LRCLIB 拆歌手", title, seg, durationGate: false, ct).ConfigureAwait(false)) return;
            }
        }

        // 3) 淨歌名（cover 歌手標籤同原作者唔同）：時長把關 ±5 秒。
        //    無歌手時第一步已經係淨歌名+把關，唔重複查。
        if (artist.Length > 0)
        {
            if (await LrclibStepAsync(ctx, "LRCLIB 淨歌名", title, "", durationGate: true, ct).ConfigureAwait(false)) return;
        }

        // 4) 剝括號歌名 ((feat. …)、[48-24]、(EP)、【…】)：有歌手唔使把關，無歌手要。
        string stripped = StripBracketTitle(title);
        if (stripped.Length > 0 && !stripped.Equals(title, StringComparison.OrdinalIgnoreCase))
        {
            if (await LrclibStepAsync(ctx, "LRCLIB 剝括號歌名", stripped, artist, durationGate: artist.Length == 0, ct).ConfigureAwait(false)) return;
        }

        // 5) 清潔後綴歌名（空格/黐住 cover 名、Ver 標記、feat.）：一律時長把關，
        //    同原歌名/括號版一樣就跳過。剝法見 CleanSearchTitle，只喺清楚可分先剝。
        if (cleaned.Length > 0
            && !cleaned.Equals(title, StringComparison.OrdinalIgnoreCase)
            && !cleaned.Equals(stripped, StringComparison.OrdinalIgnoreCase))
        {
            if (await LrclibStepAsync(ctx, "LRCLIB 清潔歌名", cleaned, artist, durationGate: true, ct).ConfigureAwait(false)) return;
        }

        // 5.5) 清潔歌名 + feat. 歌手：同步版好多時以 feat. 歌手做
        //    主歌手登記（本曲「歌名 (feat. 雨衣)」/歌手吉本，同步版
        //    登記「歌名」/歌手雨衣）。之前每一步查詢一係帶主歌手、
        //    一係帶 emoji+feat. 原名，同步候選根本召回唔到，評分
        //    認得都冇用，結果 emoji 版出純文字、無 emoji 版（歌手
        //    啱啱係雨衣）就搵到同步。feat. 名本身係身份證據，拎嚟
        //    查詢召回；時長把關 ±5 秒，候選評分/CanBeatPlain 照舊，
        //    唔放寬入錯詞。feat. 名同主歌手一樣就跳過（查過）。
        if (cleaned.Length > 0)
        {
            var triedArtists = new HashSet<string>(
                ArtistSegments(artist).Select(NormMatchName));
            triedArtists.Add(NormMatchName(artist));
            foreach (string featName in ExtractFeatNames(title))
            {
                if (!triedArtists.Add(NormMatchName(featName))) continue;
                if (await LrclibStepAsync(ctx, "LRCLIB 清潔歌名+feat歌手", cleaned, featName, durationGate: true, ct, gateSeconds: 10).ConfigureAwait(false)) return;
                // 登記寫法可以係「主歌手 feat. X」/「X feat. 主歌手」
                // 或者歌名帶官方 emoji：track_name/artist_name
                // 分欄查召回唔到嗰陣，自由搜尋 q= 再試一次，
                // 評分/證據把關照舊。
                if (await LrclibStepAsync(ctx, "LRCLIB 自由搜尋+feat歌手", cleaned, featName, durationGate: true, ct, gateSeconds: 10, freeQuery: true).ConfigureAwait(false)) return;
            }
        }

        // 5.6) 清潔歌名淨查：上面淨歌名步（第 3 步）用嘅係原名，
        //    帶 emoji/feat. 嗰陣伺服器召回唔穩陣；清潔核心名淨查
        //    先召回得到以乾淨歌名+另一歌手登記嘅同步版。時長把關
        //    ±5 秒，歌手唔啱又冇 feat./專輯證據嘅同步候選照舊
        //    過唔到 CanBeatPlain，唔會蓋過正確純文字。清潔名同
        //    原名一樣（第 3 步查過）就跳過；無歌手第一步已係
        //    淨歌名，cleaned 同 title 一樣嗰陣一樣跳過。
        if (cleaned.Length > 0
            && !cleaned.Equals(title, StringComparison.OrdinalIgnoreCase))
        {
            if (await LrclibStepAsync(ctx, "LRCLIB 清潔歌名淨查", cleaned, "", durationGate: true, ct).ConfigureAwait(false)) return;
        }

        // 6) 「歌名 + 歌名」合併、歌手未知：逐段淨歌名查，時長把關
        //    （成個檔係兩首歌合併時時長對唔上就唔入）。
        if (artist.Length == 0)
        {
            var parts = Regex.Split(title, @"\s+\+\s+")
                .Select(p => p.Trim()).Where(p => p.Length >= 2).ToList();
            if (parts.Count >= 2)
            {
                foreach (string part in parts)
                {
                    if (await LrclibStepAsync(ctx, "LRCLIB 合併歌名逐段", part, "", durationGate: true, ct).ConfigureAwait(false)) return;
                }
            }
        }

        // 7) 羅馬拼音歌名（假名轉拼音，漢字剔走）：時長把關；冇假名跳過。
        string romajiTitle = KanaToRomaji(CleanSearchTitle(title, artist));
        if (romajiTitle.Length > 0 && !romajiTitle.Equals(title, StringComparison.OrdinalIgnoreCase))
        {
            if (await LrclibStepAsync(ctx, "LRCLIB 拼音歌名", romajiTitle, "", durationGate: true, ct).ConfigureAwait(false)) return;
        }

        // 8) 羅馬拼音歌手（第一位歌手假名轉拼音；漢字名唔轉）：配清潔歌名，
        //    唔得再試拼音歌手 + 拼音歌名；兩試都時長把關。
        string romajiArtist = RomajiArtistName(artist);
        if (romajiArtist.Length > 0)
        {
            string cleanTitle = CleanSearchTitle(title, artist);
            var tries = new List<string> { cleanTitle };
            string rTitle = KanaToRomaji(cleanTitle);
            if (rTitle.Length > 0 && !rTitle.Equals(cleanTitle, StringComparison.OrdinalIgnoreCase))
                tries.Add(rTitle);
            foreach (string t in tries)
            {
                if (await LrclibStepAsync(ctx, "LRCLIB 拼音歌手", t, romajiArtist, durationGate: true, ct, decisive: true).ConfigureAwait(false)) return;
            }
        }

        // 9) lrc.cx 後備（要歌名+歌手；純文字延後，同步即用）
        if (await TryLrcCxAsync(ctx, ct).ConfigureAwait(false)) return;

        // 10) lyrics.ovh 純文字（最後來源；結果延後入後備池）
        await TryOvhAsync(ctx, ct).ConfigureAwait(false);

        // 行晒成條鏈：用返延後後備（錯版本同步 > 純文字 > 完整拼音）
        ctx.FinishWithDeferred();
    }

    private static async Task<bool> LrclibStepAsync(
        SearchContext ctx, string step, string trackName, string artistName, bool durationGate, CancellationToken ct,
        double gateSeconds = 5, bool freeQuery = false,
        bool deferOnly = false, bool decisive = false)
    {
        // 429 唔再終止成條鏈：之前一步限流，餘下 LRCLIB 步
        // 全部跳過，舊版靠嚟搵到動態嘅拼音歌手步排喺後面
        // 永遠行唔到，成首歌永久純文字。舊版冇呢個終止，
        // 每步照試，限流過咗後面步就成功。而家非決定性步
        // 限流後跳過（唔轟炸），決定性步（清潔名淨查、拼音
        // 歌手）照試一次，節流隊列同 429 退避照舊把關。
        if (ctx.LrclibRateLimited && !decisive)
        {
            if (!ctx.LrclibRateLimitLogged)
            {
                ctx.LrclibRateLimitLogged = true;
                ctx.Log("LRCLIB 已限流（429 重試後仍失敗），非決定性步驟跳過，決定性後備照試");
            }
            return false;
        }
        if (ctx.LrclibRateLimited && decisive)
            ctx.Log($"{step}：之前已限流，決定性後備照試一次");
        // 同一查詢成功過唔重複發（提早延後查過嘅淨查、拼音步
        // 重複試法等）：請求越少，俾 429 限流嘅機會越細。
        // 標記要成功先記：之前發請求之前就標記，提早決定性
        // 查詢一逾時/失敗，後面同一個查詢俾去重跳過，成條
        // 鏈冇第二次機會，永久純文字。
        string queryKey = (freeQuery ? "q|" : "f|")
            + trackName + "|" + artistName + "|"
            + (durationGate ? gateSeconds.ToString(
                CultureInfo.InvariantCulture) : "nogate");
        if (ctx.IsQueryDone(queryKey))
        {
            ctx.Log($"{step}「{trackName}」：同一查詢已成功查過，跳過");
            return false;
        }
        string url = freeQuery
            ? "https://lrclib.net/api/search?q="
                + Uri.EscapeDataString(trackName + " " + artistName)
            : "https://lrclib.net/api/search?track_name=" + Uri.EscapeDataString(trackName)
                + (artistName.Length > 0 ? "&artist_name=" + Uri.EscapeDataString(artistName) : "");
        List<LrclibResult> results;
        try
        {
            // 每步 10 秒限時：延後後備要行晒成條鏈先顯示，任何一步吊住
            // 後備就永遠唔套用；失敗去下一步。LRCLIB 請求經節流
            // 隊列，429 退避重試同一查詢（見 GetLrclibStringAsync）。
            string json = await GetLrclibStringAsync(url, ct,
                msg => ctx.Log($"{step}：{msg}")).ConfigureAwait(false);
            results = ParseLrclibResults(json);
            ctx.MarkQueryDone(queryKey);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            if (ex is HttpRequestException
                { StatusCode: System.Net.HttpStatusCode.TooManyRequests })
                ctx.LrclibRateLimited = true;
            ctx.Log($"{step}「{trackName}」{(artistName.Length > 0 ? " / " + artistName : "")}：失敗（{DescribeError(ex)}），去下一步");
            return false;
        }
        ctx.Log($"{step}「{trackName}」{(artistName.Length > 0 ? " / " + artistName : "")}{(durationGate ? $"（時長把關±{gateSeconds:0}s）" : "")}：{results.Count} 個候選");
        bool accepted = ApplyBest(ctx, results, durationGate,
            trackName, gateSeconds, deferOnly);
        if (accepted) return true;
        // 延後同步證據夠強又贏到純文字後備：即刻收尾採用，
        // 唔好再行餘下成串查詢先顯示——之前同步候選喺鏈
        // 中段已經入池，都要等行晒先套用，中途取消/逾時/
        // 限流就成份丟棄返純文字。門檻見 HasStrongBeatingSynced，
        // 弱證據後備照舊行晒成條鏈搵更好版本。
        if (ctx.HasStrongBeatingSynced)
        {
            ctx.Log("  → 延後同步證據夠強，即刻採用，唔再行餘下查詢");
            ctx.FinishWithDeferred();
            return ctx.AcceptedText != null;
        }
        return false;
    }

    private static List<LrclibResult> ParseLrclibResults(string json)
    {
        var list = new List<LrclibResult>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            list.Add(new LrclibResult
            {
                TrackName = GetJsonString(el, "trackName"),
                ArtistName = GetJsonString(el, "artistName"),
                AlbumName = GetJsonString(el, "albumName"),
                Duration = el.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number
                    ? d.GetDouble() : 0,
                Instrumental = el.TryGetProperty("instrumental", out var ins)
                    && ins.ValueKind == JsonValueKind.True,
                PlainLyrics = GetJsonString(el, "plainLyrics"),
                SyncedLyrics = GetJsonString(el, "syncedLyrics"),
            });
        }
        return list;
    }

    private static string GetJsonString(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";

    // 揀到最佳候選之後嘅處置：即用 / 延後做後備 / 繼續搵更好版本。
    private static bool ApplyBest(SearchContext ctx, List<LrclibResult> results,
        bool durationGate, string queryTitle, double gateSeconds = 5,
        bool deferOnly = false)
    {
        var best = PickBestLyricResult(ctx, results, durationGate,
            queryTitle, gateSeconds, out bool ambiguous,
            out var bestSynced, out var bestPlain);
        if (ambiguous) ctx.AmbiguousTitle = true;
        if (best == null)
        {
            ctx.Log("  → 沒有候選通過審核");
            return false;
        }
        ctx.Log($"  → 最佳「{best.TrackName}」/「{best.ArtistName}」專輯「{best.AlbumName}」" +
                $"分數 {best.Score.ToString("0", CultureInfo.InvariantCulture)} 歌手配對 {best.ArtistState}" +
                (best.DurationDiff is double dd0 ? $" 時長差 {dd0.ToString("0.0", CultureInfo.InvariantCulture)}s" : "") +
                (best.Coverage is double cov0 ? $" 覆蓋 {cov0.ToString("0%", CultureInfo.InvariantCulture)}" : "") +
                (best.SyncedLyrics.Length > 0 ? " 同步" : " 純文字") +
                (best.FullRomaji ? " 完整拼音" : "") + (best.PoorMatch ? " 配對欠佳" : ""));

        // 同一步嘅第二名都要入後備池：之前淨係處置最佳嗰個，純文字
        // 正確版（歌手/專輯全啱）分數贏咗，同一批入面嘅同步版
        // （另一版本、歌名計埋 emoji/feat. 都差唔多）就俾掉走，
        // 之後每一步都係純文字贏，行晒條鏈都冇同步後備可用，
        // 明明搵到動態都出純文字。而家最佳同步/最佳純文字分開延後，
        // 最後由後備次序同證據門檻決定用邊個。
        // 同步後備贏純文字正確版嘅門檻：歌手啱唔再單獨夠數
        // （同歌手另一首歌嘅同步詞之前就咁贏咗正確純文字，
        // 仲寫入快取永久毒化）。一律要歌名比 >=0.85（真長度
        // 比，見 TitleMatchState）、時長已知且差 <=18 秒
        // （歌手明確唔啱收緊到 <=5 秒）、覆蓋已知時 >=70%，
        // 再加下面其中一種身份證據。
        bool CanBeatPlain(LrclibResult s)
        {
            if (s.TitleRatio < 0.85) return false;
            if (s.DurationDiff is not double dd) return false;
            if (dd > (s.ArtistState == "mismatch" ? 5 : 18)) return false;
            // feat. 名＝候選歌手＋核心歌名全等，身份證據已經好
            // 強：覆蓋門檻降到 50%（尾奏長、最後一句早唱完
            // 唔代表唔係同一首），時長容忍放寬到 10 秒（登記
            // 時長同檔案時長可以差幾秒）。
            bool strongFeat = s.FeatEvidence
                && s.TitleRatio >= 0.999;
            if (s.Coverage is double cov
                && cov < (strongFeat && dd <= 5 ? 0.5 : 0.7))
                return false;
            return s.ArtistState == "match"
               // feat./專輯證據 + 時長接近：同曲跨版本，贏純文字。
               || (dd <= (strongFeat ? 10 : 5)
                   && (s.FeatEvidence || s.AlbumState is "match" or "partial"))
               // 跨文字系統登記：歌手名一邊原文一邊拼音、feat.
               // 名一邊原文一邊拼音嗰陣，歌手狀態只係 unknown、
               // feat. 證據對唔上，但兩邊歌名都有 feat. 段、或者
               // 歌手假名拼音段對得上候選歌手其中一個詞，已經係
               // 同一首歌嘅身份證據；再加核心名全等、時長差
               // ≤5 秒、覆蓋 ≥85%，贏純文字。(Live)/(Remix) 等
               // 版本標記唔剝，核心名唔全等過唔到呢關。
               || (s.TitleRatio >= 0.999 && dd <= 5
                   && s.Coverage is >= 0.85
                   && (s.FeatBothSides || s.RomajiArtistEvidence))
               // 九成似就係同一首：冇 emoji 名搵到嘅同步版，
               // 歌名九成似、時長差 ≤5 秒、覆蓋 ≥85%，就用
               // 動態，唔再因為歌手寫法唔同（原文/拼音/feat.
               // 互換）卡住出純文字。
               || (s.TitleRatio >= 0.90 && dd <= 5
                   && s.Coverage is >= 0.85)
               || (s.ArtistState == "partial" && s.TitleRatio >= 0.999
                   && dd <= 5)
               || (s.ArtistState == "unknown" && s.TitleRatio >= 0.999
                   && dd <= 2);
        }
        void DeferSyncedCandidate(LrclibResult? s)
        {
            if (s == null || s.SyncedLyrics.Length == 0) return;
            bool canBeat = CanBeatPlain(s);
            // 配對欠佳延後 / CanBeatPlain 唔過嘅延後同步：顯示
            // 做最後後備可以，唔寫快取當已驗證。
            ctx.DeferSynced(s.SyncedLyrics, "LRCLIB 在線歌詞",
                s.DurationDiff, s.Score, canBeat,
                cacheable: canBeat && !s.PoorMatch,
                titleRatio: s.TitleRatio, coverage: s.Coverage);
        }
        // 同一批入面唔止最佳同步一個入池：最佳嗰個可能時長差
        // 啱啱過門檻贏唔到純文字，另一個同分/低分少少嘅同步
        // 候選反而證據齊，之前淨延後最佳嗰個就俾佢遮住。
        // 凡係過到 CanBeatPlain 嘅同步候選全部延後，後備池
        // 自己按證據/分數揀最好嗰份。
        void DeferBeatingSyncedCandidates()
        {
            foreach (var x in results)
                if (x.Scored && x.SyncedLyrics.Length > 0
                    && !x.FullRomaji && CanBeatPlain(x))
                    DeferSyncedCandidate(x);
        }
        void DeferPlainCandidate(LrclibResult? p)
        {
            if (p == null || p.PlainLyrics.Length == 0) return;
            ctx.DeferPlain(p.PlainLyrics, "LRCLIB 在線歌詞", p.Score,
                cacheable: !p.PoorMatch);
        }
        void LogRunnerUp()
        {
            if (bestSynced != null && bestSynced != best)
                ctx.Log($"  → 同步第二名「{bestSynced.TrackName}」/「{bestSynced.ArtistName}」" +
                        $"分數 {bestSynced.Score.ToString("0", CultureInfo.InvariantCulture)}" +
                        $" 歌名比 {bestSynced.TitleRatio.ToString("0.00", CultureInfo.InvariantCulture)}" +
                        $" 歌手 {bestSynced.ArtistState} feat證據 {bestSynced.FeatEvidence}" +
                        (bestSynced.DurationDiff is double sdd
                            ? $" 時長差 {sdd.ToString("0.0", CultureInfo.InvariantCulture)}s" : " 時長未知") +
                        (bestSynced.Coverage is double scov
                            ? $" 覆蓋 {scov.ToString("0%", CultureInfo.InvariantCulture)}" : "") +
                        $" 贏純文字 {CanBeatPlain(bestSynced)} 一併延後做後備");
        }

        // 歌手明確唔啱但未到歧義拒絕程度（例如翻唱搵原版）：先延後行晒條鏈，
        // 搵到歌手對得上嘅先用，冇先用返呢個後備。
        if (best.PoorMatch && !best.FullRomaji)
        {
            if (best.SyncedLyrics.Length > 0)
            {
                DeferSyncedCandidate(best);
                DeferBeatingSyncedCandidates();
                DeferPlainCandidate(bestPlain);
            }
            else
            {
                DeferPlainCandidate(best);
                DeferSyncedCandidate(bestSynced);
                DeferBeatingSyncedCandidates();
                LogRunnerUp();
            }
            ctx.Log("  → 配對欠佳，延後作為後備，繼續尋找");
            return false;
        }
        if (best.SyncedLyrics.Length > 0)
        {
            if (best.FullRomaji)
            {
                ctx.DeferRomaji(best.SyncedLyrics, "LRCLIB 在線歌詞", best.Score,
                    cacheable: !best.PoorMatch);
                DeferSyncedCandidate(bestSynced);
                DeferBeatingSyncedCandidates();
                DeferPlainCandidate(bestPlain);
                LogRunnerUp();
                ctx.Log("  → 完整拼音版，延後作為最後後備，繼續尋找原文版");
                return false;
            }
            bool badVersion = (best.DurationDiff is double dd && dd > 18)
                || (best.Coverage is double cov && cov < 0.7);
            if (deferOnly && !badVersion)
            {
                // 提早召回步：候選入後備池就夠，唔即刻採用，
                // 後面歌手啱嘅版本仍然有機會贏；證據夠強嗰陣
                // LrclibStepAsync 會即刻收尾，唔使等行晒條鏈。
                DeferSyncedCandidate(best);
                DeferBeatingSyncedCandidates();
                DeferPlainCandidate(bestPlain);
                LogRunnerUp();
                ctx.Log("  → 同步版入後備池（提早召回，延後決定），繼續尋找");
                return false;
            }
            if (badVersion)
            {
                DeferSyncedCandidate(best);
                DeferBeatingSyncedCandidates();
                DeferPlainCandidate(bestPlain ?? best);
                ctx.Log("  → 同步版版本可疑（時長差>18s 或覆蓋<70%），延後作為後備，繼續尋找");
                return false;
            }
            return ctx.Accept(best.SyncedLyrics, "LRCLIB 在線歌詞");
        }
        // 純文字唔即停：延後，行晒條鏈搵同步版；同批同步第二名
        // 一併延後，唔好俾純文字正確版遮住佢。
        DeferPlainCandidate(best);
        DeferSyncedCandidate(bestSynced);
        DeferBeatingSyncedCandidates();
        LogRunnerUp();
        ctx.Log("  → 純文字，延後作為後備，繼續尋找同步版");
        return false;
    }

    // ---------- lrc.cx / lyrics.ovh ----------

    private static async Task<bool> TryLrcCxAsync(SearchContext ctx, CancellationToken ct)
    {
        // 主歌手查唔到同步版，先試 feat. 歌手登記嗰版（同
        // LRCLIB 5.5 步同一道理）；純文字延後唔截斷，繼續試
        // 下一個歌手搵同步。
        var artists = new List<string> { CleanSearchArtist(ctx.Artist) };
        foreach (string featName in ExtractFeatNames(ctx.Title))
        {
            string clean = CleanSearchArtist(featName);
            if (clean.Length > 0 && !artists.Contains(clean))
                artists.Add(clean);
        }
        foreach (string qArtist in artists)
            if (await TryLrcCxArtistAsync(ctx, qArtist, ct)
                    .ConfigureAwait(false))
                return true;
        return false;
    }

    private static async Task<bool> TryLrcCxArtistAsync(
        SearchContext ctx, string qArtist, CancellationToken ct)
    {
        // 一定要有歌名 + 歌手先查（未知歌手已當無歌手，跳過）；查詢清潔化：
        // 歌名剝括號/feat./後綴、歌手只取第一個、唔傳 album（會令模糊配對更亂）。
        string qTitle = CleanSearchTitle(ctx.Title, ctx.Artist);
        if (ctx.Title.Length == 0 || qArtist.Length == 0)
        {
            ctx.Log("lrc.cx：無歌手，跳過");
            return false;
        }
        string url = "https://api.lrc.cx/lyrics?title=" + Uri.EscapeDataString(qTitle)
            + "&artist=" + Uri.EscapeDataString(qArtist);
        string text;
        try
        {
            text = await GetStringAsync(url, TimeSpan.FromSeconds(8), acceptJson: false, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            ctx.Log($"lrc.cx「{qTitle}」/「{qArtist}」：失敗（{DescribeError(ex)}），去 lyrics.ovh");
            return false;
        }
        // 純文字結果開頭 [!text] 係來源標記，唔係歌詞。
        text = Regex.Replace(text, @"^\s*\[!text\]\s*\r?\n?", "", RegexOptions.IgnoreCase);
        if (!LrcCxAcceptable(ctx, text, qTitle, qArtist,
                out bool hasMatchingTag))
        {
            ctx.Log($"lrc.cx「{qTitle}」/「{qArtist}」：結果未通過審核（長度／標籤／語言／覆蓋），改用 lyrics.ovh");
            return false;
        }
        bool synced = ParseLrcTimes(text).Count >= 2;
        if (synced && IsFullRomajiLyrics(ctx, text))
        {
            ctx.DeferRomaji(text, "lrc.cx 在線歌詞", 10,
                cacheable: hasMatchingTag);
            ctx.Log("lrc.cx：完整拼音版，延後作為最後後備，改用 lyrics.ovh");
            return false;
        }
        if (synced)
        {
            ctx.Log("lrc.cx：同步歌詞過把關");
            // 無 [ti:]/[ar:] 標籤對得上：身份淨靠查詢+覆蓋/
            // 語言，照顯示唔寫快取。
            return ctx.Accept(text, "lrc.cx 在線歌詞",
                cacheable: hasMatchingTag);
        }
        // 純文字延後：繼續行完條鏈，最後冇同步版先用返。
        ctx.DeferPlain(text, "lrc.cx 在線歌詞", 10,
            cacheable: hasMatchingTag);
        ctx.Log("lrc.cx：純文字，延後做後備，去 lyrics.ovh");
        return false;
    }

    private static async Task TryOvhAsync(SearchContext ctx, CancellationToken ct)
    {
        string qArtist = CleanSearchArtist(ctx.Artist);
        string qTitle = CleanSearchTitle(ctx.Title, ctx.Artist);
        if (ctx.Title.Length == 0 || qArtist.Length == 0)
        {
            ctx.Log("lyrics.ovh：無歌手，跳過");
            return;
        }
        string url = "https://api.lyrics.ovh/v1/" + Uri.EscapeDataString(qArtist)
            + "/" + Uri.EscapeDataString(qTitle);
        try
        {
            string json = await GetStringAsync(url, TimeSpan.FromSeconds(8), acceptJson: true, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            string lyrics = doc.RootElement.ValueKind == JsonValueKind.Object
                ? GetJsonString(doc.RootElement, "lyrics") : "";
            if (lyrics.Length > 0 && !LyricLanguageMismatch(ctx, lyrics))
            {
                // lyrics.ovh 冇時長/標籤證據，淨語言把關：
                // 照顯示做最後後備，唔寫快取。
                ctx.DeferPlain(lyrics, "lyrics.ovh 在線歌詞（純文字）", 0,
                    cacheable: false);
                ctx.Log($"lyrics.ovh「{qTitle}」/「{qArtist}」：純文字入後備池");
            }
            else
            {
                ctx.Log($"lyrics.ovh「{qTitle}」/「{qArtist}」：沒有結果或語言不符");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            ctx.Log($"lyrics.ovh「{qTitle}」/「{qArtist}」：失敗（{DescribeError(ex)}）");
        }
    }

    private static async Task<string> GetStringAsync(string url, TimeSpan timeout, bool acceptJson, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (acceptJson) req.Headers.Accept.ParseAdd("application/json");
        using var resp = await Http.SendAsync(req, linked.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
    }

    // LRCLIB 專用：全域節流（請求間隔最少 600ms，目前歌同
    // 預載搜尋唔會同一刻一齊衝）＋429 退避重試同一查詢。
    // 之前冇節流冇重試：完整名、冇 emoji 名、清潔名三個查詢
    // 連續即刻發，第三個（召回同步版嗰個）俾 429 就成條鏈
    // 之後每步都係 429，最後出純文字，評分再啱都冇用。
    private static async Task<string> GetLrclibStringAsync(
        string url, CancellationToken ct, Action<string> log)
    {
        await LrclibGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                TimeSpan sinceLast = DateTimeOffset.UtcNow
                    - _lastLrclibRequest;
                if (sinceLast < TimeSpan.FromMilliseconds(600))
                    await Task.Delay(
                        TimeSpan.FromMilliseconds(600) - sinceLast, ct)
                        .ConfigureAwait(false);
                _lastLrclibRequest = DateTimeOffset.UtcNow;
                using var linked = CancellationTokenSource
                    .CreateLinkedTokenSource(ct);
                linked.CancelAfter(TimeSpan.FromSeconds(10));
                using var req = new HttpRequestMessage(
                    HttpMethod.Get, url);
                req.Headers.Accept.ParseAdd("application/json");
                using var resp = await Http.SendAsync(req, linked.Token)
                    .ConfigureAwait(false);
                if (resp.StatusCode
                    == System.Net.HttpStatusCode.TooManyRequests
                    && attempt < 2)
                {
                    TimeSpan wait = resp.Headers.RetryAfter?.Delta
                        ?? (resp.Headers.RetryAfter?.Date is { } date
                            ? date - DateTimeOffset.UtcNow
                            : TimeSpan.FromSeconds(attempt == 0 ? 2 : 5));
                    if (wait < TimeSpan.FromSeconds(1))
                        wait = TimeSpan.FromSeconds(1);
                    if (wait > TimeSpan.FromSeconds(15))
                        wait = TimeSpan.FromSeconds(15);
                    log($"HTTP 429 限流，等 {wait.TotalSeconds:0} 秒重試同一查詢（第 {attempt + 1} 次）");
                    await Task.Delay(wait, ct).ConfigureAwait(false);
                    continue;
                }
                resp.EnsureSuccessStatusCode();
                return await resp.Content
                    .ReadAsStringAsync(linked.Token)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            LrclibGate.Release();
        }
    }

    private static string DescribeError(Exception ex) => ex switch
    {
        OperationCanceledException => "逾時",
        HttpRequestException h when h.StatusCode is { } code => $"HTTP {(int)code}",
        HttpRequestException => "網絡錯誤",
        JsonException => "回應格式錯誤",
        _ => ex.GetType().Name,
    };

    // ---------- 搜尋狀態 / 延後後備 ----------

    private sealed class SearchContext
    {
        public SearchContext(Track track)
        {
            Track = track;
            Title = (track.Title ?? "").Trim();
            string artist = (track.Artist ?? "").Trim();
            // 未知歌手 = 無歌手（之後淨歌名步一律時長把關，lrc.cx/ovh 跳過）
            if (Regex.IsMatch(artist, @"^(未知歌手|未知藝人|unknown( artist)?|various artists?)$", RegexOptions.IgnoreCase))
                artist = "";
            Artist = artist;
            Duration = track.DurationSecs > 0 ? track.DurationSecs : 0;
            // 對齊舊版：舊版時長嚟自 DB 一定有；原生快照/新加歌
            // DurationSecs 可能係 0，時長把關步會全部拒絕、淨歌名
            // 後備永遠唔用。CUE 用邊界差，整檔即場讀 TagLib 補返。
            if (Duration <= 0
                && track.CueStartSecs is double cs
                && track.CueEndSecs is double ce && ce > cs)
                Duration = ce - cs;
            if (Duration <= 0 && track.CueStartSecs == null)
            {
                try
                {
                    using var f = TagLib.File.Create(track.RealPath);
                    double d = f.Properties?.Duration.TotalSeconds ?? 0;
                    if (d > 0) Duration = d;
                }
                catch { /* 讀唔到照舊未知，唔阻搜尋 */ }
            }
        }

        public Track Track { get; }
        public string Title { get; }
        public string Artist { get; }
        public double Duration { get; }
        public bool AmbiguousTitle { get; set; }
        // LRCLIB 429 重試後仍失敗：餘下 LRCLIB 步跳過，
        // 唔好繼續發請求令限流更耐（lrc.cx/ovh 另一主機照行）。
        public bool LrclibRateLimited { get; set; }
        public bool LrclibRateLimitLogged { get; set; }
        public string? AcceptedText { get; private set; }
        public string AcceptedSource { get; private set; } = "";
        public bool AcceptedCacheable { get; private set; }

        // 延後後備按質素（候選分數）升級，唔係先到先得：早期步
        // 嘅配對欠佳/錯版本後備，唔好擋住之後步搵到嘅精確版。
        private (string Text, string Source, double? Dd, double Quality, bool CanBeatPlain, bool Cacheable, double TitleRatio, double? Coverage)? _deferredSynced;
        private readonly HashSet<string> _triedQueries = new();

        // 同一查詢成功過只發一次；失敗唔標記，後面同查詢
        // 仲有機會再試（見 LrclibStepAsync）。
        public bool IsQueryDone(string key) => _triedQueries.Contains(key);
        public void MarkQueryDone(string key) => _triedQueries.Add(key);

        // 延後同步已經夠證據贏純文字後備（核心名全等、時長差
        // ≤5 秒、覆蓋 ≥85%）：唔使再行餘下查詢先顯示，免中途
        // 取消/逾時/限流成份結果丟棄。冇純文字後備嗰陣唔提早
        // 收尾，照舊行晒搵歌手啱嘅版本。
        public bool HasStrongBeatingSynced =>
            _deferredPlain != null
            && _deferredSynced is { CanBeatPlain: true } s
            && s.TitleRatio >= 0.90
            && s.Dd is <= 5
            && s.Coverage is >= 0.85;
        private (string Text, string Source, double Quality, bool Cacheable)? _deferredPlain;
        private (string Text, string Source, double Quality, bool Cacheable)? _deferredRomaji;
        private readonly List<string> _log = new();

        public void Log(string line) => _log.Add(line);
        public string DiagnosticsText() => string.Join("\n", _log);

        // 套用前最後把關（舊版 applyOnlineLyrics）：成首拼音/成首英文入錯
        // CJK 歌、外文錯配，一律唔用，去下一個來源/後備。
        public bool Accept(string text, string source, bool cacheable = true)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (IsRomajiLyrics(this, text))
            {
                Log($"  → 「{source}」結果為完整拼音／英文錯配或外文錯配，已拒絕");
                return false;
            }
            AcceptedText = text;
            AcceptedSource = source;
            AcceptedCacheable = cacheable;
            Log($"採用：{source}");
            return true;
        }

        public void DeferPlain(string text, string source, double quality = 0,
            bool cacheable = true)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            // 純文字完整拼音版同同步拼音版一樣排最後。
            if (IsFullRomajiLyrics(this, text))
            { DeferRomaji(text, source, quality, cacheable); return; }
            if (_deferredPlain == null || quality > _deferredPlain.Value.Quality)
                _deferredPlain = (text, source, quality, cacheable);
        }

        // canBeatPlain：歌手唔啱嘅同步後備要有證據（核心名 100% +
        // 時長差 ≤5 秒 + feat./專輯對得上，見 ApplyBest）先可以贏
        // 自己歌手嘅純文字後備；冇證據就純文字正確版優先，免同名
        // 唔同歌嘅同步詞蓋過啱嗰份。升級比較先睇證據、再睇分數。
        public void DeferSynced(string text, string source, double? dd,
            double quality = 0, bool canBeatPlain = true,
            bool cacheable = true, double titleRatio = 0,
            double? coverage = null)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (_deferredSynced == null
                || (canBeatPlain && !_deferredSynced.Value.CanBeatPlain)
                || (canBeatPlain == _deferredSynced.Value.CanBeatPlain
                    && (quality > _deferredSynced.Value.Quality
                        || (quality == _deferredSynced.Value.Quality
                            && dd != null
                            && (_deferredSynced.Value.Dd == null
                                || dd < _deferredSynced.Value.Dd)))))
                _deferredSynced = (text, source, dd, quality, canBeatPlain,
                    cacheable, titleRatio, coverage);
        }

        public void DeferRomaji(string text, string source, double quality = 0,
            bool cacheable = true)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (_deferredRomaji == null || quality > _deferredRomaji.Value.Quality)
                _deferredRomaji = (text, source, quality, cacheable);
        }

        public void FinishWithDeferred()
        {
            // 有證據嘅同步後備照舊贏純文字；冇證據（歌手唔啱又冇
            // feat./專輯/時長支持）就純文字正確版行先，同步做之後。
            if (_deferredSynced is { CanBeatPlain: true } s0
                && Accept(s0.Text, s0.Source, s0.Cacheable)) return;
            if (_deferredPlain is { } p
                && Accept(p.Text, p.Source, p.Cacheable)) return;
            if (_deferredSynced is { } s
                && Accept(s.Text, s.Source, s.Cacheable)) return;
            if (_deferredRomaji is { } r
                && Accept(r.Text, r.Source, r.Cacheable)) return;
            Log("找不到歌詞（全部來源均沒有結果或未通過審核）");
        }
    }

    private sealed class LrclibResult
    {
        public string TrackName = "";
        public string ArtistName = "";
        public string AlbumName = "";
        public double Duration;
        public bool Instrumental;
        public string PlainLyrics = "";
        public string SyncedLyrics = "";
        // pickBest 評分結果
        public double? DurationDiff;
        public double? Coverage;
        public double Score;
        public bool FullRomaji;
        public bool PoorMatch;
        public string ArtistState = "unknown";
        public double TitleRatio;
        public bool FeatEvidence;
        // 兩邊歌名都有 feat. 段（名可以係唔同文字系統寫法）
        public bool FeatBothSides;
        // 歌手假名拼音段對得上候選歌手其中一個詞（跨文字系統）
        public bool RomajiArtistEvidence;
        public bool Scored;
        public string AlbumState = "unknown";
    }

    // ---------- 候選揀選（歌手/專輯/歌名/時長/語言一齊評分，唔淨靠歌名） ----------

    private static LrclibResult? PickBestLyricResult(
        SearchContext ctx, List<LrclibResult> results, bool durationGate,
        string queryTitle, double gateSeconds, out bool ambiguousTitle,
        out LrclibResult? bestSynced, out LrclibResult? bestPlain)
    {
        string title = ctx.Title, artist = ctx.Artist;
        double duration = ctx.Duration;
        // 原曲語言（歌名+歌手文字）：CJK 係強訊號，拉丁標籤弱（可能係拼音歌名）。
        string want = DetectScriptLang(title + " " + artist);
        bool strong = want is "ja" or "zh" or "ko";
        // 同一步同時有原文版同完整拼音版：原文版一定要贏（唔理標籤係咪全拉丁）；
        // 冇拼音候選就唔加呢個加分，英文歌唔會俾日文翻譯版搶走。
        bool hasFullRomaji = results.Any(x => !x.Instrumental
            && (x.SyncedLyrics.Length > 0 || x.PlainLyrics.Length > 0)
            && IsFullRomajiLyrics(ctx, x.SyncedLyrics.Length > 0 ? x.SyncedLyrics : x.PlainLyrics));

        // 同名歧義：時長接近嘅同名候選有 ≥3 個唔同歌手、又冇一個歌手對得上，
        // 歌名+時長分唔到邊首係本曲，歌手明確唔啱嘅候選直接拒絕，唔好估。
        var distinctArtists = new HashSet<string>();
        bool hasArtistMatch = false;
        foreach (var x in results)
        {
            if (x.Instrumental || (x.SyncedLyrics.Length == 0 && x.PlainLyrics.Length == 0)) continue;
            // 查詢歌名（拼音/清潔/剝括號版）都要入配對：候選名對上
            // 查詢版但對唔上原歌名嗰陣，舊版一律 mismatch 拒絕，
            // 拼音步等於白查。
            if (TitleMatchState(ctx, queryTitle, x.TrackName, out _) == "mismatch") continue;
            if (durationGate && duration > 0 && x.Duration > 0 && Math.Abs(x.Duration - duration) > gateSeconds) continue;
            string an = NormMatchName(x.ArtistName);
            if (an.Length > 0) distinctArtists.Add(an);
            string st = EffectiveArtistState(ctx, x, out _);
            if (st is "match" or "partial") hasArtistMatch = true;
        }
        ambiguousTitle = distinctArtists.Count >= 3 && !hasArtistMatch;

        LrclibResult? best = null;
        bestSynced = null;
        bestPlain = null;
        double bestScore = double.NegativeInfinity;
        double bestSyncedScore = double.NegativeInfinity;
        double bestPlainScore = double.NegativeInfinity;
        foreach (var x in results)
        {
            if (x.Instrumental || (x.SyncedLyrics.Length == 0 && x.PlainLyrics.Length == 0)) continue;
            // 後備步時長把關：差超過約 5 秒一律唔接受；本曲時長未知就全部唔接受。
            if (durationGate && (duration <= 0 || x.Duration <= 0 || Math.Abs(x.Duration - duration) > gateSeconds)) continue;
            string text = x.SyncedLyrics.Length > 0 ? x.SyncedLyrics : x.PlainLyrics;
            if (IsRomajiLyrics(ctx, text)) continue; // 完整拼音/英文錯配/外文錯配，睇下一個
            bool fullRomaji = IsFullRomajiLyrics(ctx, text);

            string artistState = EffectiveArtistState(ctx, x, out bool featEvidence);
            string albumState = AlbumMatchState(ctx.Track.Album, x.AlbumName);
            string titleState = TitleMatchState(ctx, queryTitle, x.TrackName, out double titleRatio);
            double? ddEarly = duration > 0 && x.Duration > 0 ? Math.Abs(x.Duration - duration) : null;
            if (titleState == "mismatch" && artistState != "match") continue;
            if (artistState == "mismatch")
            {
                // 同名歧義一律拒歌手唔啱，唯獨同步候選歌名九成似
                // +時長差 ≤5 秒先入池（覆蓋門檻喺 CanBeatPlain
                // 再把關）：同步版以另一歌手名登記嗰陣，歧義拒絕
                // 會將唯一一份動態詞殺走，永久出純文字。
                if (ambiguousTitle
                    && !(x.SyncedLyrics.Length > 0
                         && titleRatio >= 0.90 && ddEarly is <= 5))
                    continue;
                if (ddEarly is > 5) continue;
            }
            // 百分比跟長度收緊：75–85% 只做延後後備，要歌手+專輯+
            // 時長三樣齊先入池，唔齊直接拒；85–92% 要歌手啱加
            // （專輯啱或時長差 ≤2 秒），唔齊就延後唔即用。
            if (titleRatio >= 0.75 && titleRatio < 0.85
                && !(artistState == "match" && albumState == "match" && ddEarly is <= 5))
                continue;
            bool poorMatch = artistState == "mismatch"
                || titleState == "mismatch"
                || (titleState == "partial" && artistState != "match" && albumState != "match")
                || (titleRatio >= 0.85 && titleRatio < 0.92
                    && !(artistState == "match"
                         && (albumState == "match" || ddEarly is <= 2)));

            double score = x.SyncedLyrics.Length > 0 ? 30 : 0;
            score += artistState switch { "match" => 55, "partial" => 30, "mismatch" => -55, _ => 0 };
            score += albumState switch { "match" => 25, "partial" => 12, "mismatch" => -12, _ => 0 };
            score += titleState switch { "match" => 20, "partial" => 8, _ => -40 };
            // emoji 當簽名唔當門檻：核心名相同嗰陣，emoji 序列相同
            // 加少少分、兩邊都有但唔同扣少少分、一邊冇就中性（資料庫
            // 好多時唔登記 emoji，硬性要求相同會搵唔返）。只做同分
            // 候選 tie-break，唔凌駕歌手/專輯分。
            if (titleState == "match")
            {
                string wantEmoji = EmojiSignature(ctx.Title);
                string gotEmoji = EmojiSignature(x.TrackName);
                if (wantEmoji.Length > 0 && gotEmoji.Length > 0)
                    score += wantEmoji == gotEmoji ? 6 : -6;
            }
            if (fullRomaji) score -= 80;
            else if (hasFullRomaji && Regex.IsMatch(text[..Math.Min(1500, text.Length)], @"[぀-ヿ一-鿿가-힣]"))
                score += 60;
            string ll = DetectScriptLang(text[..Math.Min(1500, text.Length)]);
            if (ll.Length > 0)
            {
                if (strong)
                {
                    if (ll == want) score += 60;
                    else if (want == "ja" && ll == "zh") score += 8; // 漢字多、假名少嘅日文
                    else score -= 40;
                }
                else if (ll == "en") score += 8;
            }
            // 版本把關：時長差扣分要夠重，唔俾同步/語言分蓋過錯版本。
            double? dd = ddEarly;
            if (dd is double d)
                score += d <= 2 ? 12 : d <= 5 ? 5 : d <= 10 ? -10 : d <= 20 ? -30 : -50;
            // 完整度：同步詞最後一句覆蓋率；覆蓋太短/遠超本曲時長都扣分。
            double? coverage = null;
            if (x.SyncedLyrics.Length > 0 && duration > 0)
            {
                var times = ParseLrcTimes(x.SyncedLyrics);
                if (times.Count > 0)
                {
                    double lastTs = times[^1];
                    coverage = lastTs / duration;
                    if (lastTs > duration + 20) score -= 20;
                    else if (coverage >= 0.85) score += 10;
                    else if (coverage >= 0.7) score += 0;
                    else if (coverage >= 0.5) score -= 20;
                    else score -= 35;
                }
            }
            // 評分結果寫返落每個候選，第二名入後備池嗰陣先有
            // 證據欄位（歌手狀態/feat./時長差）可用。
            x.DurationDiff = dd;
            x.Coverage = coverage;
            x.Score = score;
            x.FullRomaji = fullRomaji;
            x.PoorMatch = poorMatch;
            x.ArtistState = artistState;
            x.TitleRatio = titleRatio;
            x.FeatEvidence = featEvidence;
            x.FeatBothSides = ExtractFeatNames(ctx.Title).Count > 0
                && ExtractFeatNames(x.TrackName).Count > 0;
            x.RomajiArtistEvidence =
                HasRomajiArtistEvidence(ctx, x.ArtistName);
            x.Scored = true;
            x.AlbumState = albumState;
            if (score > bestScore)
            {
                bestScore = score;
                best = x;
            }
            // 最佳同步（完整拼音版唔入，嗰個有自己嘅最後後備池）
            // 同最佳純文字分開記，ApplyBest 一併延後，唔俾最佳
            // 嗰個遮住另一種。
            // 同分嗰陣時長差細嗰個贏：時長分係分段計，差 0.6 秒
            // 同差 2 秒同分，先到嗰個唔應該遮住時長啱啲嗰份，
            // 唔係證據門檻（時長差上限）會俾先到嗰個累死。
            if (x.SyncedLyrics.Length > 0 && !fullRomaji
                && (score > bestSyncedScore
                    || (score == bestSyncedScore && dd != null
                        && (bestSynced?.DurationDiff == null
                            || dd < bestSynced.DurationDiff))))
            {
                bestSyncedScore = score;
                bestSynced = x;
            }
            if (x.PlainLyrics.Length > 0
                && (score > bestPlainScore
                    || (score == bestPlainScore && dd != null
                        && (bestPlain?.DurationDiff == null
                            || dd < bestPlain.DurationDiff))))
            {
                bestPlainScore = score;
                bestPlain = x;
            }
        }
        return best;
    }

    // 正規化：去變音符號（Sān-Z → sanz）、大小楷、空格標點，
    // Nanawoakari 同 Nanawo Akari 當同一個名；feat. 後面拆開逐個歌手比。
    // 文字系統唔同（拉丁標籤 vs 假名候選、黒皇帝 vs Kurokotei）分唔到係咪
    // 同一人，當 unknown 唔當 mismatch，唔誤殺原文版同翻唱原版；
    // 同為拉丁/同為 CJK 而完全冇重疊先算明確唔啱。
    private static string NormMatchName(string? x)
    {
        string t = (x ?? "").Normalize(NormalizationForm.FormD);
        t = Regex.Replace(t, "[\u0300-\u036f]", "");
        t = t.ToLowerInvariant().Replace("&", "and");
        return Regex.Replace(t, @"[^a-z0-9぀-ヿ㐀-鿿가-힣]+", "");
    }

    private static List<string> MatchNameParts(string? x)
        => Regex.Split(x ?? "", @"[,、/／・&＆]|\bfeat\.?\b|\bft\.?\b|\bfeaturing\b", RegexOptions.IgnoreCase)
            .Select(NormMatchName).Where(v => v.Length >= 2).ToList();

    private static string NameScriptFamily(string? x)
    {
        string t = x ?? "";
        if (Regex.IsMatch(t, @"[぀-ヿ㐀-鿿가-힣]")) return "cjk";
        if (Regex.IsMatch(t, @"[a-zA-ZÀ-ɏ]")) return "latin";
        return "";
    }

    private static double EditDistanceRatio(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        int m = a.Length, n = b.Length;
        if (Math.Abs(m - n) > Math.Max(m, n) * 0.4) return 0;
        var prev = new int[n + 1];
        var cur = new int[n + 1];
        for (int j = 0; j <= n; j++) prev[j] = j;
        for (int i = 1; i <= m; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= n; j++)
            {
                cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1),
                    prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            }
            (prev, cur) = (cur, prev);
        }
        return 1.0 - (double)prev[n] / Math.Max(m, n);
    }

    // 回傳 match / partial / mismatch / unknown
    private static string NameMatchState(string? want, string? got)
    {
        var wp = MatchNameParts(want);
        var gp = MatchNameParts(got);
        if (wp.Count == 0 || gp.Count == 0) return "unknown";
        double best = 0;
        foreach (string w in wp)
        foreach (string g in gp)
        {
            if (w == g) best = Math.Max(best, 1);
            else if (w.Length >= 3 && g.Length >= 3 && (w.Contains(g) || g.Contains(w)))
                best = Math.Max(best, 0.85);
            else best = Math.Max(best, EditDistanceRatio(w, g));
        }
        if (best >= 0.92) return "match";
        if (best >= 0.78) return "partial";
        string wf = NameScriptFamily(want), gf = NameScriptFamily(got);
        if (wf.Length > 0 && gf.Length > 0 && wf != gf) return "unknown";
        return "mismatch";
    }

    private static string AlbumMatchState(string? want, string? got)
    {
        static string StripSuffix(string? v) => NormMatchName(
            Regex.Replace(v ?? "", @"[\s\-–—(（\[]*(single|ep|album|deluxe|remaster(ed)?)[)）\]]*$",
                "", RegexOptions.IgnoreCase));
        string w = StripSuffix(want), g = StripSuffix(got);
        if (w.Length == 0 || g.Length == 0) return "unknown";
        if (w == g) return "match";
        if (w.Length >= 3 && g.Length >= 3 && (w.Contains(g) || g.Contains(w))) return "partial";
        if (EditDistanceRatio(w, g) >= 0.85) return "partial";
        string wf = NameScriptFamily(want), gf = NameScriptFamily(got);
        if (wf.Length > 0 && gf.Length > 0 && wf != gf) return "unknown";
        return "mismatch";
    }

    // 歌名入面嘅 feat. 當歌手證據：候選歌手同本曲歌手對唔上嗰陣，
    // 候選歌名 (feat. X) 對得上本曲歌手、或者本曲歌名 feat. 對得上
    // 候選歌手、或者兩邊 feat. 對得上，都算 partial（唔算 match，
    // 唔凌駕真歌手配對），跨版本同步詞有證據支持，唔使靠歌手唔啱
    // 都照用。featEvidence 俾後備證據門檻用。
    private static string EffectiveArtistState(
        SearchContext ctx, LrclibResult x, out bool featEvidence)
    {
        string state = NameMatchState(ctx.Artist, x.ArtistName);
        featEvidence = false;
        var ctxFeat = ExtractFeatNames(ctx.Title);
        var gotFeat = ExtractFeatNames(x.TrackName);
        foreach (string f in gotFeat)
            if (NameMatchState(f, ctx.Artist) is "match" or "partial")
                featEvidence = true;
        foreach (string f in ctxFeat)
            if (NameMatchState(f, x.ArtistName) is "match" or "partial")
                featEvidence = true;
        foreach (string a in ctxFeat)
        foreach (string b in gotFeat)
            if (NameMatchState(a, b) is "match" or "partial")
                featEvidence = true;
        if (state is "match" or "partial") return state;
        return featEvidence ? "partial" : state;
    }

    // 跨文字系統歌手證據：本曲歌手假名段轉拼音（漢字段剔走，
    // 見 RomajiArtistName）之後，對得上候選歌手其中一個拉丁詞；
    // 或者掉轉候選歌手假名拼音對得上本曲歌手拉丁詞。淨係做
    // CanBeatPlain 證據，唔改歌手狀態/分數——通用詞（例如
    // 拼音段啱啱係常見字）唔應該單獨當歌手配對。
    private static bool HasRomajiArtistEvidence(
        SearchContext ctx, string? candidateArtist)
    {
        static HashSet<string> LatinTokens(string? v) =>
            Regex.Split((v ?? "").ToLowerInvariant(), "[^a-z0-9]+")
                .Where(t => t.Length >= 3).ToHashSet();
        string romaji = RomajiArtistName(ctx.Artist);
        if (romaji.Length >= 3
            && LatinTokens(candidateArtist).Contains(romaji))
            return true;
        string candRomaji = RomajiArtistName(candidateArtist ?? "");
        return candRomaji.Length >= 3
            && LatinTokens(ctx.Artist).Contains(candRomaji);
    }

    // 剝走候選歌名嘅 feat 部分（括號入面或者尾綴），淨俾歌名
    // 比對用；其他括號版本標記唔郁。
    private static string StripFeatTitle(string? title)
    {
        string t = title ?? "";
        t = Regex.Replace(t,
            @"[\(\（\[][^()（）\[\]]*\b(?:feat\.?|ft\.?|featuring)\b[^()（）\[\]]*[\)\）\]]",
            " ", RegexOptions.IgnoreCase);
        t = Regex.Replace(t,
            @"\s*(?:feat\.?|ft\.?|featuring)\b.*$",
            "", RegexOptions.IgnoreCase);
        return Regex.Replace(t, @"\s+", " ").Trim();
    }

    private static List<string> ExtractFeatNames(string? title)
    {
        var names = new List<string>();
        foreach (Match m in Regex.Matches(title ?? "",
            @"(?:feat\.?|ft\.?|featuring)\s*([^()\[\]【】]+)",
            RegexOptions.IgnoreCase))
        {
            string name = Regex.Replace(m.Groups[1].Value,
                @"[\s\-–—~・]+$", "").Trim();
            if (name.Length >= 2) names.Add(name);
        }
        return names;
    }

    // emoji 簽名：抽出圖形符號序列（唔計變體選擇符/ZWJ/膚色修飾，
    // 同一個 emoji 唔同寫法當同一個）；冇 emoji 回空字串。
    private static string EmojiSignature(string? title)
    {
        var sb = new StringBuilder();
        foreach (Rune rune in (title ?? "").EnumerateRunes())
            if (IsEmojiRune(rune)
                && rune.Value is not (>= 0x1F3FB and <= 0x1F3FF))
                sb.Append(rune.ToString());
        return sb.ToString();
    }

    private static bool IsEmojiRune(Rune rune)
    {
        int v = rune.Value;
        if (v >= 0x1F000) return true; // 表情/圖形平面
        if (v is >= 0x2600 and <= 0x27BF) return true; // 雜項符號/裝飾符號
        return Rune.GetUnicodeCategory(rune) == UnicodeCategory.OtherSymbol;
    }

    // 剝 emoji 核心歌名（查詢用）：emoji/變體選擇符/ZWJ/膚色修飾
    // 剝走，文字標點保留，空格收斂；顯示歌名唔變。
    // 例外：❓❗呢類 emoji 標點唔可以成個剝走，要轉返全形
    // 文字標點「？！」。實例診斷對照：冇 emoji 版歌名本身係
    // 全形「？！」，淨歌名查詢保留標點，LRCLIB 返 10 個候選
    // 入面有同步版；有 emoji 版嗰兩個係 ❓❗，之前當符號剝
    // 走，清潔名變冇標點，同一查詢返 0 個候選，成條鏈之後
    // 每步都係 0，永遠搵唔到。轉返全形之後，有 emoji 版嘅
    // 清潔名查詢同冇 emoji 版搵到嗰次一模一樣。
    private static string StripEmojiTitle(string? title)
    {
        var sb = new StringBuilder();
        foreach (Rune rune in (title ?? "").EnumerateRunes())
        {
            int v = rune.Value;
            string? punct = v switch
            {
                0x2753 or 0x2754 => "？", // ❓❔
                0x2755 or 0x2757 or 0x2763 => "！", // ❕❗❣
                0x203C => "！！", // ‼
                0x2049 => "？！", // ⁉
                _ => null,
            };
            if (punct != null)
            {
                sb.Append(punct);
                continue;
            }
            if (IsEmojiRune(rune) || v == 0xFE0F || v == 0x200D
                || v is >= 0x1F3FB and <= 0x1F3FF || v == 0x20E3)
                continue;
            sb.Append(rune.ToString());
        }
        string outText = Regex.Replace(sb.ToString(), @"\s+", " ");
        outText = Regex.Replace(outText, @"^[\s\-–—~・]+|[\s\-–—~・]+$", "");
        return outText.Trim();
    }

    private static string TitleMatchState(SearchContext ctx, string title, string? got,
        out double ratio)
    {
        var cands = new[]
        {
            title, ctx.Title, StripBracketTitle(title), CleanSearchTitle(title, ctx.Artist),
        };
        // 候選嗰邊都要對稱剝 feat：邊個主唱、邊個 feat 係登記
        // 差異（本曲「歌名 (feat. 雨衣)」/歌手吉本，同步版登記
        // 「歌名 (feat. 吉本)」/歌手雨衣），feat 後綴唔剝就變
        // 長度懲罰，真長度比跌穿 0.85，同步候選俾當唔同歌拒絕，
        // 明明核心名全等、feat 證據齊都出純文字。只剝 feat，
        // (Live)/(Remix)/(Instrumental) 等版本標記照計，唔入錯版。
        // 原始候選名照舊俾 ExtractFeatNames/emoji 簽名用。
        var gots = new[] { got ?? "", StripFeatTitle(got) };
        ratio = 0;
        double best = 0;
        foreach (string c in cands)
        {
            string w = NormMatchName(c);
            if (w.Length == 0) continue;
            foreach (string gotVariant in gots)
            {
                string g = NormMatchName(gotVariant);
                if (g.Length == 0) continue;
                double r;
                if (w == g) r = 1;
                // 短歌名（核心 ≤4 字）百分比好誤導：一字之差都係 75%，
                // 包含關係亦唔算數，要核心全等先算 match，唔全等即 mismatch。
                else if (Math.Min(w.Length, g.Length) <= 4) r = 0;
                else if (w.Length >= 3 && g.Length >= 3 && (w.Contains(g) || g.Contains(w)))
                    // 真長度比，唔再一律 0.85：短名黐住長名入面
                    // （例如核心 6 字、候選 16 字）實際得 0.375，
                    // 之前當 85% 令唔同歌過到 CanBeatPlain 門檻。
                    r = (double)Math.Min(w.Length, g.Length)
                        / Math.Max(w.Length, g.Length);
                else r = EditDistanceRatio(w, g);
                best = Math.Max(best, r);
            }
        }
        if (best == 0 && NormMatchName(got).Length == 0) return "unknown";
        ratio = best;
        if (best >= 0.92) return "match";
        if (best >= 0.75) return "partial";
        return "mismatch";
    }

    // ---------- 文字系統 / 語言把關 ----------

    // 按 Unicode 區段分類；歌詞主要文字同標籤語言家族唔符就拒絕
    // （泰米爾、阿拉伯、西里爾、泰文等入錯 CJK/拉丁歌）。
    private static readonly (string Family, int Lo, int Hi)[] ScriptRanges =
    {
        ("kana", 0x3040, 0x30ff), ("kana", 0x31f0, 0x31ff),
        ("han", 0x3400, 0x4dbf), ("han", 0x4e00, 0x9fff), ("han", 0xf900, 0xfaff),
        ("hangul", 0xac00, 0xd7a3), ("hangul", 0x1100, 0x11ff),
        ("latin", 0x41, 0x5a), ("latin", 0x61, 0x7a), ("latin", 0xc0, 0x24f),
        ("cyrillic", 0x400, 0x4ff), ("arabic", 0x600, 0x6ff), ("arabic", 0x750, 0x77f), ("arabic", 0x8a0, 0x8ff),
        ("hebrew", 0x590, 0x5ff), ("greek", 0x370, 0x3ff),
        ("devanagari", 0x900, 0x97f), ("bengali", 0x980, 0x9ff), ("gurmukhi", 0xa00, 0xa7f),
        ("gujarati", 0xa80, 0xaff), ("oriya", 0xb00, 0xb7f), ("tamil", 0xb80, 0xbff),
        ("telugu", 0xc00, 0xc7f), ("kannada", 0xc80, 0xcff), ("malayalam", 0xd00, 0xd7f),
        ("sinhala", 0xd80, 0xdff), ("thai", 0xe00, 0xe7f), ("lao", 0xe80, 0xeff),
        ("tibetan", 0xf00, 0xfff), ("myanmar", 0x1000, 0x109f), ("georgian", 0x10a0, 0x10ff),
        ("khmer", 0x1780, 0x17ff), ("mongolian", 0x1800, 0x18af),
        ("armenian", 0x530, 0x58f), ("ethiopic", 0x1200, 0x137f),
    };

    private static string ScriptFamily(char ch)
    {
        foreach (var (family, lo, hi) in ScriptRanges)
            if (ch >= lo && ch <= hi) return family;
        return "";
    }

    private static Dictionary<string, int> ScriptCounts(string? text)
    {
        var counts = new Dictionary<string, int>();
        foreach (char ch in text ?? "")
        {
            string f = ScriptFamily(ch);
            if (f.Length > 0) counts[f] = counts.GetValueOrDefault(f) + 1;
        }
        return counts;
    }

    // 標籤有假名：接受假名/漢字/拉丁；諺文：諺文/漢字/拉丁；只有漢字：
    // 漢字/假名/拉丁；標籤係其他文字：嗰種文字/拉丁；標籤全拉丁或冇標籤：
    // 拉丁/中日韓原文（拼音歌名嘅原文版要接受）。拒絕門檻：外來文字
    // ≥6 行（或 ≥200 字）、佔全部 ≥60%，而容許文字 <25%——稀疏幾句、
    // 原文混雜照接受。
    private static bool IsWrongScriptLyrics(SearchContext ctx, string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        string meta = ctx.Title + " " + ctx.Artist + " " + ctx.Track.Album;
        var mc = ScriptCounts(meta);
        HashSet<string> allowed;
        if (mc.ContainsKey("kana")) allowed = new() { "kana", "han", "latin" };
        else if (mc.ContainsKey("hangul")) allowed = new() { "hangul", "han", "latin" };
        else if (mc.ContainsKey("han")) allowed = new() { "han", "kana", "latin" };
        else
        {
            string? otherMeta = mc.Keys.FirstOrDefault(f => f != "latin");
            allowed = otherMeta != null
                ? new() { "latin", otherMeta }
                : new() { "latin", "kana", "han", "hangul" };
        }
        string body = Regex.Replace(text, @"\[[^\]]*\]", " ");
        int foreignChars = 0, allowedChars = 0, foreignLines = 0;
        foreach (string rawLine in Regex.Split(body, @"\r?\n"))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;
            int lineForeign = 0;
            foreach (var (family, n) in ScriptCounts(line))
            {
                if (allowed.Contains(family)) allowedChars += n;
                else { foreignChars += n; lineForeign += n; }
            }
            if (lineForeign >= 2) foreignLines++;
        }
        int total = foreignChars + allowedChars;
        if (total == 0 || foreignChars < 40) return false;
        if (foreignLines < 6 && foreignChars < 200) return false;
        return (double)foreignChars / total >= 0.6 && (double)allowedChars / total < 0.25;
    }

    private static string DetectScriptLang(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (Regex.IsMatch(text, @"[぀-ヿ]")) return "ja";
        if (Regex.IsMatch(text, @"[가-힣]")) return "ko";
        if (Regex.IsMatch(text, @"[一-鿿]")) return "zh";
        string best = "";
        int bestN = 0;
        foreach (var (family, n) in ScriptCounts(text))
            if (n > bestN) { best = family; bestN = n; }
        if (best.Length > 0 && best != "latin") return best;
        if (Regex.IsMatch(text, "[a-zA-Z]")) return "en";
        return "";
    }

    // 羅馬拼音/入錯英文詞把關（寬鬆）：「羅馬拼音不如唔用」淨係指成首歌都係
    // 轉寫嗰種；部分拼音、夾雜原文、英文段落、幾句人聲照接受。
    // 拒絕要全部成立：內容行夠多（≥16 行，或 ≥12 行兼 ≥800 拉丁字）、
    // 拉丁行 ≥80% 而原文行 <20%、似拼音行 ≥55% 或似英文行 ≥35%（成首
    // 英文詞入錯 CJK 歌）、同步覆蓋 ≥45%（純文字唔用覆蓋項）。
    // 稀疏豁免：≤12 行或 ≤350 拉丁字一律接受。
    private sealed record LatinProfile(
        int Total, int NativeLines, int LatinLines, int LatinChars,
        int RomajiLines, int EnglishLines, double? Coverage);

    private static readonly HashSet<string> EnglishWords = new(
        ("the and you your my we it is are was of in on for with this that all but if when will cjust " +
         "like love heart night light dream world time day way going get got let oh yeah baby girl boy " +
         "come take feel feeling never ever forever again away back down out over under here there where " +
         "what why how who not yes dont cant wont im youre its be been have has had from at by as an one " +
         "two more than then now tonight tomorrow yesterday life live alive sky star stars shine shining " +
         "fly flying fall falling hold keep give gave make made say said tell know see look hear sing song " +
         "dance cry smile tears pain free freedom hope wish believe stay wait run running walk stand fight " +
         "break broken lost found reach touch close far high low every everything nothing something anything " +
         "someone nobody everybody always sometimes maybe really very too much many little only even still " +
         "yet already right wrong true real new old young beautiful pretty sweet dark bright blue red white black")
        .Split(' '));

    private static LatinProfile? LyricLatinProfile(SearchContext ctx, string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        // 同步覆蓋：最後一句時間戳 / 本曲時長；冇時間戳或時長未知當未知。
        double? coverage = null;
        if (ctx.Duration > 0)
        {
            double lastTs = 0;
            foreach (Match m in Regex.Matches(text, @"\[(\d+):(\d+(?:\.\d+)?)\]"))
            {
                double t = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 60
                    + double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                if (t > lastTs) lastTs = t;
            }
            if (lastTs > 0) coverage = lastTs / ctx.Duration;
        }
        var lines = Regex.Split(Regex.Replace(text, @"\[[^\]]*\]", " "), @"\r?\n")
            .Select(l => l.Trim())
            .Where(l => l.Length > 0
                && Regex.IsMatch(l, @"[a-zA-Z぀-ヿ一-鿿가-힣]")
                // credit 行唔計入內容（作詞作曲 / Lyrics by …）
                && !Regex.IsMatch(l, @"^(作詞|作曲|編曲|作词|编曲|lyrics|music|composed|arranged|written|producer|vocals?)\b",
                    RegexOptions.IgnoreCase))
            .ToList();
        if (lines.Count == 0) return null;

        int nativeLines = 0, latinLines = 0, latinChars = 0, romajiLines = 0, englishLines = 0;
        foreach (string line in lines)
        {
            if (Regex.IsMatch(line, @"[぀-ヿ一-鿿가-힣]")) { nativeLines++; continue; }
            if (!Regex.IsMatch(line, "[a-zA-Z]")) continue;
            latinLines++;
            latinChars += line.Count(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z');
            var tokens = Regex.Split(line.ToLowerInvariant().Replace("'", "").Replace("’", ""), "[^a-z]+")
                .Where(t => t.Length > 0).ToList();
            if (tokens.Count == 0) continue;
            int enCount = 0, romajiCount = 0;
            foreach (string w in tokens)
            {
                if (EnglishWords.Contains(w)) { enCount++; continue; }
                // 拼音音節式：尾音母音/n/ng/r，冇英文式子音叢（拗音除外）
                if (Regex.IsMatch(w, @"([aeiou]|n|ng|r)$")
                    && !Regex.IsMatch(Regex.Replace(w, "ss|tt|pp|kk|cc", ""), @"(.)\1")
                    && !Regex.IsMatch(
                        Regex.Replace(w, "sh|ch|ts|ky|gy|ny|hy|my|ry|by|py|zh", "x"),
                        "[bcdfgjklmpqstvwxyz][bcdfgjklmpqstvwxyz]"))
                    romajiCount++;
            }
            if (enCount >= 2 || (double)enCount / tokens.Count >= 0.4) englishLines++;
            else if ((double)romajiCount / tokens.Count >= 0.6) romajiLines++;
        }
        if (latinLines == 0) return null;
        return new LatinProfile(nativeLines + latinLines, nativeLines, latinLines,
            latinChars, romajiLines, englishLines, coverage);
    }

    // 成份詞係咪「完整一份、差唔多全部拉丁行」（稀疏/部分/原文混雜/
    // 覆蓋唔到半首一律唔算）。
    private static bool ProfileIsFullLatin(LatinProfile? p)
    {
        if (p == null) return false;
        if (p.Total <= 12 || p.LatinChars <= 350) return false;
        if ((double)p.NativeLines / p.Total >= 0.2) return false;
        if (p.Coverage is < 0.45) return false;
        if (!(p.Total >= 16 || (p.Total >= 12 && p.LatinChars >= 800))) return false;
        return (double)p.LatinLines / p.Total >= 0.8;
    }

    // 完整羅馬拼音轉寫（唔睇標籤文字）：標籤全拉丁分唔到係日文歌定英文歌，
    // 認到成份拼音就先延後搵原文版，真係冇先用返拼音。英文歌詞唔會誤認。
    private static bool IsFullRomajiLyrics(SearchContext ctx, string? text)
    {
        var p = LyricLatinProfile(ctx, text);
        return ProfileIsFullLatin(p) && p!.LatinLines > 0
            && (double)p.RomajiLines / p.LatinLines >= 0.55;
    }

    // 共用把關：外文錯配一律拒絕；CJK 標籤歌嘅完整拼音/完整英文詞拒絕。
    private static bool IsRomajiLyrics(SearchContext ctx, string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (IsWrongScriptLyrics(ctx, text)) return true;
        string meta = ctx.Title + " " + ctx.Artist + " " + ctx.Track.Album;
        if (!Regex.IsMatch(meta, @"[぀-ヿ一-鿿가-힣]")) return false;
        var p = LyricLatinProfile(ctx, text);
        if (!ProfileIsFullLatin(p)) return false;
        if ((double)p!.EnglishLines / p.LatinLines >= 0.35) return true;
        return (double)p.RomajiLines / p.LatinLines >= 0.55;
    }

    // 語言唔符硬拒絕（lrc.cx / lyrics.ovh 冇候選可揀）：日文標籤而歌詞
    // 冇假名得漢字多數係中文版；中文歌返日文詞、韓文歌返中日詞同理。
    // 英文/拉丁標籤訊號弱，唔把關（外文錯配照拒）。
    private static bool LyricLanguageMismatch(SearchContext ctx, string? text)
    {
        string meta = ctx.Title + " " + ctx.Artist + " " + ctx.Track.Album;
        string body = Regex.Replace(text ?? "", @"\[[^\]]*\]", " ");
        bool hasKana = Regex.IsMatch(body, @"[぀-ヿ]");
        bool hasHangul = Regex.IsMatch(body, @"[가-힣]");
        bool hasHan = Regex.IsMatch(body, @"[一-鿿]");
        if (Regex.IsMatch(meta, @"[぀-ヿ]")) return !hasKana && (hasHan || hasHangul);
        if (Regex.IsMatch(meta, @"[가-힣]")) return !hasHangul && (hasHan || hasKana);
        if (Regex.IsMatch(meta, @"[一-鿿]")) return hasKana || hasHangul || IsWrongScriptLyrics(ctx, text);
        return IsWrongScriptLyrics(ctx, text);
    }

// ---------- 搜尋用歌名/歌手清潔化（只做後備步，顯示歌名不變） ----------

// 括號內容剝走：(feat. …)、[48-24]、(EP)、【…】之類資料庫多以乾淨歌名登記。
private static string StripBracketTitle(string? title)
{
string outText = Regex.Replace(title?? "", @"\([^()]*\)", " ");
outText = Regex.Replace(outText, @"（[^（）]*）", " ");
outText = Regex.Replace(outText, @"\[[^\[\]]*\]", " ");
outText = Regex.Replace(outText, @"【[^【】]*】", " ");
outText = Regex.Replace(outText, @"\s+", " ");
outText = Regex.Replace(outText, @"[\s\-–—~・]+$", "");
return outText.Trim();
}

// 空格後綴只喺以下情況先剝，唔亂郁正常多字歌名：
// (1) 最後一段以 Ver/Ver./Version/バージョン/cover/カバー 結尾（含黐住寫）；
// (2) 最後一段等於歌手標籤（或其中一部分），或者包含歌手名。
private static string StripSpaceSuffixTitle(string? title, string? artist)
{
string outText = Regex.Replace((title?? "").Replace("　", " "), @"\s+", " ").Trim();
static string Norm(string? x) => Regex.Replace((x?? "").ToLowerInvariant(), @"[\s\-_·・*＊]", "");
var artistParts = Regex.Split(artist?? "", @"[,、/／&＆]").Select(Norm).Where(p => p.Length > 0).ToList();
string artistNorm = Norm(artist);
for (int guard = 0; guard < 4; guard++)
{
var parts = outText.Split(' ').ToList();
if (parts.Count < 2) break;
string last = parts[^1];
string lastNorm = Norm(last);
if (lastNorm.Length == 0) break;
bool isVerMark = Regex.IsMatch(last, @"(ver\.?|version|バージョン|cover|カバー)$", RegexOptions.IgnoreCase);
bool isArtist = artistParts.Contains(lastNorm)
|| (artistNorm.Length > 0 && lastNorm.Length >= 2 && lastNorm.Contains(artistNorm))
|| artistParts.Any(p => p.Length >= 2 && lastNorm.Contains(p));
if (!isVerMark &&!isArtist) break;
parts.RemoveAt(parts.Count - 1);
string joined = Regex.Replace(string.Join(" ", parts), @"[\s\-–—~・]+$", "").Trim();
if (joined.Length == 0) break;
outText = joined;
}
return outText;
}

// 黐住後綴（cover 名黐住歌名、冇空格冇括號）：分得開先剝，認唔準唔剝。
// (1) 標點邊界：歌名以!!/！？/~ 等收尾，其後黐住一段名字再接 Ver 標記；
// (2) 歌手名黐住：歌名尾段等於歌手標籤其中一部分再接 Ver 標記；
// (3) 淨 Ver 標記黐住 CJK/標點收尾（拉丁字母字尾唔剝，Whatever 唔係標記）。
private static string StripAttachedSuffixTitle(string? title, string? artist, bool bareOk)
{
string outText = Regex.Replace((title?? "").Replace("　", " "), @"\s+", " ").Trim();
const string Mark = @"(?:Ver\.?|Version|バージョン|cover|カバー)";
static string Norm(string? x) => Regex.Replace((x?? "").ToLowerInvariant(), @"[\s\-_·・*＊]", "");

// (2) 歌手名黐住 + Ver 標記
var parts = Regex.Split(artist?? "", @"[,、/／&＆]|\bfeat\.?\b|\bft\.?\b", RegexOptions.IgnoreCase)
.Select(p => Regex.Replace(p, @"[*＊\s]+$", "").Trim())
.Where(p => p.Length > 0).ToList();
foreach (string p in parts)
{
if (Norm(p).Length < 2) continue;
var m = Regex.Match(outText, @"^(.+?)\s*" + Regex.Escape(p) + @"\s*" + Mark + "$",
RegexOptions.IgnoreCase);
if (m.Success && m.Groups[1].Value.Trim().Length > 0)
{
outText = Regex.Replace(m.Groups[1].Value, @"[\s\-–—~・]+$", "").Trim();
break;
}
}
// (1) 標點邊界 + 名字段 + Ver 標記（標記前可有空格）
var m1 = Regex.Match(outText,
@"^(.+?)([!！?？~～・･:：;；]+)([぀-ヿ一-鿿가-힣A-Za-z0-9*＊]{2,16})\s*" + Mark + "$",
RegexOptions.IgnoreCase);
if (m1.Success && m1.Groups[1].Value.Trim().Length > 0)
outText = (m1.Groups[1].Value + m1.Groups[2].Value).Trim();
else if (bareOk)
{
// (3) 淨 Ver 標記黐住 CJK/標點收尾；Ver 要大楷 V，避免拉丁字尾誤剝
var m2 = Regex.Match(outText, @"^(.+?[぀-ヿ一-鿿가-힣!！?？~～])\s*(?:Ver\.?|Version|バージョン|カバー)$");
if (m2.Success && m2.Groups[1].Value.Trim().Length > 0)
outText = m2.Groups[1].Value.Trim();
}
return outText;
}

private static string CleanSearchTitle(string? title, string? artist)
{
string outText = StripEmojiTitle(StripBracketTitle(title));
outText = Regex.Replace(outText, @"\s*(?:feat\.?|ft\.?|featuring)\b.*$", "",
RegexOptions.IgnoreCase).Trim();
// 黐住後綴同空格後綴交替剝到穩定；次序要緊：先行認得準嘅黐住規則
// （標點/歌手名）+ 空格步，兩樣都冇郁先至行淨 Ver 規則。
for (int guard = 0; guard < 4; guard++)
{
string next = StripSpaceSuffixTitle(StripAttachedSuffixTitle(outText, artist, bareOk: false), artist);
if (next == outText) next = StripAttachedSuffixTitle(outText, artist, bareOk: true);
if (next == outText) break;
outText = next;
}
return outText.Length > 0? outText: (title?? "").Trim();
}

// 查詢用歌手清潔化：只取第一個歌手（成串送去 lrc.cx 會令模糊配對亂嚟）。
private static string CleanSearchArtist(string? artist)
=> Regex.Replace(Regex.Split(artist?? "", @"[,、/／&＆]")[0], @"[*＊]+$", "").Trim();

// 拆歌手逐段（完整查詢失敗後先用）：去重、唔包完整串本身。
private static List<string> ArtistSegments(string artist)
{
var seen = new HashSet<string>();
var outList = new List<string>();
foreach (string raw in Regex.Split(artist,
@"[/／・,、&＆]|\bfeat\.?\b|\bft\.?\b|\bfeaturing\b", RegexOptions.IgnoreCase))
{
string seg = Regex.Replace(raw, @"[*＊]+$", "").Trim();
string k = seg.ToLowerInvariant();
if (seg.Length >= 2 && seen.Add(k) && k!= artist.Trim().ToLowerInvariant())
outList.Add(seg);
}
return outList;
}

// 羅馬拼音歌手名：取第一個歌手、假名轉拼音；漢字名冇字典估唔準讀音，唔轉。
private static string RomajiArtistName(string artist)
{
string first = CleanSearchArtist(artist);
if (!Regex.IsMatch(first, @"[぀-ヿ]")) return "";
string romaji = KanaToRomaji(first);
if (romaji.Length < 3) return "";
if (romaji.Equals(first, StringComparison.OrdinalIgnoreCase)) return "";
return romaji;
}

// ---------- 假名 → 羅馬拼音（Hepburn） ----------
// 漢字讀法冇字典估唔準，直接剔走，只留假名拼音同原本英文/數字；
// 結果一樣要過時長把關，估錯都唔會入錯詞。冇假名回空字串。
private static readonly Dictionary<string, string> KanaMap = new()
{
["あ"] = "a", ["い"] = "i", ["う"] = "u", ["え"] = "e", ["お"] = "o",
["か"] = "ka", ["き"] = "ki", ["く"] = "ku", ["け"] = "ke", ["こ"] = "ko",
["さ"] = "sa", ["し"] = "shi", ["す"] = "su", ["せ"] = "se", ["そ"] = "so",
["た"] = "ta", ["ち"] = "chi", ["つ"] = "tsu", ["て"] = "te", ["と"] = "to",
["な"] = "na", ["に"] = "ni", ["ぬ"] = "nu", ["ね"] = "ne", ["の"] = "no",
["は"] = "ha", ["ひ"] = "hi", ["ふ"] = "fu", ["へ"] = "he", ["ほ"] = "ho",
["ま"] = "ma", ["み"] = "mi", ["む"] = "mu", ["め"] = "me", ["も"] = "mo",
["や"] = "ya", ["ゆ"] = "yu", ["よ"] = "yo",
["ら"] = "ra", ["り"] = "ri", ["る"] = "ru", ["れ"] = "re", ["ろ"] = "ro",
["わ"] = "wa", ["ゐ"] = "wi", ["ゑ"] = "we", ["を"] = "wo", ["ん"] = "n",
["が"] = "ga", ["ぎ"] = "gi", ["ぐ"] = "gu", ["げ"] = "ge", ["ご"] = "go",
["ざ"] = "za", ["じ"] = "ji", ["ず"] = "zu", ["ぜ"] = "ze", ["ぞ"] = "zo",
["だ"] = "da", ["ぢ"] = "ji", ["づ"] = "zu", ["で"] = "de", ["ど"] = "do",
["ば"] = "ba", ["び"] = "bi", ["ぶ"] = "bu", ["べ"] = "be", ["ぼ"] = "bo",
["ぱ"] = "pa", ["ぴ"] = "pi", ["ぷ"] = "pu", ["ぺ"] = "pe", ["ぽ"] = "po",
["ぁ"] = "a", ["ぃ"] = "i", ["ぅ"] = "u", ["ぇ"] = "e", ["ぉ"] = "o", ["ゎ"] = "wa",
["きゃ"] = "kya", ["きゅ"] = "kyu", ["きょ"] = "kyo",
["しゃ"] = "sha", ["しゅ"] = "shu", ["しょ"] = "sho",
["ちゃ"] = "cha", ["ちゅ"] = "chu", ["ちょ"] = "cho",
["にゃ"] = "nya", ["にゅ"] = "nyu", ["にょ"] = "nyo",
["ひゃ"] = "hya", ["ひゅ"] = "hyu", ["ひょ"] = "hyo",
["みゃ"] = "mya", ["みゅ"] = "myu", ["みょ"] = "myo",
["りゃ"] = "rya", ["りゅ"] = "ryu", ["りょ"] = "ryo",
["ぎゃ"] = "gya", ["ぎゅ"] = "gyu", ["ぎょ"] = "gyo",
["じゃ"] = "ja", ["じゅ"] = "ju", ["じょ"] = "jo",
["ぢゃ"] = "ja", ["ぢゅ"] = "ju", ["ぢょ"] = "jo",
["びゃ"] = "bya", ["びゅ"] = "byu", ["びょ"] = "byo",
["ぴゃ"] = "pya", ["ぴゅ"] = "pyu", ["ぴょ"] = "pyo",
["ふぁ"] = "fa", ["ふぃ"] = "fi", ["ふぇ"] = "fe", ["ふぉ"] = "fo",
["うぃ"] = "wi", ["うぇ"] = "we", ["うぉ"] = "wo",
["ゔぁ"] = "va", ["ゔぃ"] = "vi", ["ゔ"] = "vu", ["ゔぇ"] = "ve", ["ゔぉ"] = "vo",
["てぃ"] = "ti", ["でぃ"] = "di", ["とぅ"] = "tu", ["どぅ"] = "du",
["しぇ"] = "she", ["ちぇ"] = "che", ["じぇ"] = "je",
};

private static string KanaToRomaji(string? text)
{
if (string.IsNullOrEmpty(text) ||!Regex.IsMatch(text, @"[぀-ヿ]")) return "";
// 片假名先轉平假名（ー U+30FC 例外，保留做長音記號）
var sb = new StringBuilder(text.Length);
foreach (char c in text)
sb.Append(c is >= 'ァ' and <= 'ヶ'? (char)(c - 0x60): c);
string s = sb.ToString().Replace("ヶ", "け").Replace("ヵ", "か");

var outSb = new StringBuilder();
int i = 0;
while (i < s.Length)
{
string two = i + 1 < s.Length? s.Substring(i, 2): "";
string one = s[i].ToString();
if (two.Length == 2 && KanaMap.TryGetValue(two, out string? twoRomaji))
{
outSb.Append(twoRomaji);
i += 2;
continue;
}
if (one == "っ")
{
// 促音：下一音節首字母重複（ち行用 t，如 matchi）
string next = "";
if (i + 2 < s.Length && KanaMap.TryGetValue(s.Substring(i + 1, 2), out string? n2)) next = n2;
else if (i + 1 < s.Length && KanaMap.TryGetValue(s[i + 1].ToString(), out string? n1)) next = n1;
if (next.Length > 0)
outSb.Append(next.StartsWith("ch", StringComparison.Ordinal)? 't': next[0]);
i++;
continue;
}
if (one == "ー")
{
// 長音記號：重複上一個母音
for (int j = outSb.Length - 1; j >= 0; j--)
{
if ("aiueo".Contains(outSb[j])) { outSb.Append(outSb[j]); break;}
}
i++;
continue;
}
if (KanaMap.TryGetValue(one, out string? oneRomaji)) { outSb.Append(oneRomaji); i++; continue;}
char c = s[i];
if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9') outSb.Append(c);
else if (char.IsWhiteSpace(c)) outSb.Append(' ');
// 漢字同其他符號剔走
i++;
}
string result = Regex.Replace(outSb.ToString(), @"\s+", " ").Trim();
return Regex.IsMatch(result, "[a-zA-Z]")? result: "";
}

// ---------- lrc.cx 結果把關 ----------
// 回傳冇時長 metadata，冇得時長把關，用以下檢查代替：太短唔接受；
// HTML/JSON 錯誤頁唔接受；[ti:]/[ar:] 同本曲明顯唔對應唔接受；
// 語言唔符唔接受；最後一句長過本曲 20 秒以上、或短過本曲六成唔接受；
// 同名歧義而又冇標籤證明係本曲，同步覆蓋要 ≥92%（純文字精確查詢兼
// ≥6 行例外接受）。冇時間戳嘅純文字夠長（≥4 行）當純文字歌詞。
private static bool LrcCxAcceptable(SearchContext ctx, string? text, string queryTitle, string queryArtist,
out bool hasMatchingTag)
{
hasMatchingTag = false;
string s = (text?? "").Trim();
if (s.Length < 50) return false;
if (s[0] is '<' or '{') return false;
static string Norm(string? x) => Regex.Replace((x?? "").ToLowerInvariant(),
@"[\s\-_·・:：,，.。!！?？'""“”‘’()（）\[\]]", "");
static bool TagMatches(string tag, string full, string cleaned)
{
string a = Norm(tag);
foreach (string v in new[] { full, cleaned})
{
string b = Norm(v);
if (a.Length > 0 && b.Length > 0 && (a.Contains(b) || b.Contains(a))) return true;
}
return false;
}
var ti = Regex.Match(s, @"\[ti:([^\]]*)\]", RegexOptions.IgnoreCase);
var ar = Regex.Match(s, @"\[ar:([^\]]*)\]", RegexOptions.IgnoreCase);
bool hasTi = ti.Success && ti.Groups[1].Value.Trim().Length > 0;
bool hasAr = ar.Success && ar.Groups[1].Value.Trim().Length > 0;
if (hasTi &&!TagMatches(ti.Groups[1].Value, ctx.Title, queryTitle)) return false;
if (hasAr &&!TagMatches(ar.Groups[1].Value, ctx.Artist, queryArtist)) return false;
// 至少一個標籤存在兼對得上先算有身份證據（唔對嗰啲上面已拒絕）
hasMatchingTag = hasTi || hasAr;
if (LyricLanguageMismatch(ctx, s)) return false;

var times = ParseLrcTimes(s);
if (times.Count >= 2)
{
if (times.Count < 4) return false;
if (ctx.Duration > 0)
{
double last = times[^1];
if (last > ctx.Duration + 20) return false;
if (ctx.Duration > 60 && last < ctx.Duration * 0.6) return false;
if (ctx.AmbiguousTitle &&!hasTi &&!hasAr && last < ctx.Duration * 0.92) return false;
}
return true;
}
var plainLines = Regex.Split(s, @"\r?\n")
.Select(l => l.Trim())
.Where(l => l.Length > 0 && l!= "[!text]")
.ToList();
bool exactQuery = Norm(queryTitle).Length > 0 && Norm(queryTitle) == Norm(ctx.Title)
&& Norm(queryArtist).Length > 0 && Norm(queryArtist) == Norm(ctx.Artist);
if (ctx.AmbiguousTitle &&!hasTi &&!hasAr
&&!(exactQuery && plainLines.Count >= 6)) return false;
return plainLines.Count >= 4;
}

// 同步行時間（秒，升序）：跟舊版 parseLRC——[offset:] 修正、同一行
// 多個時間戳、成段黐埋冇換行逐段拆、空歌詞時間戳留俾下一段。
private static List<double> ParseLrcTimes(string? text)
{
var times = new List<double>();
if (string.IsNullOrEmpty(text)) return times;
var offM = Regex.Match(text, @"\[offset:\s*([+-]?\d+)\s*\]", RegexOptions.IgnoreCase);
double offSec = offM.Success
? int.Parse(offM.Groups[1].Value, CultureInfo.InvariantCulture) / 1000.0: 0;
var re = new Regex(@"\[(\d{1,2}):(\d{2})(?:[.:](\d{1,3}))?\]");
foreach (string raw in Regex.Split(text, @"\r?\n"))
{
var matches = re.Matches(raw);
if (matches.Count == 0) continue;
var pending = new List<double>();
for (int i = 0; i < matches.Count; i++)
{
var m = matches[i];
double t = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 60
+ int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
if (m.Groups[3].Success)
{
string frac = m.Groups[3].Value;
t += int.Parse(frac, CultureInfo.InvariantCulture) / Math.Pow(10, frac.Length);
}
t = Math.Max(0, t - offSec);
int nextStart = i + 1 < matches.Count? matches[i + 1].Index: raw.Length;
string lyric = raw.Substring(m.Index + m.Length, nextStart - (m.Index + m.Length));
lyric = Regex.Replace(lyric, @"<\d{1,2}:\d{2}(?:[.:]\d{1,3})?>", "");
lyric = Regex.Replace(lyric, @"\[[^\]]*\]", "").Trim();
if (lyric.Length > 0)
{
times.AddRange(pending);
times.Add(t);
pending.Clear();
}
else
{
pending.Add(t);
}
}
}
times.Sort();
return times;
}
}
