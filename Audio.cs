using NAudio.Dsp;
using NAudio.Wave;

namespace MusicPlayerNative;

// 音訊設定：預設全部關（跟舊版手動開習慣），存自己 settings.ini。
public static class AudioSettings
{
    public static readonly int[] EqFreqs = { 31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 };

    public static bool EqEnabled => AppSettings.Get("eqEnabled") == "1";
    public static bool Gapless => AppSettings.Get("gapless") == "1";
    public static bool Normalize => AppSettings.Get("normalize") == "1";
    public static double CrossfadeSecs => Math.Clamp(AppSettings.GetDouble("crossfadeSecs", 0), 0, 12);
    public static int OutputDevice => (int)AppSettings.GetDouble("outputDevice", -1);

    public static double[] EqGains()
    {
        var gains = new double[EqFreqs.Length];
        for (int i = 0; i < gains.Length; i++)
            gains[i] = Math.Clamp(AppSettings.GetDouble($"eq{i}", 0), -12, 12);
        return gains;
    }
}

// 十段 EQ：每段每聲道一個 peaking biquad，增益可即時更新。
public sealed class EqSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly BiQuadFilter[,] _filters;
    private readonly int _channels;
    private bool _enabled;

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
        _enabled = enabled;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public void Update(double[] gains, bool enabled)
    {
        _enabled = enabled;
        for (int b = 0; b < AudioSettings.EqFreqs.Length; b++)
            for (int c = 0; c < _channels; c++)
                _filters[b, c].SetPeakingEq(
                    WaveFormat.SampleRate, AudioSettings.EqFreqs[b], 1.0f,
                    (float)gains[b]);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int read = _source.Read(buffer, offset, count);
        if (!_enabled) return read;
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
