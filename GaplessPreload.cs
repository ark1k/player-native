using NAudio.Wave;

namespace MusicPlayerNative;

// 無縫/crossfade 真預載：播緊嗰陣提早喺背景線程砌好下一首 deck
// （解碼器開檔、音訊鏈、WaveOut Init、頭 0.3 秒樣本預填），結尾
// 換入即刻 Play，唔使喺 UI 線程同步開檔阻塞（舊版結尾前先砌，
// 開檔慢嗰陣成個介面窒、淡出點都跟住遲）。
//
// 失效策略：唔逐個 mutation 入口掛鈎（佇列/排序/清單改動散喺
// 其他檔案），改為計時器每約 100ms 用 PeekNext(auto:true) 對照
// 一次——切歌、隨機重抽、佇列改、排序改、循環模式改，下一首
// 一變對照即唔啱，舊 deck 釋放、重新預備，唔會播錯歌。seek
// 唔改變下一首，deck 保持有效；seek 去尾令剩餘時間入窗，即刻
// 開始預備。預載失敗靜靜記低，結尾 fallback 返同步砌 deck 舊路。
//
// 一般播放都預載下一首（唔再淨係無縫/crossfade）：手動撳下一首、
// 自然播完自動下一首都即刻換入，唔使等開檔解碼。壓力得一副
// deck（一個解碼器+輸出裝置+0.3 秒預填），唔成首解入記憶體；
// 目前歌啱啱開始嗰陣延遲少少先砌，唔同目前歌載入/封面/歌詞爭。
public partial class MainWindow
{
    // 預載身份：邊首播緊、下一首邊首、由邊個位置入（CUE 起點）、
    // 邊個輸出裝置。四樣有一樣變咗 deck 都唔可以用。
    private readonly record struct PreloadKey(
        Track For, Track Next, double StartSecs, int Device);

    private sealed class PreparedDeck
    {
        public required PreloadKey Key;
        public required WaveStream Reader;
        public required WaveOutEvent Output;
        public required AudioFxFrontEnd Front;
        public required NormalizeSampleProvider Norm;
        public required EqSampleProvider Eq;
        public required AudioFxBackEnd Back;
        // Head 係預填包裝（WaveOut Init 用佢）；ChainHead 係底層
        // 音訊鏈頭，換入後存 _chainHead 俾 seek 重 Init 用——seek
        // 唔可以再經預填包裝，否則會重播預填嗰段舊樣本。
        public required ISampleProvider Head;
        public required ISampleProvider ChainHead;
        // 呢副 deck 自己嘅淡入淡出增益（包住 Prefill 外面，
        // 預填樣本都要經佢先出聲，唔好一換入全音量爆一截）。
        public required FadeGainSampleProvider FadeGain;
        public required string Route;
    }

    private readonly object _preloadLock = new();
    private PreparedDeck? _preloadedDeck;
    private PreloadKey? _preloadPreparingKey;
    private int _preloadGen;
    private PreloadKey? _preloadFailedKey;
    private DateTime _preloadFailedAt = DateTime.MinValue;
    // 結尾換入失敗（壞檔等）冷卻：唔好計時器每 33ms 重試同步開檔。
    private Track? _swapFailedNext;
    private DateTime _swapFailedAt = DateTime.MinValue;

    // ---------- 聽緊位置 / 有效結尾（音樂秒數） ----------
    // 全部結尾判定共用：位置係音樂秒數，牆鐘剩餘 = 音樂剩餘/速度。
    // 舊版 crossfade 用音樂剩餘同 crossfade 秒數比、淡出時長用牆鐘
    // 秒數，速度≠1 嗰陣淡出未完歌已完（或者淡完仲有尾俾人截）。

    // 聽緊嘅檔案絕對位置（秒）：已生成輸出對應嘅來源位置，扣返
    // 輸出緩衝入面未出聲嗰段（緩衝係牆鐘長度，換音樂秒數要乘速度）。
    private double HeardAbsSecs()
    {
        double generated = _fxFront?.SourcePositionSeconds
            ?? _reader?.CurrentTime.TotalSeconds ?? 0;
        if (_output?.PlaybackState == PlaybackState.Playing)
            generated -= _output.DesiredLatency / 1000.0 * EffectivePlaySpeed;
        return Math.Max(0, generated);
    }

