using NAudio.Dsp;
using NAudio.Wave;

namespace MusicPlayerNative;

// 音訊設定：預設全部關（跟舊版手動開習慣），存自己 settings.ini。
public static class AudioSettings
{
    public static readonly int[] EqFreqs = { 31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 };

    // 快取：計時器每 100ms 同滑桿拖動都讀設定，舊版每次入 AppSettings
    // 鎖+字典+字串解析。設定寫入時 AppSettings 版本遞增，快取自動失效。
    private static int _cachedVersion = -1;
    private static bool _eqEnabled, _gapless, _normalize;
    private static double _crossfadeSecs;
    private static int _outputDevice;
    private static double[] _eqGains = new double[EqFreqs.Length];

    private static readonly object _freshLock = new();

    private static void EnsureFresh()
    {
        // UI/背景預載/計時器都會讀：冇鎖嗰陣兩個線程同時刷新，
        // 讀者可能見到半新半舊（EQ 增益新、裝置舊）。
        if (AppSettings.Version == Volatile.Read(ref _cachedVersion)) return;
        lock (_freshLock)
        {
        int v = AppSettings.Version;
        if (v == _cachedVersion) return;
        _eqEnabled = AppSettings.Get("eqEnabled") == "1";
        _gapless = AppSettings.Get("gapless") == "1";
        _normalize = AppSettings.Get("normalize") == "1";
        _crossfadeSecs = Math.Clamp(AppSettings.GetDouble("crossfadeSecs", 0), 0, 12);
        _outputDevice = (int)AppSettings.GetDouble("outputDevice", -1);
        var gains = new double[EqFreqs.Length];
        for (int i = 0; i < gains.Length; i++)
            gains[i] = Math.Clamp(AppSettings.GetDouble($"eq{i}", 0), -12, 12);
        _eqGains = gains;
        Volatile.Write(ref _cachedVersion, v); // 填完先標記，免背景讀到半新值
        }
    }

    public static bool EqEnabled { get { EnsureFresh(); return _eqEnabled; } }
    public static bool Gapless { get { EnsureFresh(); return _gapless; } }
    public static bool Normalize { get { EnsureFresh(); return _normalize; } }
    public static double CrossfadeSecs { get { EnsureFresh(); return _crossfadeSecs; } }
    public static int OutputDevice { get { EnsureFresh(); return _outputDevice; } }
    public static double[] EqGains() { EnsureFresh(); return _eqGains; }
}

// 每副 deck 自己嘅淡入淡出增益（sample 級）：唔好用
// WaveOutEvent.Volume 做 crossfade——嗰個係 waveOutSetVolume，
// 同一程序兩副 WaveOut 共用同一個 Windows 音訊工作階段音量，
// UpdateFade 先寫舊 deck 再寫新 deck，後寫嗰個覆寫晒，兩首歌
// 一齊跟新歌條 ramp 行，舊歌尾巴一開始就俾壓到近乎冇聲，
// 聽落就係淡入淡出唔 work（淨係音量跌一跌再升返）。
// 用戶音量照舊行裝置音量（兩副 deck 共用啱啱好），呢度淨係
// 乘淡入淡出比例。Gain 由 UI 線程寫、播放線程讀，volatile。
//
// ramp 本身行 sample 級（播放線程 Read 入面逐幀推進），唔靠
// UI 計時器逐 tick 寫增益：舊版 UpdateFade 用牆鐘計進度，
// 換入嗰下 UI 線程做封面/歌詞/佇列等工作塞一塞，增益就停喺
// 起點（舊歌全音量、新歌冇聲照行），塞完進度即刻跳到尾，
// StopFadingDeck 硬停舊 deck、新歌增益跳返 1——聽落就係
// 「唔係 fade in/fade out，就咁 cut 咗幾秒跳下一首」。
// sample 級 ramp 跟實際生成嘅樣本行，UI 塞幾耐都唔影響
// 淡入淡出形狀，舊 deck 停嗰陣增益已經係 0，唔會硬切尾巴。
public sealed class FadeGainSampleProvider : ISampleProvider
{
    private ISampleProvider _source;
    private float _gain = 1f;
    // ramp 狀態：UI 線程 StartFade 設定、播放線程 Read 推進。
    // _fadeActive 最後先寫（volatile），播放線程見到 active
    // 嗰陣其他欄位已經定好。
    private volatile bool _fadeActive;
    private volatile int _fadeGen;
    private bool _fadeIn;
    private long _fadeTotalFrames;
    private long _fadeDoneFrames;

