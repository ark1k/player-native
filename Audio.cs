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
public sealed class FadeGainSampleProvider : ISampleProvider
{
    private ISampleProvider _source;
    private float _gain = 1f;

    public FadeGainSampleProvider(ISampleProvider source) => _source = source;

    // seek 重 Init 嗰陣換返做音訊鏈頭（預載 deck 原本包住
    // Prefill，seek 唔可以再經預填舊樣本）。
    public ISampleProvider Source
    {
        get => _source;
        set => _source = value;
    }

    public float Gain
    {
        get => Volatile.Read(ref _gain);
        set => Volatile.Write(ref _gain, Math.Clamp(value, 0f, 1f));
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);
        float gain = Gain;
        if (read <= 0 || gain >= 0.999f) return read;
        if (gain <= 0.0001f)
        {
            Array.Clear(buffer, offset, read);
            return read;
        }
        for (int i = 0; i < read; i++) buffer[offset + i] *= gain;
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