    // 有效結尾（檔案絕對秒數）：CUE 分曲結尾 / 歌曲時長，同略過
    // 結尾靜音嘅最後有聲位置取較早者。skipSilence 本身喺變速之前
    // 計來源幀，速度唔影響佢；但結尾判定以前唔理 audible end，
    // 靜音尾長過 crossfade 嗰陣歌會喺淡出觸發之前就 EOF 切走，
    // 而家一齊計。時長未知回傳 null（唔亂估）。
    private double? EffectiveEndAbsSecs() => EffectiveEndAbsSecs(out _);

    // source 俾診斷用：今次有效結尾係跟邊個數（CUE/tag/解碼器/
    // 結尾靜音），淡入淡出切尾嗰陣截圖對得到係邊個數出事。
    private double? EffectiveEndAbsSecs(out string source)
    {
        source = "未知";
        if (_current == null) return null;
        double cueStart = _current.CueStartSecs ?? 0;
        double end;
        if (_current.CueEndSecs is double cueEnd)
        {
            end = cueEnd;
            source = "CUE結尾";
        }
        else if (_current.DurationSecs > 0)
        {
            end = cueStart + _current.DurationSecs;
            source = "tag時長";
            // tag 時長長過實際檔案嗰陣，剩餘永遠去唔到淡出觸發
            // 窗，歌 EOF 硬切、淡入淡出好似唔 work。解碼器總長
            // 短過 tag 就用解碼器嗰個做有效結尾——但只限差少少
            // （tag 取整/尾幀嗰種）：差幾秒嗰種唔可以照信，
            // FLAC prescan 係 sync 掃 frame header 估總樣本，
            // 漏掃 frame 嗰陣總長會短幾秒，信佢即係提早幾秒
            // 觸發淡出、淡完停舊 deck，尾巴俾 cut 走幾秒。
            // 差太多就信 tag：最壞係 EOF 先硬切下一首（尾巴
            // 完整播完），好過提早 cut 尾。
            double readerTotal = _reader?.TotalTime.TotalSeconds ?? 0;
            // 解碼器總長淨係信幀/sample 精確嗰啲：FLAC/WAV/
            // Vorbis/ALAC（快取 WAV）。VBR MP3 同 MF 嘅總長係
            // 估算，信佢會將有效結尾截短、提早切歌，嗰啲保留
            // tag 時長。
            bool readerTotalTrustworthy = _reader is WaveFileReader
                or NAudio.Vorbis.VorbisWaveReader
                || _reader?.GetType().Name == "FlacFile";
            if (readerTotalTrustworthy
                && readerTotal > cueStart + 1
                && end > readerTotal + 0.5
                && end - readerTotal <= 2.0)
            {
                end = readerTotal;
                source = "解碼器總長";
            }
        }
        else if (_reader != null && _reader.TotalTime.TotalSeconds > 0)
        {
            end = _reader.TotalTime.TotalSeconds;
            source = "解碼器總長";
        }
        else return null;
        // 靜音尾至少 0.5 秒先用有聲結尾做有效結尾；掃描結果
        // 唔合理（貼住起點/尾巴太短）唔好令無縫提早換入截歌。
        if (_fxFront is { SkipTrailingSilenceEnabled: true } front
            && double.IsFinite(front.AudibleEndSeconds)
            && front.AudibleEndSeconds > cueStart + 1
            && end - front.AudibleEndSeconds >= 0.5)
        {
            end = front.AudibleEndSeconds;
            source = "結尾靜音";
        }
        return end;
    }

    // 剩餘音樂秒數；segmentSecs 係成段（分曲）長度，crossfade
    // 淡出長度唔可以長過成段一半嗰陣用嚟夾。
    private double? RemainingSourceSecs(out double speed, out double segmentSecs)
    {
        speed = EffectivePlaySpeed;
        segmentSecs = 0;
        if (_current == null || _reader == null) return null;
        if (EffectiveEndAbsSecs() is not double end) return null;
        segmentSecs = Math.Max(0, end - (_current.CueStartSecs ?? 0));
        return end - HeardAbsSecs();
    }

    private int ClampedOutputDevice() => Math.Clamp(
        AudioSettings.OutputDevice, -1, Math.Max(-1, CachedDeviceCount() - 1));

    // ---------- 預載調度（UI 線程呼叫） ----------