    public FadeGainSampleProvider(ISampleProvider source) => _source = source;

    // seek 重 Init 嗰陣換返做音訊鏈頭（預載 deck 原本包住
    // Prefill，seek 唔可以再經預填舊樣本）。
    public ISampleProvider Source
    {
        get => _source;
        set => _source = value;
    }

    // 直接定增益（暫停/seek/手動切歌還原全音量嗰啲路）：
    // 同時取消進行中嘅 ramp，唔好之後俾 ramp 覆寫返。
    public float Gain
    {
        get => Volatile.Read(ref _gain);
        set
        {
            _fadeGen++;
            _fadeActive = false;
            Volatile.Write(ref _gain, Math.Clamp(value, 0f, 1f));
        }
    }

    // ramp 行完未（舊 deck 可以安全停未）：冇 ramp 行緊都算完。
    public bool FadeComplete => !_fadeActive;

    // 開始 Spotify 式平滑 ramp：fadeIn 由 0 上去 1、fadeOut
    // 由 1 落去 0，兩邊一升一跌而且增益加埋恆等 1，時長係
    // 輸出秒數（牆鐘，變速已由呼叫方除速度換算）。逐幀喺
    // Read 入面推進，唔經 UI 線程。
    //
    // Curve 研究後唔用純直線，亦唔返去等功率：
    // - 等功率 sin/cos 新歌一入升得太快（10% 已 0.156、25%
    //   已 0.383），舊歌嗰陣仲貼住全音量（0.988／0.924），
    //   聽落兩首一齊大聲疊住脹，新歌似突然插入嚟。
    // - 純直線 p／1-p 雖然係 Spotify 嗰種一升一跌、中間各
    //   一半輕輕沉一沉，但斜率喺開始同結束會由 0 突然跳去
    //   1/時長、再突然停，長淡入淡出容易聽到「有人開始擰
    //   音量掣」同尾段收得唔自然；人耳對音量又係對數感受，
    //   直線尾段跌落靜音嗰下尤其明顯。
    // - 而家用 raised-cosine（Hann）S 曲線做互補 pair：
    //   淡入 0.5(1-cos(pi p))、淡出 1-淡入。頭尾斜率都係
    //   0，慢慢起、慢慢收；中間斜率最高約 1.57/時長，換歌
    //   主要喺中段完成。10%／25%／50% 新歌增益約
    //   0.024／0.146／0.500，舊歌約 0.976／0.854／0.500，
    //   保留 Spotify 式中間輕沉同慢慢換過去，唔好「修正」
    //   返做等功率令兩首同時太響。
    public void StartFade(bool fadeIn, double durationSecs)
    {
        int sampleRate = Math.Max(1, _source.WaveFormat.SampleRate);
        _fadeGen++;
        _fadeIn = fadeIn;
        _fadeTotalFrames = Math.Max(1,
            (long)Math.Round(Math.Max(0.01, durationSecs) * sampleRate));
        _fadeDoneFrames = 0;
        Volatile.Write(ref _gain, fadeIn ? 0f : 1f);
        _fadeActive = true;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    // Raised-cosine S 曲線：進度 p（0–1）嗰陣淡入係
    // 0.5(1-cos(pi p))、淡出係佢嘅互補，兩邊加埋永遠係 1，
    // 頭尾斜率為 0 所以入場同收尾都 smooth。唔好改返純直線
    // （頭尾斜率突然跳）或者 sin/cos 等功率（新歌入得太快、
    // 兩首同時太響），原因見 StartFade 上面。
    private float FadeGainAt(double p)
    {
        double smooth = 0.5 * (1.0 - Math.Cos(Math.PI * p));
        return _fadeIn ? (float)smooth : (float)(1.0 - smooth);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);
        if (read <= 0) return read;
        if (!_fadeActive)
        {
            float gain = Gain;
            if (gain >= 0.999f) return read;
            if (gain <= 0.0001f)
            {
                // 逐個 index 清零，唔好 Array.Clear(buffer)：caller
                // buffer 可能係 NAudio WaveBuffer 將 byte[] 扮成
                // float[]，Array.Clear 按 byte 計 index/length，
                // 只清到四分一又清錯位，增益 0 都會漏聲。
                for (int i = 0; i < read; i++)
                    buffer[offset + i] = 0f;
                return read;
            }
            for (int i = 0; i < read; i++) buffer[offset + i] *= gain;
            return read;
        }
        int channels = Math.Max(1, WaveFormat.Channels);
        int frames = read / channels;
        long total = Math.Max(1, _fadeTotalFrames);
        int gen = _fadeGen;
        for (int f = 0; f < frames; f++)
        {
            // ramp 中途俾 UI 取消/重起（暫停/seek/手動切歌）：
            // 剩低幀跟返而家嘅 Gain，唔好用舊 ramp 覆寫終點。
            if (_fadeGen != gen)
            {
                float g = Gain;
                if (g < 0.999f)
                    for (int i = offset + f * channels;
                         i < offset + read; i++)
                        buffer[i] *= g;
                return read;
            }
            double p = Math.Clamp(
                (double)_fadeDoneFrames / total, 0, 1);
            float gain = FadeGainAt(p);
            int idx = offset + f * channels;
            for (int c = 0; c < channels; c++)
                buffer[idx + c] *= gain;
            _fadeDoneFrames++;
            if (_fadeDoneFrames >= total)
            {
                // ramp 完：定死終點增益，之後行返直通/靜音快路。
                // buffer 尾段仲有幀嘅話用終點增益乘埋，唔好漏。
                float endGain = _fadeIn ? 1f : 0f;
                Volatile.Write(ref _gain, endGain);
                _fadeActive = false;
                if (endGain < 0.999f)
                    for (int i = idx + channels; i < offset + read; i++)
                        buffer[i] *= endGain;
                break;
            }
        }
        // read 唔係整幀倍數嗰陣尾段散樣本用目前 ramp 增益乘埋，
        // 唔好漏咗全音量出街。
        int leftover = offset + frames * channels;
        if (_fadeActive && leftover < offset + read)
        {
            double p = Math.Clamp((double)_fadeDoneFrames / total, 0, 1);
            float gain = FadeGainAt(p);
            for (int i = leftover; i < offset + read; i++)
                buffer[i] *= gain;
        }
        return read;
    }
}

