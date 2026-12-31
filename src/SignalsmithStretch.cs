using System.Runtime.InteropServices;
using NAudio.Wave;

namespace MusicPlayerNative;

// 保持音高變速：Signalsmith Stretch（MIT，版權聲明見
// THIRD-PARTY-NOTICES.txt，repo 同安裝檔各一份，畫面唔顯示）。
// Native DLL 由 GitHub Actions 編譯跟安裝檔打包；載入唔到
// （DLL 缺失/架構唔啱）就退返 TDHS 拼接，唔 crash、唔靜音。
// TDHS 保留做後備，唔刪。
public sealed class TimeStretchSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly TdhsTimeStretchSampleProvider? _fallback;
    private IntPtr _handle;
    private bool _nativeOk;
    private bool _engaged;
    private bool _eof;
    private bool _finished;
    private float _tempo = 1f;
    private double _startOffsetSecs;
    private long _inputFramesTotal;
    private long _fedFrames;
    private long _droppedFrames;
    private double _posEstimate;
    private int _latencyFrames;
    private float[] _inBuf = new float[8192];
    private float[] _outBuf = new float[8192];
    private float[] _queue = new float[16384];
    private int _queueHead;
    private int _queueCount;

    [DllImport("signalsmith_bridge.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ss_create(int channels, float sampleRate);
    [DllImport("signalsmith_bridge.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void ss_destroy(IntPtr handle);
    [DllImport("signalsmith_bridge.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void ss_reset(IntPtr handle);
    [DllImport("signalsmith_bridge.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ss_input_latency(IntPtr handle);
    [DllImport("signalsmith_bridge.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ss_process(IntPtr handle, float[] input,
        int inputFrames, float[] output, int outputFrames);

    public TimeStretchSampleProvider(ISampleProvider source, double tempo = 1.0)
    {
        _source = source;
        _channels = Math.Max(1, source.WaveFormat.Channels);
        Tempo = tempo;
        try
        {
            _handle = ss_create(_channels, source.WaveFormat.SampleRate);
            if (_handle != IntPtr.Zero)
            {
                _latencyFrames = ss_input_latency(_handle);
                _nativeOk = true;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException
            or BadImageFormatException or EntryPointNotFoundException)
        {
            _nativeOk = false;
        }
        if (!_nativeOk)
        {
            _fallback = new TdhsTimeStretchSampleProvider(source, tempo);
        }
    }

    public WaveFormat WaveFormat => _source.WaveFormat;
    public int LatencyFrames => _fallback != null
        ? _fallback.LatencyFrames
        : _engaged ? _latencyFrames : 0;

    public double Tempo
    {
        get => Volatile.Read(ref _tempo);
        set
        {
            Volatile.Write(ref _tempo, (float)Math.Clamp(value, 0.5, 2.0));
            if (_fallback != null) _fallback.Tempo = value;
        }
    }

    // 來源位置估計：逐幀推進，扣 native 延遲，歌詞/進度先對得準。
    public double SourcePositionSeconds => _fallback != null
        ? _fallback.SourcePositionSeconds
        : _startOffsetSecs + (!_engaged
            ? Interlocked.Read(ref _inputFramesTotal)
                / (double)WaveFormat.SampleRate
            : Math.Max(0, _droppedFrames + Volatile.Read(ref _posEstimate)
                - _latencyFrames) / WaveFormat.SampleRate);

    public void Reset(double startOffsetSecs = 0)
    {
        if (_fallback != null) { _fallback.Reset(startOffsetSecs); return; }
        try { ss_reset(_handle); } catch { /* 後備路徑唔 crash */ }
        _engaged = false;
        _eof = false;
        _finished = false;
        _inputFramesTotal = 0;
        _fedFrames = 0;
        _droppedFrames = 0;
        _posEstimate = 0;
        _queueHead = 0;
        _queueCount = 0;
        _startOffsetSecs = Math.Max(0, startOffsetSecs);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        if (_fallback != null) return _fallback.Read(buffer, offset, count);
        int framesWanted = count / _channels;
        if (!_engaged && Tempo == 1.0)
        {
            int direct = _source.Read(buffer, offset, framesWanted * _channels);
            _inputFramesTotal += direct / _channels;
            return direct;
        }
        if (!_engaged)
        {
            _droppedFrames = _inputFramesTotal;
            _posEstimate = 0;
            _engaged = true;
        }
        while (_queueCount < framesWanted && !_finished)
            GenerateStep();
        int frames = Math.Min(framesWanted, _queueCount);
        if (frames > 0)
        {
            // 逐個 index 寫，唔好 Array.Copy 入 caller buffer
            // （NAudio WaveBuffer byte[] 扮 float[] 舊坑）。
            int copyCount = frames * _channels;
            int copyFrom = _queueHead * _channels;
            for (int i = 0; i < copyCount; i++)
                buffer[offset + i] = _queue[copyFrom + i];
            _queueHead += frames;
            _queueCount -= frames;
            if (_queueCount == 0) _queueHead = 0;
            Volatile.Write(ref _posEstimate, Math.Min(_fedFrames,
                Volatile.Read(ref _posEstimate) + frames * Tempo));
        }
        return frames * _channels;
    }

    private void GenerateStep()
    {
        const int outChunk = 1024;
        // EOF 後餵零 flush 尾巴（延遲咁多），餵夠先 finished。
        if (_eof && _fedFrames >= _inputFramesTotal - _droppedFrames
            + _latencyFrames + outChunk)
        {
            _finished = true;
            return;
        }
        int inNeeded = Math.Max(1, (int)Math.Round(outChunk * Tempo));
        Ensure(ref _inBuf, inNeeded * _channels);
        Ensure(ref _outBuf, outChunk * _channels);
        int filled = 0;
        while (filled < inNeeded && !_eof)
        {
            int read = _source.Read(_inBuf, filled * _channels,
                (inNeeded - filled) * _channels);
            int frames = read / _channels;
            if (frames <= 0) { _eof = true; break; }
            filled += frames;
            _inputFramesTotal += frames;
        }
        if (filled < inNeeded)
            Array.Clear(_inBuf, filled * _channels,
                (inNeeded - filled) * _channels);
        int ok;
        try
        {
            ok = ss_process(_handle, _inBuf, inNeeded, _outBuf, outChunk);
        }
        catch
        {
            ok = 0;
        }
        if (ok == 0)
        {
            // Native 中途失敗：停生成，唔 crash；上層當歌尾切歌。
            _finished = true;
            return;
        }
        _fedFrames += inNeeded;
        Enqueue(_outBuf, outChunk);
    }

    private void Enqueue(float[] frames, int frameCount)
    {
        if ((_queueHead + _queueCount + frameCount) * _channels > _queue.Length)
        {
            if (_queueHead > 0)
            {
                Array.Copy(_queue, _queueHead * _channels, _queue, 0,
                    _queueCount * _channels);
                _queueHead = 0;
            }
            if ((_queueCount + frameCount) * _channels > _queue.Length)
                Array.Resize(ref _queue, Math.Max(_queue.Length * 2,
                    (_queueCount + frameCount) * _channels));
        }
        Array.Copy(frames, 0, _queue, (_queueHead + _queueCount) * _channels,
            frameCount * _channels);
        _queueCount += frameCount;
    }

    private static void Ensure(ref float[] buf, int needed)
    {
        if (buf.Length < needed) Array.Resize(ref buf, needed * 2);
    }
}