    private void UpdateGaplessPreload()
    {
        double crossfade = AudioSettings.CrossfadeSecs;
        // 背景 seek/切歌預備期間 _current/_reader 係過渡狀態，
        // 唔好用舊目前歌預載；StopPlayback 已失效，換入完成後
        // FinishStartPlayback 會再叫呢度。
        if (_current == null || _reader == null || _seekPreparing) return;
        // 時長未知都照預載（延遲後砌），淨係結尾窗判定用唔到。
        double? remainingOpt = RemainingSourceSecs(out double speed, out _);
        // PeekNext 同實際自動下一首同一邏輯：手動佇列優先、單首
        // 循環返自己、即時隨機用抽定嗰首（預載對照唔會重抽）、
        // 全部循環+隨機沿已洗好 playlist 行、伴奏略過全部跟佢。
        var next = PeekNext(auto: true, out _);
        if (next == null || (next == _current && _repeatMode != 2))
        {
            InvalidateGaplessPreload();
            return;
        }
        var key = new PreloadKey(_current, next,
            next.CueStartSecs ?? 0, ClampedOutputDevice());
        lock (_preloadLock)
        {
            if (_preloadedDeck?.Key == key || _preloadPreparingKey == key)
                return; // 已預備好/預備緊同一首，唔好重做
        }
        // 預載時機：目前歌開始後約 1.5 秒先砌下一首 deck（避開
        // 目前歌開檔/封面/歌詞載入嗰下爭資源），之後成首歌期間
        // 都 hold 住一副，手動下一首隨時即刻換入；短歌/ seek 去尾
        // 剩餘入結尾窗（30–90 秒）就唔等延遲即刻砌，免趕唔切接。
        double windowWall = Math.Clamp(
            Math.Max(30, crossfade / speed + 15), 30, 90);
        bool nearEnd = remainingOpt is double remaining
            && remaining / speed <= windowWall;
        if (!nearEnd
            && DateTime.UtcNow - _outputStartedAt < TimeSpan.FromSeconds(1.5))
            return; // 計時器約 100ms 再對照，唔使失效舊 deck
        lock (_preloadLock)
        {
            // 預載失敗（壞檔等）唔好每 100ms 重試狂開檔；10 秒後
            // 或者下一首變咗先再試，結尾 fallback 同步路會報錯。
            if (_preloadFailedKey == key
                && DateTime.UtcNow - _preloadFailedAt < TimeSpan.FromSeconds(10))
                return;
        }
        float volume = (float)(VolumeSlider.Value / 100.0);
        int gen;
        PreparedDeck? old;
        lock (_preloadLock)
        {
            gen = ++_preloadGen;
            old = _preloadedDeck;
            _preloadedDeck = null;
            _preloadPreparingKey = key;
        }
        DisposePreparedDeck(old);
        StartPreloadPrepare(key, gen, volume);
    }