// 十段 EQ：每段每聲道一個 peaking biquad，增益可即時更新。
public sealed class EqSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly BiQuadFilter[,] _filters;
    private readonly int _channels;
    // 係數快照：UI 線程 Update 只換 volatile 引用，真正
    // SetPeakingEq 喺播放線程 Read 入面做，唔同 Transform
    // 跨線程同時掂同一個 filter 嘅係數+狀態。
    private sealed record EqSnapshot(double[] Gains, bool Enabled);
    private EqSnapshot _pending;
    private EqSnapshot _applied;

    public EqSampleProvider(ISampleProvider source, double[] gains, bool enabled)
    {
        _source = source;
        _channels = Math.Max(1, source.WaveFormat.Channels);
        _filters = new BiQuadFilter[AudioSettings.EqFreqs.Length, _channels];
        for (int b = 0; b < AudioSettings.EqFreqs.Length; b++)
            for (int c = 0; c < _channels; c++)
                _filters[b, c] = BiQuadFilter.PeakingEQ(
                    source.WaveFormat.SampleRate, AudioSettings.EqFreqs[b], 1.0f,
                    (float)gains[b]);
        _pending = _applied = new EqSnapshot(
            (double[])gains.Clone(), enabled);
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public void Update(double[] gains, bool enabled)
        => Volatile.Write(ref _pending,
            new EqSnapshot((double[])gains.Clone(), enabled));

    public int Read(float[] buffer, int offset, int count)
    {
        var pending = Volatile.Read(ref _pending);
        if (!ReferenceEquals(pending, _applied))
        {
            _applied = pending;
            for (int b = 0; b < AudioSettings.EqFreqs.Length; b++)
                for (int c = 0; c < _channels; c++)
                    _filters[b, c].SetPeakingEq(
                        WaveFormat.SampleRate, AudioSettings.EqFreqs[b], 1.0f,
                        (float)pending.Gains[b]);
        }
        int read = _source.Read(buffer, offset, count);
        if (!_applied.Enabled) return read;
        for (int i = 0; i < read; i++)
        {
            int ch = i % _channels;
            float v = buffer[offset + i];
            for (int b = 0; b < AudioSettings.EqFreqs.Length; b++)
                v = _filters[b, ch].Transform(v);
            buffer[offset + i] = v;
        }
        return read;
    }
}

// 音量正常化：即時 RMS 增益騎乘（唔係預掃 ReplayGain），
// 目標約 -15dBFS RMS，增益平滑變化並夾喺 0.4–2.5 倍，軟削波防爆音。
public sealed class NormalizeSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private float _gain = 1f;
    private bool _enabled;

    public NormalizeSampleProvider(ISampleProvider source, bool enabled)
    {
        _source = source;
        _enabled = enabled;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;
    public void SetEnabled(bool enabled) => _enabled = enabled;

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);
        if (!_enabled || read == 0) return read;
        double sum = 0;
        for (int i = 0; i < read; i++) sum += (double)buffer[offset + i] * buffer[offset + i];
        double rms = Math.Sqrt(sum / read);
        if (rms > 0.001)
        {
            float target = (float)Math.Clamp(0.18 / rms, 0.4, 2.5);
            // 快降慢升，免 pumping
            float coeff = target < _gain ? 0.25f : 0.02f;
            _gain += (target - _gain) * coeff;
        }
        for (int i = 0; i < read; i++)
        {
            float v = buffer[offset + i] * _gain;
            buffer[offset + i] = Math.Clamp(v, -0.99f, 0.99f);
        }
        return read;
    }
}

// 視覺效果音訊抽頭：包住音訊鏈尾，計 32 頻帶能量+總電平，
// 唔改音訊本身。頻帶用分段 RMS 近似（低頻段窄、高頻段闊）。
public static class AudioTap
{
    public static readonly float[] Bands = new float[32];
    public static float Level;
    // 頻譜/視覺效果冇顯示就直通，唔好每 buffer 白計 32 頻帶
    public static volatile bool Enabled;
}

public sealed class TapSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    public TapSampleProvider(ISampleProvider source) => _source = source;
    public WaveFormat WaveFormat => _source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);
        if (read <= 0 || !AudioTap.Enabled) return read;
        int channels = Math.Max(1, WaveFormat.Channels);
        double total = 0;
        for (int b = 0; b < AudioTap.Bands.Length; b++)
        {
            int start = (int)(read * Math.Pow(b / 32.0, 1.6));
            int end = Math.Max(start + channels,
                (int)(read * Math.Pow((b + 1) / 32.0, 1.6)));
            end = Math.Min(end, read);
            double sum = 0;
            int n = 0;
            for (int i = start; i < end; i += channels)
            {
                sum += (double)buffer[offset + i] * buffer[offset + i];
                n++;
            }
            float rms = n > 0 ? (float)Math.Sqrt(sum / n) : 0;
            // 平滑：快升慢跌
            AudioTap.Bands[b] = rms > AudioTap.Bands[b]
                ? rms : AudioTap.Bands[b] * 0.82f + rms * 0.18f;
            total += rms;
        }
        AudioTap.Level = (float)(total / AudioTap.Bands.Length);
        return read;
    }
}