    private void StartPreloadPrepare(PreloadKey key, int gen, float volume)
    {
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            WaveStream? reader = null;
            WaveOutEvent? output = null;
            PreparedDeck? deck = null;
            try
            {
                reader = AudioReaders.Create(key.Next.RealPath,
                    key.StartSecs, out string route);
                var built = BuildAudioChain(
                    reader.ToSampleProvider(), key.StartSecs);
                // 靜音尾掃描提早暖快取；換入後 FinishStartPlayback
                // 再叫一次，命中快取即刻套用到呢條鏈。
                ScheduleTrailingSilenceScan(key.Next, built.Front);
                // 預填頭 0.3 秒：解碼器/FX 緩衝暖好，換入嗰陣
                // WaveOut 拉緩衝只係抄預填樣本，唔使等解碼。
                var fadeGain = new FadeGainSampleProvider(
                    new PrefillSampleProvider(built.Head, 0.3));
                var head = fadeGain;
                // 指定裝置 Init 失敗退回預設重試一次（見 PerfWarmup）
                output = InitOutputWithFallback(key.Device, volume, head);
                deck = new PreparedDeck
                {
                    Key = key,
                    Reader = reader,
                    Output = output,
                    Front = built.Front,
                    Norm = built.Norm,
                    Eq = built.Eq,
                    Back = built.Back,
                    Head = head,
                    ChainHead = built.Head,
                    FadeGain = fadeGain,
                    Route = route,
                };
            }
            catch
            {
                // 靜靜失敗：釋放半成品，結尾 fallback 同步路處理同報錯。
                try { output?.Dispose(); } catch { }
                try { reader?.Dispose(); } catch { }
                lock (_preloadLock)
                {
                    if (gen == _preloadGen)
                    {
                        _preloadPreparingKey = null;
                        _preloadFailedKey = key;
                        _preloadFailedAt = DateTime.UtcNow;
                    }
                }
                return;
            }
            lock (_preloadLock)
            {
                if (gen == _preloadGen && _preloadPreparingKey == key)
                {
                    _preloadedDeck = deck;
                    _preloadPreparingKey = null;
                    return;
                }
            }
            // 預備期間下一首變咗/切咗歌：過期 deck 直接釋放，唔播錯歌。
            DisposePreparedDeck(deck);
        });
    }

    // 失效現有預載（切歌/停播/設定關閉/下一首變咗）：世代遞增令
    // 背景預備緊嗰副完成時自己釋放，已預備好嘅即刻背景釋放。
    private void InvalidateGaplessPreload()
    {
        PreparedDeck? deck;
        lock (_preloadLock)
        {
            if (_preloadedDeck == null && _preloadPreparingKey == null)
                return;
            _preloadGen++;
            deck = _preloadedDeck;
            _preloadedDeck = null;
            _preloadPreparingKey = null;
        }
        DisposePreparedDeck(deck);
    }

    // 結尾換入嗰陣拎預載 deck：身份對唔上（下一首/起點/裝置變咗）
    // 當冇預載，呼叫方 fallback 同步砌，唔好播錯歌/錯裝置。
    private PreparedDeck? TakePreloadedDeck(Track next)
    {
        var want = new PreloadKey(_current!, next,
            next.CueStartSecs ?? 0, ClampedOutputDevice());
        lock (_preloadLock)
        {
            if (_preloadedDeck == null) return null;
            if (_preloadedDeck.Key == want)
            {
                var deck = _preloadedDeck;
                _preloadedDeck = null;
                return deck;
            }
        }
        InvalidateGaplessPreload();
        return null;
    }

    // 下一首預載緊未好：seek 入觸發窗嗰陣俾佢少少時間完成，
    // 好過即刻 fallback 同步砌阻塞 UI（呼叫方有剩餘時間下限，
    // 唔會等到歌完都未換）。
    private bool IsPreparingPreloadFor(Track next)
    {
        lock (_preloadLock)
            return _preloadPreparingKey is { } key
                && key.For == _current && key.Next == next;
    }

    private static void DisposePreparedDeck(PreparedDeck? deck)
    {
        if (deck == null) return;
        // WaveOut Stop/Dispose 等播放線程收尾，唔好喺 UI 線程做。
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try { deck.Output.Stop(); } catch { }
            try { deck.Output.Dispose(); } catch { }
            try { deck.Reader.Dispose(); } catch { }
        });
    }
}

// 預填包裝：建構時（背景線程）先讀頭 N 秒樣本入記憶體，之後
// Read 先出預填、再接返來源。換入播放嗰陣 WaveOut Init/Play 拉
// 緩衝唔使等解碼器開工。只預填短短一段，唔成首歌入記憶體。
public sealed class PrefillSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly float[] _pre;
    private readonly int _preCount;
    private int _prePos;

    public PrefillSampleProvider(ISampleProvider source, double seconds)
    {
        _source = source;
        int channels = Math.Max(1, source.WaveFormat.Channels);
        int frames = (int)(source.WaveFormat.SampleRate * seconds);
        _pre = new float[frames * channels];
        int read = 0;
        while (read < _pre.Length)
        {
            int n = source.Read(_pre, read, _pre.Length - read);
            if (n <= 0) break;
            read += n;
        }
        _preCount = read;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        int done = 0;
        if (_prePos < _preCount)
        {
            int n = Math.Min(count, _preCount - _prePos);
            // 唔可以用 Array.Copy 寫入 buffer：WaveOut 經 NAudio
            // SampleToWaveProvider 傳落嚟嘅 float[] 其實係 WaveBuffer
            // 將 byte[] 扮成 float[]（runtime 型別係 byte[]），
            // Array.Copy(float[] -> byte[]) 即拋
            // ArrayTypeMismatchException，預載 deck 一換入就播放
            // 中斷（之後靠重試正常管線先播到，聽落就係無縫跳歌/
            // 淡入淡出 cut 尾）。逐個 index 寫先係 WaveBuffer 容許
            // 嘅用法。所有 provider 寫 caller buffer 都要跟呢條。
            for (int i = 0; i < n; i++)
                buffer[offset + i] = _pre[_prePos + i];
            _prePos += n;
            done = n;
            if (done >= count) return done;
        }
        return done + _source.Read(buffer, offset + done, count - done);
    }
}
