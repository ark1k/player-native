using System.IO;
using System.Security.Cryptography;
using NAudio.Wave;

namespace MusicPlayerNative;

// 音效擴充（後台批次，未接 UI）：全部 ISampleProvider，沿用 Audio.cs 慣例
// （建構傳 source、WaveFormat 跟 source、參數可即時改、Read 喺音訊線程）。
//
// 建議接法（唔改現有次序，插入兩段）：
//   ISampleProvider chain = _reader.ToSampleProvider();
//   _fxFront = new AudioFxFrontEnd(chain);              // 略過結尾靜音 -> 時間伸縮 -> resample
//   _norm = new NormalizeSampleProvider(_fxFront, ...); // 現有
//   _eq   = new EqSampleProvider(_norm, ...);           // 現有
//   _fxBack = new AudioFxBackEnd(_eq);                  // 混響 -> limiter
//   _output.Init(new TapSampleProvider(_fxBack));       // 現有
//
// 重要：原地 seek 重用同一條鏈時，必須呼叫 _fxFront.Reset(目標秒數) 同
// _fxBack.Reset()，否則變速/時間伸縮緩衝入面嘅舊樣本會播出嚟（跳錯位）。
// 變速後 reader.CurrentTime 係「已解碼位置」唔係「聽緊位置」，進度顯示
// 用 _fxFront.SourcePositionSeconds：已轉換成輸出樣本嘅來源位置（音樂
// 秒數，keepPitch/移調都已換算返，近似誤差約一個時間伸縮段長）。聽緊
// 位置再扣輸出緩衝（DesiredLatency × EffectiveSpeed 嘅音樂秒數）；
// 剩餘牆鐘時間 =（總長 - 聽緊位置）/ EffectiveSpeed。

// 播放速度（resample 式）：線性時間軸重採樣，速度快音高跟住升、慢跟住跌
// （黑膠式）。Catmull-Rom 三次插值，音質好過線性；但冇抗混疊低通，
// 速度 >1 時高頻會有輕微混疊，建議範圍 0.5–2.0（硬夾 0.25–4.0）。
// 速度即時改、位置連續，唔會有爆音；=1 時插值點正中樣本，位元精確直通。
public sealed class SpeedSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private float[] _in = new float[16384];
    private int _inFrames;
    private double _pos;              // 下一個輸出幀對應嘅輸入幀位置
    private bool _eof;
    private float _speed = 1f;
    private double _sourcePosTotal;   // 已消耗輸入幀（含 Reset 起點偏移）
    private double _resetBaseFrames;  // Reset 時 _sourcePosTotal 嘅值
    private long _outputFrames;

    public SpeedSampleProvider(ISampleProvider source, double speed = 1.0)
    {
        _source = source;
        _channels = Math.Max(1, source.WaveFormat.Channels);
        Speed = speed;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public double Speed
    {
        get => Volatile.Read(ref _speed);
        set => Volatile.Write(ref _speed, (float)Math.Clamp(value, 0.25, 4.0));
    }

    // 已消耗輸入位置（秒，含 Reset 起點偏移）。
    public double SourcePositionSeconds =>
        Volatile.Read(ref _sourcePosTotal) / WaveFormat.SampleRate;
    // Reset 之後消耗咗幾多輸入秒數（唔含起點偏移）：前置段換算
    // 移調倍率嗰陣用，起點唔會俾倍率放大/縮細。
    public double ConsumedSecondsSinceReset =>
        (Volatile.Read(ref _sourcePosTotal)
            - Volatile.Read(ref _resetBaseFrames)) / WaveFormat.SampleRate;
    public long OutputFrames => Interlocked.Read(ref _outputFrames);

    // seek / 切歌重用同一條鏈時呼叫，清走緩衝舊樣本。
    public void Reset(double sourceStartSecs = 0)
    {
        _inFrames = 0;
        _pos = 0;
        _eof = false;
        _outputFrames = 0;
        double baseFrames = sourceStartSecs * WaveFormat.SampleRate;
        Volatile.Write(ref _resetBaseFrames, baseFrames);
        Volatile.Write(ref _sourcePosTotal, baseFrames);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        // 速度=1 且緩衝未用過：直通解碼器，唔逐幀插值。
        // 改過速度返 1 嗰陣緩衝有舊樣本，照舊路行到 Reset 先直通。
        if (Speed == 1.0 && _inFrames == 0)
        {
            int direct = _source.Read(buffer, offset, count);
            int frames = direct / _channels;
            _outputFrames += frames;
            Volatile.Write(ref _sourcePosTotal,
                Volatile.Read(ref _sourcePosTotal) + frames);
            return direct;
        }
        int framesWanted = count / _channels;
        int produced = 0;
        double stepTotal = 0;
        while (produced < framesWanted)
        {
            // 三次插值要 pos-1 .. pos+2 四幀
            while (!_eof && _pos + 2 >= _inFrames)
                if (!Fill()) break;
            if (_inFrames == 0 || _pos >= _inFrames) break; // EOF 播完
            int i1 = (int)Math.Floor(_pos);
            float frac = (float)(_pos - i1);
            int outIdx = offset + produced * _channels;
            for (int c = 0; c < _channels; c++)
            {
                float p0 = Sample(i1 - 1, c), p1 = Sample(i1, c);
                float p2 = Sample(i1 + 1, c), p3 = Sample(i1 + 2, c);
                // Catmull-Rom
                buffer[outIdx + c] = 0.5f * (2f * p1
                    + (-p0 + p2) * frac
                    + (2f * p0 - 5f * p1 + 4f * p2 - p3) * frac * frac
                    + (-p0 + 3f * p1 - 3f * p2 + p3) * frac * frac * frac);
            }
            produced++;
            double step = Speed;
            _pos += step;
            stepTotal += step;
            _outputFrames++;
            if (_pos > 8192) Shift();
        }
        if (stepTotal != 0)
            Volatile.Write(ref _sourcePosTotal,
                Volatile.Read(ref _sourcePosTotal) + stepTotal);
        return produced * _channels;
    }

    private float Sample(int frame, int ch)
    {
        frame = Math.Clamp(frame, 0, _inFrames - 1);
        return _in[frame * _channels + ch];
    }

    private bool Fill()
    {
        const int chunkFrames = 4096;
        if ((_inFrames + chunkFrames) * _channels > _in.Length)
            Array.Resize(ref _in,
                Math.Max(_in.Length * 2, (_inFrames + chunkFrames) * _channels));
        int read = _source.Read(_in, _inFrames * _channels, chunkFrames * _channels);
        int frames = read / _channels;
        if (frames <= 0) { _eof = true; return false; }
        _inFrames += frames;
        return true;
    }

    private void Shift()
    {
        int drop = (int)_pos - 1;
        if (drop <= 0) return;
        Array.Copy(_in, drop * _channels, _in, 0, (_inFrames - drop) * _channels);
        _inFrames -= drop;
        _pos -= drop;
    }
}

// 保持音高變速（TDHS 拼接時間伸縮，SoundTouch 類做法）：
// Tempo >1 播快啲但音高不變，<1 慢啲。每段輸出約 70ms
// （3072 幀 @44.1/48k），段首約 12ms 同上一段自然延續做
// 波形對齊搜尋（±768 幀正規化互相關）加 raised-cosine
// 交叉淡化，其餘原樣複製，唔逐窗 overlap-add。
// 點解唔再用舊 WSOLA OLA（窗 2048、hop 512、搜尋 ±256）：
// 每個樣本都係四個錯位窗疊加，複音音樂互相抵消，模擬穩態
// 和弦 1.5 倍 RMS 跌約三成、諧波能量佔比得約 0.36，聽落
// 拖泥帶水似 lag；搜尋範圍仲要啱啱等於 1.5 倍嘅名義偏移，
// 揀位成日撞邊界跳動。TDHS 模擬同條件 RMS 保留約 99%、
// 諧波佔比約 0.83，拼接位不連續度唔高過一般位置。
// 限制（講明）：
//  - 範圍夾 0.5–2.0；超出呢個範圍拼接偽影明顯。
//  - 拼接每約 70ms 一次，鼓擊可能俾人跳過/重覆一小段；
//    唔及 phase vocoder / Rubber Band 嗰類專業演算法。
//  - 延遲約一段（~70ms）。
//  - Tempo=1 且從未啟用過就直通零延遲；啟用過之後返 1.0
//    仍經拼接路（揀位等於自然延續，原樣輸出），Reset 後
//    先回復直通。建議開播前設定好。
public sealed class TimeStretchSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _seq;        // 每段輸出幀數（約 70ms）
    private readonly int _overlap;    // 段首交叉淡化幀數（約 12ms）
    private readonly int _search;     // 揀位搜尋 ±幀數
    private readonly int _compare;    // 波形比對幀數（= overlap）
    private readonly float[] _fade;   // raised-cosine 0→1
    private readonly float[] _seg;    // 一段輸出暫存
    private float[] _in = new float[65536];
    // 每幀能量前綴和（_energyPrefix[i] = 頭 i 幀能量總和）：
    // 搜尋比對嘅正規化分母用前綴和 O(1) 攞，唔使每個候選位
    // 重計兩段能量。FillUntil 追加、ShiftInput 後重建、Reset 歸零。
    private double[] _energyPrefix = new double[65537];
    private int _inFrames;
    private double _analysisPos;      // 下一段名義分析位置（相對 _in 起點）
    private double _prevChosen = -1;  // 上一段實際揀嘅位置
    private double _posEstimate;      // 已交出輸出對應來源位置（相對 _in 起點，
                                      // Read 逐幀推進，唔好一段段跳）
    private long _droppedFrames;
    private float[] _out = new float[16384];
    private int _outHead;             // 幀
    private int _outCount;            // 幀
    private bool _eof;
    private bool _finished;
    private bool _engaged;
    private long _inputFramesTotal;
    private long _generatedFrames;    // 已入隊輸出幀
    private float _tempo = 1f;
    private double _startOffsetSecs;  // Reset 起點（檔案絕對秒數）

    public TimeStretchSampleProvider(ISampleProvider source, double tempo = 1.0)
    {
        _source = source;
        _channels = Math.Max(1, source.WaveFormat.Channels);
        bool hiRate = source.WaveFormat.SampleRate >= 32000;
        _seq = hiRate ? 3072 : 1536;
        _overlap = hiRate ? 512 : 256;
        _search = hiRate ? 768 : 384;
        _compare = _overlap;
        _fade = new float[_overlap];
        for (int i = 0; i < _overlap; i++)
            _fade[i] = 0.5f - 0.5f * (float)Math.Cos(Math.PI * i / _overlap);
        _seg = new float[_seq * _channels];
        Tempo = tempo;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;
    public int LatencyFrames => _engaged ? _seq : 0;

    public double Tempo
    {
        get => Volatile.Read(ref _tempo);
        set => Volatile.Write(ref _tempo, (float)Math.Clamp(value, 0.5, 2.0));
    }

    // 近似來源位置（秒，含 Reset 起點）：已交出輸出對應嘅來源
    // 位置。直通（未啟用）就係已讀入幀數；啟用後用 Read 逐幀
    // 推進嘅估計（每交出一幀行 Tempo 幀來源），一段 70ms 唔會
    // 令進度/歌詞一段段跳。呼叫方再扣輸出緩衝延遲。
    public double SourcePositionSeconds => _startOffsetSecs + (!_engaged
        ? Interlocked.Read(ref _inputFramesTotal) / (double)WaveFormat.SampleRate
        : Math.Max(0, _droppedFrames + Volatile.Read(ref _posEstimate))
            / WaveFormat.SampleRate);

    public void Reset(double startOffsetSecs = 0)
    {
        _inFrames = 0;
        _analysisPos = 0;
        _prevChosen = -1;
        _posEstimate = 0;
        _droppedFrames = 0;
        _outHead = 0;
        _outCount = 0;
        _eof = false;
        _finished = false;
        _engaged = false;
        _inputFramesTotal = 0;
        _generatedFrames = 0;
        _startOffsetSecs = Math.Max(0, startOffsetSecs);
        _energyPrefix[0] = 0;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int framesWanted = count / _channels;
        if (!_engaged && Tempo == 1.0)
        {
            int direct = _source.Read(buffer, offset, framesWanted * _channels);
            _inputFramesTotal += direct / _channels;
            _generatedFrames += direct / _channels;
            return direct;
        }
        if (!_engaged)
        {
            // 中途由直通轉拼接路：輸入緩衝由而家嘅來源位置開始，
            // 之前直通已播嘅幀數要計入 dropped，位置先唔會跳返起點。
            _droppedFrames = _inputFramesTotal;
            _posEstimate = 0;
            _engaged = true;
        }
        while (_outCount < framesWanted && !_finished)
            GenerateStep();
        int frames = Math.Min(framesWanted, _outCount);
        if (frames > 0)
        {
            // 逐個 index 寫，唔好 Array.Copy 入 buffer：caller
            // buffer 可能係 NAudio WaveBuffer 將 byte[] 扮成
            // float[]，Array.Copy 會拋 ArrayTypeMismatchException
            // （見 GaplessPreload Prefill 註解）。保持音高變速
            // 一啟用就會中招播放中斷。
            int copyCount = frames * _channels;
            int copyFrom = _outHead * _channels;
            for (int i = 0; i < copyCount; i++)
                buffer[offset + i] = _out[copyFrom + i];
            _outHead += frames;
            _outCount -= frames;
            if (_outCount == 0) _outHead = 0;
            // 位置估計逐幀推進（唔好一段段跳），封頂喺已生成
            // 段尾，EOF 後唔好行過頭。
            double cap = _prevChosen >= 0 ? _prevChosen + _seq : 0;
            Volatile.Write(ref _posEstimate, Math.Min(cap,
                Volatile.Read(ref _posEstimate) + frames * Tempo));
        }
        return frames * _channels;
    }

    private void GenerateStep()
    {
        // EOF 且分析位置行過最後一幀輸入即 finished（回傳 0 俾上層
        // 切歌）。唔可以用「總輸出 = 總輸入/Tempo」判尾：中途改速
        // （尤其直通播咗一段先啟用、或者慢速）嗰陣總量公式會提早
        // 截尾或者生成一大段靜音尾唔肯停。分析位置跟實際消耗行，
        // 改速都啱。
        if (_eof && _droppedFrames + _analysisPos >= _inputFramesTotal)
        {
            _finished = true;
            return;
        }
        FillUntil((int)Math.Ceiling(_analysisPos) + _search + _seq);
        int chosen;
        int natural = -1;
        if (_prevChosen < 0)
        {
            chosen = 0;
        }
        else
        {
            // 自然延續 = 上一段揀位 + 一段長；喺名義位置 ±search
            // 搵同自然延續開頭最似嘅位做拼接點。粗到細兩段搜尋
            // （步距 2 粗搜、最佳位 ±1 細搜）加能量前綴和，運算
            // 約每秒一千萬次乘加，係舊 OLA 搜尋嘅一半左右，而且
            // 每約 70ms 先搜一次，唔係每 12ms。
            natural = (int)Math.Round(_prevChosen) + _seq;
            int nominal = (int)Math.Round(_analysisPos);
            if (Tempo == 1.0)
            {
                chosen = natural; // 原速：自然延續即原樣，唔使搜
                _analysisPos = natural; // 名義位置同步返，之後再變速搜尋唔偏
            }
            else
            {
                chosen = Math.Max(0, nominal);
                double best = double.NegativeInfinity;
                for (int d = -_search; d <= _search; d += 2)
                {
                    int cand = nominal + d;
                    if (cand < 0) continue;
                    double score = Similarity(natural, cand);
                    if (score > best) { best = score; chosen = cand; }
                }
                int coarseBest = chosen;
                for (int cand = coarseBest - 1; cand <= coarseBest + 1; cand += 2)
                {
                    if (cand < 0 || cand < nominal - _search
                        || cand > nominal + _search) continue;
                    double score = Similarity(natural, cand);
                    if (score > best) { best = score; chosen = cand; }
                }
            }
        }
        // 砌一段輸出：段首 overlap 幀自然延續淡出、揀位段淡入，
        // 其餘原樣複製。EOF 後補零，停唔停由上面分析位置判尾。
        Array.Clear(_seg);
        for (int i = 0; i < _seq; i++)
        {
            int o = i * _channels;
            if (natural >= 0 && i < _overlap)
            {
                float w = _fade[i];
                int nf = natural + i, cf = chosen + i;
                for (int c = 0; c < _channels; c++)
                {
                    float a = nf < _inFrames ? _in[nf * _channels + c] : 0f;
                    float b = cf < _inFrames ? _in[cf * _channels + c] : 0f;
                    _seg[o + c] = a * (1f - w) + b * w;
                }
            }
            else
            {
                int cf = chosen + i;
                if (cf >= _inFrames) break;
                int src = cf * _channels;
                for (int c = 0; c < _channels; c++)
                    _seg[o + c] = _in[src + c];
            }
        }
        Enqueue(_seg, _seq);
        _generatedFrames += _seq;
        _prevChosen = chosen;
        _analysisPos += _seq * Tempo;
        if (_analysisPos > 32768) ShiftInput();
    }

    private double Similarity(int aStart, int bStart)
    {
        // EOF 附近比對長度截到實際有嘅幀數，同舊版逐幀 break 一致。
        int len = Math.Min(_compare,
            Math.Min(_inFrames - aStart, _inFrames - bStart));
        if (len <= 0) return 0;
        // 能量由前綴和 O(1) 攞，唔再每個候選重計兩段。
        double ea = _energyPrefix[aStart + len] - _energyPrefix[aStart];
        double eb = _energyPrefix[bStart + len] - _energyPrefix[bStart];
        double denom = Math.Sqrt(ea * eb);
        if (denom < 1e-12) return 0;
        // 內積用 float 四路部分和：雙聲道交錯樣本順序連續，
        // 512 幀累加誤差遠細過相似度分辨需要；四路拆開俾
        // 處理器平行執行，唔好用 Array.Copy/Clear 碰 caller buffer
        // 嗰個舊坑（呢度只讀自己嘅 _in）。
        int total = len * _channels;
        int ia = aStart * _channels, ib = bStart * _channels;
        float d0 = 0, d1 = 0, d2 = 0, d3 = 0;
        int i = 0;
        for (; i + 3 < total; i += 4)
        {
            d0 += _in[ia + i] * _in[ib + i];
            d1 += _in[ia + i + 1] * _in[ib + i + 1];
            d2 += _in[ia + i + 2] * _in[ib + i + 2];
            d3 += _in[ia + i + 3] * _in[ib + i + 3];
        }
        for (; i < total; i++)
            d0 += _in[ia + i] * _in[ib + i];
        return (d0 + d1 + d2 + d3) / denom;
    }

    private void Enqueue(float[] frames, int frameCount)
    {
        if (frameCount <= 0) return;
        if ((_outHead + _outCount + frameCount) * _channels > _out.Length)
        {
            if (_outHead > 0)
            {
                Array.Copy(_out, _outHead * _channels, _out, 0,
                    _outCount * _channels);
                _outHead = 0;
            }
            if ((_outCount + frameCount) * _channels > _out.Length)
                Array.Resize(ref _out,
                    Math.Max(_out.Length * 2, (_outCount + frameCount) * _channels));
        }
        Array.Copy(frames, 0, _out, (_outHead + _outCount) * _channels,
            frameCount * _channels);
        _outCount += frameCount;
    }

    private void FillUntil(int neededFrames)
    {
        while (!_eof && _inFrames < neededFrames)
        {
            // 4096 一嚿：解碼喺音訊線程同步做，嚿細啲尖峰細啲，
            // 輸出緩衝 200ms 頂得住。
            const int chunkFrames = 4096;
            if ((_inFrames + chunkFrames) * _channels > _in.Length)
                Array.Resize(ref _in, Math.Max(_in.Length * 2,
                    (_inFrames + chunkFrames) * _channels));
            if (_inFrames + chunkFrames + 1 > _energyPrefix.Length)
                Array.Resize(ref _energyPrefix, Math.Max(
                    _energyPrefix.Length * 2, _inFrames + chunkFrames + 1));
            int read = _source.Read(_in, _inFrames * _channels,
                chunkFrames * _channels);
            int frames = read / _channels;
            if (frames <= 0) { _eof = true; break; }
            // 追加新幀嘅能量入前綴和，搜尋分母先有得 O(1) 攞。
            for (int f = 0; f < frames; f++)
            {
                int s = (_inFrames + f) * _channels;
                double e = 0;
                for (int c = 0; c < _channels; c++)
                    e += (double)_in[s + c] * _in[s + c];
                _energyPrefix[_inFrames + f + 1] =
                    _energyPrefix[_inFrames + f] + e;
            }
            _inFrames += frames;
            _inputFramesTotal += frames;
        }
    }

    private void ShiftInput()
    {
        int keepFrom = (int)Math.Min(_analysisPos - _search,
            Math.Min(_prevChosen, _posEstimate)) - _seq;
        int drop = Math.Min(keepFrom, _inFrames);
        if (drop <= 0) return;
        Array.Copy(_in, drop * _channels, _in, 0, (_inFrames - drop) * _channels);
        _inFrames -= drop;
        _analysisPos -= drop;
        _prevChosen -= drop;
        _posEstimate -= drop;
        _droppedFrames += drop;
        // 輸入左移後前綴和跟新起點重建（每約 16384 分析幀一次，
        // 重建 O(現有幀數)，同搜尋慳返嘅比可以忽略）。
        _energyPrefix[0] = 0;
        for (int f = 0; f < _inFrames; f++)
        {
            int s = f * _channels;
            double e = 0;
            for (int c = 0; c < _channels; c++)
                e += (double)_in[s + c] * _in[s + c];
            _energyPrefix[f + 1] = _energyPrefix[f] + e;
        }
    }
}

// 移調（pitch shift，時長不變）：時間伸縮 伸縮 1/f 再 resample f 倍。
// Semitones ±12（一個八度）；±3 內偽影輕微，±12 明顯（formant 跟住移，
// 人聲會變 chipmunk/低沉，呢個係簡化做法嘅固有限制，冇 formant 保留）。
// 延遲同直通規則同 TimeStretchSampleProvider。
public sealed class PitchShiftSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly TimeStretchSampleProvider _stretch;
    private readonly SpeedSampleProvider _resample;
    private double _semitones;
    private bool _engaged;

    public PitchShiftSampleProvider(ISampleProvider source, double semitones = 0)
    {
        _source = source;
        _stretch = new TimeStretchSampleProvider(source);
        _resample = new SpeedSampleProvider(_stretch);
        Semitones = semitones;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;
    public int LatencyFrames => _engaged ? _stretch.LatencyFrames : 0;

    public double Semitones
    {
        get => Volatile.Read(ref _semitones);
        set
        {
            double semi = Math.Clamp(value, -12, 12);
            Volatile.Write(ref _semitones, semi);
            double factor = Math.Pow(2, semi / 12.0);
            _stretch.Tempo = 1.0 / factor;
            _resample.Speed = factor;
        }
    }

    public void Reset()
    {
        _stretch.Reset();
        _resample.Reset();
        _engaged = false;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        if (!_engaged && Semitones == 0)
            return _source.Read(buffer, offset, count);
        _engaged = true;
        return _resample.Read(buffer, offset, count);
    }
}

// 混響（Schroeder/Freeverb 式）：每聲道 8 個並聯 comb（回授路低通做
// 阻尼）串 4 個 allpass，左右延遲長度錯開 23 幀做立體聲闊度。
// 參數即時改：Wet 0–1（建議 0.1–0.35）、RoomSize 0–1（回授 0.72–0.96，
// 房越大尾越長）、Damping 0–1（高頻衰減）、PredelayMs 0–200。
// 開關用 wet 平滑淡入淡出唔爆音；完全關閉後清走延遲線，唔會重開時
// 冒返舊歌尾巴。FlushTail 開咗先會喺 EOF 後補零播埋尾巴（最長
// MaxTailSeconds），代價係切下一首遲咁多；預設關（尾巴喺歌尾截斷，
// crossfade deck 本身有重疊時影響細）。建議後面接 LimiterSampleProvider。
public sealed class ReverbSampleProvider : ISampleProvider
{
    private sealed class Comb
    {
        public float[] Buf = Array.Empty<float>();
        public int Idx;
        public float Store;
        public float Process(float input, float feedback, float damp)
        {
            float output = Buf[Idx];
            Store = output * (1f - damp) + Store * damp;
            Buf[Idx] = input + Store * feedback;
            Idx = (Idx + 1) % Buf.Length;
            return output;
        }
    }

    private sealed class Allpass
    {
        public float[] Buf = Array.Empty<float>();
        public int Idx;
        public float Process(float input)
        {
            float bufOut = Buf[Idx];
            float output = -input + bufOut;
            Buf[Idx] = input + bufOut * 0.5f;
            Idx = (Idx + 1) % Buf.Length;
            return output;
        }
    }

    private static readonly int[] CombDelays44k =
        { 1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617 };
    private static readonly int[] AllpassDelays44k = { 556, 441, 341, 225 };

    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly Comb[,] _combs;
    private readonly Allpass[,] _allpasses;
    private readonly float[][] _predelay; // 每聲道環形緩衝，上限 200ms
    private int _predelayIdx;
    private bool _enabled;
    private float _wet = 0.22f;
    private float _roomSize = 0.5f;
    private float _damping = 0.5f;
    private float _predelayMs;
    private float _wetCurrent;
    private bool _clearedWhenDisabled = true;
    private long _tailRemaining = -1;

    public ReverbSampleProvider(ISampleProvider source, bool enabled = false)
    {
        _source = source;
        _channels = Math.Max(1, source.WaveFormat.Channels);
        int sr = source.WaveFormat.SampleRate;
        double scale = sr / 44100.0;
        _combs = new Comb[CombDelays44k.Length, _channels];
        _allpasses = new Allpass[AllpassDelays44k.Length, _channels];
        for (int c = 0; c < _channels; c++)
        {
            for (int i = 0; i < CombDelays44k.Length; i++)
                _combs[i, c] = new Comb
                {
                    Buf = new float[Math.Max(1,
                        (int)Math.Round((CombDelays44k[i] + c * 23) * scale))],
                };
            for (int i = 0; i < AllpassDelays44k.Length; i++)
                _allpasses[i, c] = new Allpass
                {
                    Buf = new float[Math.Max(1,
                        (int)Math.Round((AllpassDelays44k[i] + c * 23) * scale))],
                };
        }
        _predelay = new float[_channels][];
        for (int c = 0; c < _channels; c++)
            _predelay[c] = new float[Math.Max(1, sr / 5)]; // 200ms
        _enabled = enabled;
        _wetCurrent = enabled ? _wet : 0f;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public bool Enabled
    {
        get => Volatile.Read(ref _enabled);
        set => Volatile.Write(ref _enabled, value);
    }
    public double Wet
    {
        get => Volatile.Read(ref _wet);
        set => Volatile.Write(ref _wet, (float)Math.Clamp(value, 0, 1));
    }
    public double RoomSize
    {
        get => Volatile.Read(ref _roomSize);
        set => Volatile.Write(ref _roomSize, (float)Math.Clamp(value, 0, 1));
    }
    public double Damping
    {
        get => Volatile.Read(ref _damping);
        set => Volatile.Write(ref _damping, (float)Math.Clamp(value, 0, 1));
    }
    public double PredelayMs
    {
        get => Volatile.Read(ref _predelayMs);
        set => Volatile.Write(ref _predelayMs, (float)Math.Clamp(value, 0, 200));
    }
    // EOF 後播埋混響尾（延遲切歌，見類別註解）
    public bool FlushTail { get; set; }
    public double MaxTailSeconds { get; set; } = 2.5;

    public void Reset()
    {
        ClearState();
        _tailRemaining = -1;
        _wetCurrent = Enabled ? (float)Wet : 0f;
    }

    private void ClearState()
    {
        foreach (var comb in _combs) { Array.Clear(comb.Buf); comb.Store = 0; comb.Idx = 0; }
        foreach (var ap in _allpasses) { Array.Clear(ap.Buf); ap.Idx = 0; }
        foreach (var buf in _predelay) Array.Clear(buf);
        _predelayIdx = 0;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int framesWanted = count / _channels;
        int read = _source.Read(buffer, offset, framesWanted * _channels);
        int frames = read / _channels;
        float wetTarget = Enabled ? (float)Wet : 0f;
        if (frames < framesWanted && Enabled && FlushTail)
        {
            if (_tailRemaining < 0)
                _tailRemaining = (long)(Math.Clamp(MaxTailSeconds, 0, 10)
                    * WaveFormat.SampleRate);
            int pad = (int)Math.Min(framesWanted - frames, _tailRemaining);
            if (pad > 0)
            {
                // 逐個 index 清零，唔好 Array.Clear(buffer)：caller
                // buffer 可能係 WaveBuffer 扮嘅 float[]（runtime
                // byte[]），Array.Clear 會按 byte 計 index/length，
                // 清錯位又清唔晒，尾巴 pad 會漏舊 buffer 數據。
                int clearFrom = offset + frames * _channels;
                int clearCount = pad * _channels;
                for (int i = 0; i < clearCount; i++)
                    buffer[clearFrom + i] = 0f;
                frames += pad;
                _tailRemaining -= pad;
            }
        }
        if (frames == 0) return 0;
        if (wetTarget == 0f && _wetCurrent < 0.001f)
        {
            // 完全關閉：直通，延遲線清一次，唔再食 CPU 行 comb
            if (!_clearedWhenDisabled) { ClearState(); _clearedWhenDisabled = true; }
            _wetCurrent = 0f;
            return frames * _channels;
        }
        _clearedWhenDisabled = false;
        float feedback = 0.72f + 0.24f * (float)RoomSize;
        float damp = 0.05f + 0.45f * (float)Damping;
        int predelayFrames = (int)Math.Round(
            PredelayMs / 1000.0 * WaveFormat.SampleRate);
        float wetCoeff = 1f - (float)Math.Exp(
            -1.0 / (0.03 * WaveFormat.SampleRate)); // ~30ms 平滑
        for (int f = 0; f < frames; f++)
        {
            _wetCurrent += (wetTarget - _wetCurrent) * wetCoeff;
            float wet = _wetCurrent;
            int idx = offset + f * _channels;
            for (int c = 0; c < _channels; c++)
            {
                float dry = buffer[idx + c];
                float[] pre = _predelay[c];
                float delayed = predelayFrames == 0
                    ? dry
                    : pre[(_predelayIdx - predelayFrames + pre.Length) % pre.Length];
                pre[_predelayIdx] = dry;
                float rev = 0f;
                for (int i = 0; i < CombDelays44k.Length; i++)
                    rev += _combs[i, c].Process(delayed, feedback, damp);
                rev *= 1.2f / CombDelays44k.Length;
                for (int i = 0; i < AllpassDelays44k.Length; i++)
                    rev = _allpasses[i, c].Process(rev);
                buffer[idx + c] = dry * (1f - wet * 0.5f) + rev * wet;
            }
            _predelayIdx = (_predelayIdx + 1) % _predelay[0].Length;
        }
        return frames * _channels;
    }
}

// 防削波 limiter：lookahead 峰值限制，立體聲連動增益（唔會左右飄）。
// 延遲線預設 5ms，增益喺峰值到達前已平滑降到所需值，release 預設
// 120ms 平滑回復；最後有 ceiling 硬夾做保險（正常情況好少觸發）。
// 放音訊鏈最尾（EQ/混響之後、Tap 之前），CeilingDb 預設 -0.3dBFS。
// Enabled=false 時增益=1 唔夾波，但仍經延遲線（延遲不變，切換唔跳位）。
// EOF 時自動補零推出延遲線入面最後幾 ms，唔食尾。
public sealed class LimiterSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly int _delayFrames;
    private readonly float[] _delay;      // 環形，delayFrames 幀
    private int _delayIdx;
    private readonly long[] _dqIndex;     // 滑動窗最大值 deque（幀號）
    private readonly float[] _dqPeak;
    private int _dqHead, _dqTail, _dqCount;
    private long _frameIndex;             // 已輸入幀數
    private float _gain = 1f;
    private bool _enabled = true;
    private float _ceiling = 0.966f;      // -0.3dB
    private float _releaseMs = 120f;
    private float _inputGain = 1f;
    private float _gainReductionDb;
    private long _flushRemaining = -1;

    public LimiterSampleProvider(ISampleProvider source,
        double ceilingDb = -0.3, double lookaheadMs = 5, double releaseMs = 120)
    {
        _source = source;
        _channels = Math.Max(1, source.WaveFormat.Channels);
        _delayFrames = Math.Max(0, (int)Math.Round(
            Math.Clamp(lookaheadMs, 0, 20) / 1000.0 * source.WaveFormat.SampleRate));
        _delay = new float[Math.Max(1, _delayFrames) * _channels];
        _dqIndex = new long[_delayFrames + 2];
        _dqPeak = new float[_delayFrames + 2];
        CeilingDb = ceilingDb;
        ReleaseMs = releaseMs;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;
    public int LatencyFrames => _delayFrames;

    public bool Enabled
    {
        get => Volatile.Read(ref _enabled);
        set => Volatile.Write(ref _enabled, value);
    }
    public double CeilingDb
    {
        get => 20 * Math.Log10(Volatile.Read(ref _ceiling));
        set => Volatile.Write(ref _ceiling,
            (float)Math.Pow(10, Math.Clamp(value, -12, 0) / 20.0));
    }
    public double ReleaseMs
    {
        get => Volatile.Read(ref _releaseMs);
        set => Volatile.Write(ref _releaseMs, (float)Math.Clamp(value, 10, 1000));
    }
    // 入 limiter 前增益（推大聲靠佢壓，唔好淨推 ceiling）
    public double InputGainDb
    {
        get => 20 * Math.Log10(Volatile.Read(ref _inputGain));
        set => Volatile.Write(ref _inputGain,
            (float)Math.Pow(10, Math.Clamp(value, -12, 24) / 20.0));
    }
    // 目前增益衰減（dB，<=0），診斷/UI 顯示用
    public double GainReductionDb => Volatile.Read(ref _gainReductionDb);

    public void Reset()
    {
        Array.Clear(_delay);
        _delayIdx = 0;
        _dqHead = _dqTail = _dqCount = 0;
        _frameIndex = 0;
        _gain = 1f;
        _flushRemaining = -1;
        Volatile.Write(ref _gainReductionDb, 0f);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int framesWanted = count / _channels;
        int read = _source.Read(buffer, offset, framesWanted * _channels);
        int frames = read / _channels;
        if (frames == 0 && _delayFrames > 0)
        {
            // 真 EOF（讀到 0）先補零推出延遲線尾巴。短讀（來源
            // 一次俾少啲）唔係 EOF，舊版照補零即喺音樂中間插入
            // 一段靜音，之後仲有聲嗰陣 flush 計數又亂。
            // EOF：補零將延遲線尾巴推出嚟
            if (_flushRemaining < 0) _flushRemaining = _delayFrames;
            int pad = (int)Math.Min(framesWanted - frames, _flushRemaining);
            if (pad > 0)
            {
                // 逐個 index 清零，理由同混響 pad 一樣：Array.Clear
                // 對 WaveBuffer 扮嘅 float[] 會按 byte 計，清錯位。
                int clearFrom = offset + frames * _channels;
                int clearCount = pad * _channels;
                for (int i = 0; i < clearCount; i++)
                    buffer[clearFrom + i] = 0f;
                frames += pad;
                _flushRemaining -= pad;
            }
        }
        if (frames == 0) return 0;
        bool enabled = Enabled;
        float ceiling = Volatile.Read(ref _ceiling);
        float inputGain = Volatile.Read(ref _inputGain);
        float attackCoeff = _delayFrames > 0
            ? 1f - (float)Math.Exp(-6.0 / _delayFrames) : 1f;
        float releaseCoeff = 1f - (float)Math.Exp(
            -1.0 / (ReleaseMs / 1000.0 * WaveFormat.SampleRate));
        for (int f = 0; f < frames; f++)
        {
            int idx = offset + f * _channels;
            float peak = 0f;
            for (int c = 0; c < _channels; c++)
            {
                float v = buffer[idx + c] * inputGain;
                buffer[idx + c] = v;
                peak = Math.Max(peak, Math.Abs(v));
            }
            // 滑動窗最大值：窗 = [輸出幀, 目前輸入幀]，即 lookahead 範圍
            while (_dqCount > 0
                && _dqPeak[(_dqTail - 1 + _dqPeak.Length) % _dqPeak.Length] <= peak)
            {
                _dqTail = (_dqTail - 1 + _dqPeak.Length) % _dqPeak.Length;
                _dqCount--;
            }
            _dqIndex[_dqTail] = _frameIndex;
            _dqPeak[_dqTail] = peak;
            _dqTail = (_dqTail + 1) % _dqPeak.Length;
            _dqCount++;
            long windowStart = _frameIndex - _delayFrames;
            while (_dqCount > 0 && _dqIndex[_dqHead] < windowStart)
            {
                _dqHead = (_dqHead + 1) % _dqPeak.Length;
                _dqCount--;
            }
            float windowPeak = _dqCount > 0 ? _dqPeak[_dqHead] : 0f;
            float target = windowPeak > ceiling ? ceiling / windowPeak : 1f;
            if (!enabled) _gain = 1f;
            else if (target < _gain) _gain += (target - _gain) * attackCoeff;
            else _gain += (target - _gain) * releaseCoeff;
            // 延遲線交換：拎出 delayFrames 前嘅幀，放入目前幀
            if (_delayFrames > 0)
            {
                int dIdx = _delayIdx * _channels;
                for (int c = 0; c < _channels; c++)
                {
                    float delayed = _delay[dIdx + c];
                    _delay[dIdx + c] = buffer[idx + c];
                    buffer[idx + c] = delayed;
                }
                _delayIdx = (_delayIdx + 1) % _delayFrames;
            }
            for (int c = 0; c < _channels; c++)
            {
                float v = buffer[idx + c] * _gain;
                buffer[idx + c] = enabled
                    ? Math.Clamp(v, -ceiling, ceiling) : v;
            }
            _frameIndex++;
        }
        Volatile.Write(ref _gainReductionDb,
            _gain >= 1f ? 0f : (float)(20 * Math.Log10(_gain)));
        return frames * _channels;
    }
}

// 略過結尾靜音：先用 TrailingSilenceDetector 掃出「最後有聲位置」，
// 再用 SkipTrailingSilenceSampleProvider 喺嗰點回傳 0，播放器自然切歌。
// Provider 要放喺解碼器正後面、變速之前，咁幀數先等於來源時間。

public sealed class TrailingSilenceInfo
{
    public TrailingSilenceInfo(double durationSeconds, double audibleEndSeconds)
    {
        DurationSeconds = durationSeconds;
        AudibleEndSeconds = audibleEndSeconds;
    }
    public double DurationSeconds { get; }
    public double AudibleEndSeconds { get; }
    public double TrailingSilenceSeconds =>
        Math.Max(0, DurationSeconds - AudibleEndSeconds);
    public bool ShouldSkip(double minSilenceSeconds = 0.5) =>
        TrailingSilenceSeconds >= minSilenceSeconds && AudibleEndSeconds > 0;
}

public static class TrailingSilenceDetector
{
    // 由檔案尾向前逐塊（0.5s）掃，搵最後一個 RMS 超過門檻嘅 10ms 窗。
    // 用 RMS 唔用峰值，尾巴單一 click/pop 唔會令成段靜音失效；代價係
    // 低過門檻（預設 -50dBFS）嘅淡出尾巴/reverb 尾會當靜音切走，
    // 怕切太狠就調低門檻去 -60。掃描只行到有聲為止，一般一兩塊就完；
    // 成首靜音先會掃晒全首。reader 位置掃完會還原。
    // 限制：seek 精度跟解碼器（MP3/FLAC 幀級），AudibleEnd 精度約 ±10ms；
    // Media Foundation 檔案 seek 慢，建議背景線程行，唔好喺 UI 線程。
    public static TrailingSilenceInfo FindAudibleEnd(WaveStream reader,
        double thresholdDb = -50, CancellationToken cancellationToken = default)
    {
        double duration = reader.TotalTime.TotalSeconds;
        if (duration <= 0) return new TrailingSilenceInfo(0, 0);
        double originalSecs = reader.CurrentTime.TotalSeconds;
        ISampleProvider provider = reader.ToSampleProvider();
        int channels = Math.Max(1, provider.WaveFormat.Channels);
        int sampleRate = provider.WaveFormat.SampleRate;
        double threshold = Math.Pow(10, Math.Clamp(thresholdDb, -90, -10) / 20.0);
        const double blockSecs = 0.5, overlapSecs = 0.05;
        try
        {
            for (double blockEnd = duration; blockEnd > 0;
                 blockEnd -= blockSecs - overlapSecs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                double blockStart = Math.Max(0, blockEnd - blockSecs);
                reader.CurrentTime = TimeSpan.FromSeconds(blockStart);
                double actualStart = reader.CurrentTime.TotalSeconds;
                // seek 靜默唔生效（有啲 MF 檔案）嗰陣讀到嘅係開頭
                // 嘅聲，計出嚟嘅「最後有聲位置」會貼住起點，套用
                // 就即刻截斷成首歌。落點差太遠當掃唔到，唔略過。
                if (Math.Abs(actualStart - blockStart) > 1.0)
                    return new TrailingSilenceInfo(duration, 0);
                int framesToRead = (int)Math.Ceiling(
                    (blockEnd - actualStart) * sampleRate);
                if (framesToRead <= 0) continue;
                var buf = new float[framesToRead * channels];
                int read = 0;
                while (read < buf.Length)
                {
                    int n = provider.Read(buf, read, buf.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                int frames = read / channels;
                // 唔近檔案尾又讀唔夠一半：解碼/seek 出錯，結果唔可信。
                if (blockEnd < duration - 0.01
                    && frames < framesToRead / 2)
                    return new TrailingSilenceInfo(duration, 0);
                int win = Math.Max(1, sampleRate / 100); // 10ms
                for (int endFrame = frames; endFrame > 0; endFrame -= win)
                {
                    int startFrame = Math.Max(0, endFrame - win);
                    double sum = 0;
                    int n = 0;
                    for (int i = startFrame * channels; i < endFrame * channels; i++)
                    {
                        sum += (double)buf[i] * buf[i];
                        n++;
                    }
                    if (n > 0 && Math.Sqrt(sum / n) > threshold)
                    {
                        double audibleEnd = Math.Min(duration,
                            actualStart + endFrame / (double)sampleRate);
                        return new TrailingSilenceInfo(duration, audibleEnd);
                    }
                }
                if (blockStart <= 0) break;
            }
            return new TrailingSilenceInfo(duration, 0); // 成首靜音
        }
        finally
        {
            try { reader.CurrentTime = TimeSpan.FromSeconds(originalSecs); }
            catch { /* 還原唔到唔阻掃描結果 */ }
        }
    }

    // 路徑版：自己開 reader（跟 AudioReaders 路線）掃完即關。
    // 背景線程行；結果可按 路徑+檔案大小+修改時間 快取，唔使每次掃。
    public static TrailingSilenceInfo FindAudibleEnd(string path,
        double thresholdDb = -50, CancellationToken cancellationToken = default)
    {
        using WaveStream reader = AudioReaders.Create(path, 0, out _);
        return FindAudibleEnd(reader, thresholdDb, cancellationToken);
    }
}

public sealed class SkipTrailingSilenceSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private double _audibleEndSecs = double.PositiveInfinity;
    private double _startOffsetSecs;
    private long _framesOutput;

    public SkipTrailingSilenceSampleProvider(ISampleProvider source,
        double audibleEndSeconds = double.PositiveInfinity,
        double startOffsetSeconds = 0)
    {
        _source = source;
        _channels = Math.Max(1, source.WaveFormat.Channels);
        AudibleEndSeconds = audibleEndSeconds;
        _startOffsetSecs = Math.Max(0, startOffsetSeconds);
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    // NaN / PositiveInfinity = 唔略過。掃描結果未出之前先用 Infinity，
    // 出咗即時 set，已經播過咗嗰點就會即刻停（切歌）。
    public double AudibleEndSeconds
    {
        get => Volatile.Read(ref _audibleEndSecs);
        set => Volatile.Write(ref _audibleEndSecs,
            double.IsNaN(value) ? double.PositiveInfinity : Math.Max(0, value));
    }

    public double PositionSeconds =>
        _startOffsetSecs + Interlocked.Read(ref _framesOutput)
            / (double)WaveFormat.SampleRate;

    public void Reset(double startOffsetSeconds = 0)
    {
        _startOffsetSecs = Math.Max(0, startOffsetSeconds);
        Interlocked.Exchange(ref _framesOutput, 0);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        double end = AudibleEndSeconds;
        if (!double.IsPositiveInfinity(end))
        {
            double remainingSecs = end - PositionSeconds;
            if (remainingSecs <= 0) return 0;
            long remainingFrames = (long)Math.Ceiling(
                remainingSecs * WaveFormat.SampleRate);
            count = (int)Math.Min(count,
                Math.Min(remainingFrames * _channels, int.MaxValue));
            count -= count % _channels;
            if (count <= 0) return 0;
        }
        int read = _source.Read(buffer, offset, count);
        Interlocked.Add(ref _framesOutput, read / _channels);
        return read;
    }
}

// EQ 預設值表：跟 AudioSettings.EqFreqs 十段（31/62/125/250/500/1k/2k/4k/8k/16k），
// 增益 dB，全部喺 EqSampleProvider 嘅 ±12 範圍內。
// 用法：_eq.Update(EqPresets.Get("搖滾"), enabled: true);
// Get/TryGet 回傳複本，改咗唔會污染預設表。
public static class EqPresets
{
    private static readonly (string Name, double[] Gains)[] Table =
    {
        ("平坦",     new double[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }),
        ("低音增強", new double[] { 6, 5, 4, 3, 1, 0, 0, 0, 0, 0 }),
        ("高音增強", new double[] { 0, 0, 0, 0, 0, 1, 2, 4, 5, 6 }),
        ("人聲",     new double[] { -2, -1, 0, 1, 3, 4, 3, 2, 0, -1 }),
        ("流行",     new double[] { 3, 2, 0, 1, 2, 2, 1, 0, 2, 3 }),
        ("搖滾",     new double[] { 5, 4, 2, 0, -1, 0, 1, 2, 4, 5 }),
        ("爵士",     new double[] { 3, 2, 1, 2, 1, 0, 1, 2, 3, 2 }),
        ("古典",     new double[] { 2, 1, 0, 0, 0, 0, 0, 1, 2, 3 }),
        ("原聲",     new double[] { 3, 2, 1, 1, 2, 2, 2, 2, 1, 1 }),
        ("電子",     new double[] { 6, 5, 3, 1, -1, 1, 2, 3, 4, 5 }),
        ("舞曲",     new double[] { 6, 5, 2, 0, 0, 2, 3, 2, 3, 4 }),
        ("夜間",     new double[] { -4, -3, -2, 0, 1, 1, 0, -1, -2, -3 }),
        ("小喇叭",   new double[] { -6, -4, -2, 0, 2, 3, 3, 2, 0, -2 }),
    };

    public static IReadOnlyList<string> Names { get; } =
        Table.Select(t => t.Name).ToArray();

    public static double[] Flat => Get("平坦");

    public static bool TryGet(string name, out double[] gains)
    {
        foreach (var (n, g) in Table)
        {
            if (string.Equals(n, name, StringComparison.Ordinal))
            {
                gains = (double[])g.Clone();
                return true;
            }
        }
        gains = Flat;
        return false;
    }

    public static double[] Get(string name) =>
        TryGet(name, out double[] gains) ? gains : Flat;
}

// ALAC 解碼快取：ALAC（.m4a 入面嘅 Apple Lossless）經 Media Foundation
// 解碼慢、seek 又唔準，第一次播放先成首解去 WAV 快取，之後用
// WaveFileReader 位元組定位 seek，即跳即播。快取放自己 AppData
// （%APPDATA%\Music Player Native\alac-cache），唔寫歌曲資料夾。
// 大小上限預設 512MB（24-bit 立體聲 44.1k 約 16MB/分鐘，約 8 首 4 分鐘歌），
// 超出按最後存取時間 LRU 刪最舊；CacheBitsPerSample 改 16 可減 1/3 大小
// 但 24-bit 來源會截斷。WAV 唔帶標籤/封面，嗰啲照讀原檔。
// 限制：解碼本身仍靠 Media Foundation 嘅 ALAC 解碼器，部機冇呢個
// codec 就解唔到、GetOrDecode 會掟例外，呼叫方要 fallback 返直接 MF 播
// 或者顯示播放失敗。GetOrDecode 第一次要成首解碼（數秒級），必須喺
// 背景線程行，唔好喺 UI 線程。
public sealed class AlacDecodeCache
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object>
        KeyLocks = new();

    public AlacDecodeCache(string? cacheDirectory = null,
        long maxBytes = 512L * 1024 * 1024)
    {
        CacheDirectory = cacheDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Music Player Native", "alac-cache");
        MaxBytes = Math.Max(16L * 1024 * 1024, maxBytes);
    }

    public string CacheDirectory { get; }
    public long MaxBytes { get; set; }
    // 16 或 24；改咗之後舊快取唔會自動轉，LRU 慢慢清走
    public int CacheBitsPerSample { get; set; } = 24;

    public long CurrentSizeBytes
    {
        get
        {
            try
            {
                if (!Directory.Exists(CacheDirectory)) return 0;
                return new DirectoryInfo(CacheDirectory)
                    .EnumerateFiles("*.wav").Sum(f => f.Length);
            }
            catch { return 0; }
        }
    }

    public int CachedFileCount
    {
        get
        {
            try
            {
                return Directory.Exists(CacheDirectory)
                    ? Directory.EnumerateFiles(CacheDirectory, "*.wav").Count()
                    : 0;
            }
            catch { return 0; }
        }
    }

    // 判斷檔案係咪 ALAC：解析 MP4 box 去 stsd 睇 sample entry 類型，
    // 唔係靠副檔名猜（.m4a 可以係 AAC）。解析失敗回傳 false。
    public static bool IsAlacFile(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".alac") return true;
        if (ext is not (".m4a" or ".mp4" or ".m4b" or ".mov")) return false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read);
            return ScanBoxes(fs, 0, fs.Length, depth: 0);
        }
        catch { return false; }
    }

    private static readonly HashSet<string> ContainerBoxes = new()
        { "moov", "trak", "mdia", "minf", "stbl", "edts", "dinf" };

    private static bool ScanBoxes(Stream stream, long start, long end, int depth)
    {
        if (depth > 6) return false;
        long pos = start;
        var header = new byte[16];
        while (pos + 8 <= end)
        {
            stream.Position = pos;
            if (stream.Read(header, 0, 8) < 8) return false;
            long size = ReadBE32(header, 0);
            string type = System.Text.Encoding.ASCII.GetString(header, 4, 4);
            long headerSize = 8;
            if (size == 1)
            {
                if (stream.Read(header, 8, 8) < 8) return false;
                size = (long)ReadBE64(header, 8);
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = end - pos;
            }
            if (size < headerSize || pos + size > end + headerSize) return false;
            long contentStart = pos + headerSize;
            long boxEnd = Math.Min(end, pos + size);
            if (type == "stsd")
            {
                // version/flags(4) + entry_count(4) + 第一個 entry(size+type)
                if (boxEnd - contentStart >= 16)
                {
                    stream.Position = contentStart + 8;
                    if (stream.Read(header, 0, 8) == 8)
                    {
                        string entryType = System.Text.Encoding.ASCII
                            .GetString(header, 4, 4);
                        if (entryType == "alac") return true;
                    }
                }
            }
            else if (ContainerBoxes.Contains(type))
            {
                if (ScanBoxes(stream, contentStart, boxEnd, depth + 1))
                    return true;
            }
            pos += size;
        }
        return false;
    }

    private static uint ReadBE32(byte[] b, int offset) =>
        ((uint)b[offset] << 24) | ((uint)b[offset + 1] << 16)
        | ((uint)b[offset + 2] << 8) | b[offset + 3];

    private static ulong ReadBE64(byte[] b, int offset) =>
        ((ulong)ReadBE32(b, offset) << 32) | ReadBE32(b, offset + 4);

    // 快取鍵：全路徑+大小+修改時間，檔案換咗內容自動重新解碼，
    // 舊條目變孤兒由 LRU 清走。
    private string CachePathFor(string sourcePath)
    {
        var info = new FileInfo(sourcePath);
        string key = $"{Path.GetFullPath(sourcePath).ToLowerInvariant()}"
            + $"|{info.Length}|{info.LastWriteTimeUtc.Ticks}"
            + $"|{CacheBitsPerSample}";
        string hash = Convert.ToHexString(
            SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))
            .ToLowerInvariant();
        return Path.Combine(CacheDirectory, hash + ".wav");
    }

    // 有快取就回傳路徑（並更新存取時間俾 LRU），冇就 null。唔解碼。
    public string? TryGetCachedWav(string sourcePath)
    {
        try
        {
            string cached = CachePathFor(sourcePath);
            var info = new FileInfo(cached);
            if (!info.Exists || info.Length <= 44) return null;
            try { File.SetLastAccessTimeUtc(cached, DateTime.UtcNow); }
            catch { /* 更新唔到唔阻播放 */ }
            return cached;
        }
        catch { return null; }
    }

    // 有快取即回傳；冇就 MF 解碼成 WAV（背景線程行，見類別註解），
    // 解完執行大小上限清理（唔刪啱啱解好呢首）。同檔案並行呼叫會排隊，
    // 唔會重複解碼。解碼失敗掟例外，唔留半成品。
    public string GetOrDecode(string sourcePath,
        CancellationToken cancellationToken = default,
        IProgress<double>? progress = null)
    {
        string? hit = TryGetCachedWav(sourcePath);
        if (hit != null) return hit;
        string cached = CachePathFor(sourcePath);
        lock (KeyLocks.GetOrAdd(cached, _ => new object()))
        {
            hit = TryGetCachedWav(sourcePath);
            if (hit != null) return hit;
            Directory.CreateDirectory(CacheDirectory);
            string tmp = cached + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                DecodeToWav(sourcePath, tmp, cancellationToken, progress);
                try
                {
                    File.Move(tmp, cached);
                }
                catch (IOException) when (File.Exists(cached))
                {
                    // 另一個程序搶先解好，用佢嗰份
                    try { File.Delete(tmp); } catch { }
                }
            }
            catch
            {
                try { File.Delete(tmp); } catch { }
                throw;
            }
            EnforceSizeLimit(new[] { cached });
            return cached;
        }
    }

    private void DecodeToWav(string sourcePath, string tmpPath,
        CancellationToken cancellationToken, IProgress<double>? progress)
    {
        int bits = CacheBitsPerSample == 16 ? 16 : 24;
        using var reader = new MediaFoundationReader(sourcePath,
            new MediaFoundationReader.MediaFoundationReaderSettings
            {
                RequestFloatOutput = true,
            });
        ISampleProvider provider = reader.ToSampleProvider();
        int channels = Math.Max(1, provider.WaveFormat.Channels);
        int sampleRate = provider.WaveFormat.SampleRate;
        int bytesPerSample = bits / 8;
        var outFormat = WaveFormat.CreateCustomFormat(WaveFormatEncoding.Pcm,
            sampleRate, channels, sampleRate * channels * bytesPerSample,
            channels * bytesPerSample, bits);
        double totalSecs = reader.TotalTime.TotalSeconds;
        long framesWritten = 0;
        using (var writer = new WaveFileWriter(tmpPath, outFormat))
        {
            var floatBuf = new float[16384 * channels];
            var byteBuf = new byte[floatBuf.Length * bytesPerSample];
            int read;
            while ((read = provider.Read(floatBuf, 0, floatBuf.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int byteCount = 0;
                if (bits == 24)
                {
                    for (int i = 0; i < read; i++)
                    {
                        int v = (int)Math.Round(
                            Math.Clamp(floatBuf[i], -1f, 1f) * 8388607f);
                        byteBuf[byteCount++] = (byte)v;
                        byteBuf[byteCount++] = (byte)(v >> 8);
                        byteBuf[byteCount++] = (byte)(v >> 16);
                    }
                }
                else
                {
                    for (int i = 0; i < read; i++)
                    {
                        int v = (int)Math.Round(
                            Math.Clamp(floatBuf[i], -1f, 1f) * 32767f);
                        byteBuf[byteCount++] = (byte)v;
                        byteBuf[byteCount++] = (byte)(v >> 8);
                    }
                }
                writer.Write(byteBuf, 0, byteCount);
                framesWritten += read / channels;
                if (progress != null && totalSecs > 0)
                    progress.Report(Math.Clamp(
                        reader.CurrentTime.TotalSeconds / totalSecs, 0, 1));
            }
        }
        if (framesWritten == 0)
            throw new InvalidDataException(
                $"ALAC 解碼沒有輸出（Media Foundation 可能不支援）：{sourcePath}");
        progress?.Report(1);
    }

    // 超出 MaxBytes 就按最後存取時間刪最舊，protect 入面嘅唔刪
    // （播緊嗰首傳入嚟；刪唔到嘅鎖定檔跳過）。順手清一日以上嘅 .tmp 殘留。
    // 回傳清理後剩餘總大小。
    public long EnforceSizeLimit(IReadOnlyCollection<string>? protect = null)
    {
        var protectedPaths = new HashSet<string>(
            (protect ?? Array.Empty<string>()).Select(p => Path.GetFullPath(p)),
            StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!Directory.Exists(CacheDirectory)) return 0;
            var dir = new DirectoryInfo(CacheDirectory);
            foreach (var tmp in dir.EnumerateFiles("*.tmp"))
            {
                if (tmp.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-1))
                    try { tmp.Delete(); } catch { }
            }
            var files = dir.EnumerateFiles("*.wav")
                .OrderBy(f => f.LastAccessTimeUtc).ToList();
            long total = files.Sum(f => f.Length);
            foreach (var file in files)
            {
                if (total <= MaxBytes) break;
                if (protectedPaths.Contains(file.FullName)) continue;
                try
                {
                    long len = file.Length;
                    file.Delete();
                    total -= len;
                }
                catch { /* 鎖定中（播緊）跳過，下次再清 */ }
            }
            return total;
        }
        catch { return CurrentSizeBytes; }
    }

    // 清空快取（設定頁「清除快取」用），protect 嘅唔刪。回傳刪咗幾多個檔。
    public int Clear(IReadOnlyCollection<string>? protect = null)
    {
        var protectedPaths = new HashSet<string>(
            (protect ?? Array.Empty<string>()).Select(p => Path.GetFullPath(p)),
            StringComparer.OrdinalIgnoreCase);
        int deleted = 0;
        try
        {
            if (!Directory.Exists(CacheDirectory)) return 0;
            foreach (string file in Directory.EnumerateFiles(CacheDirectory)
                         .Where(f => f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)
                             || f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)))
            {
                if (protectedPaths.Contains(Path.GetFullPath(file))) continue;
                try { File.Delete(file); deleted++; } catch { }
            }
        }
        catch { /* 清唔晒唔掟例外，UI 顯示剩餘大小即可 */ }
        return deleted;
    }

    // 開 reader：ALAC 行快取 WAV（第一次會解碼，背景線程行），
    // 其他格式原封不動交返 AudioReaders。route 跟 AudioReaders 慣例。
    public WaveStream OpenReader(string path, double startSecs, out string route)
    {
        if (!IsAlacFile(path))
            return AudioReaders.Create(path, startSecs, out route);
        string wav = GetOrDecode(path);
        var reader = new WaveFileReader(wav);
        if (startSecs > 0)
            reader.CurrentTime = TimeSpan.FromSeconds(startSecs);
        route = "ALAC 快取 WAV seek";
        return reader;
    }
}

// 變速模式：Resample = 黑膠式（音高跟速度變）；KeepPitch = 時間伸縮 保持音高。
public enum SpeedMode
{
    Resample,
    KeepPitch,
}

// 前置段：解碼器之後、Normalize 之前。略過結尾靜音 -> 時間伸縮 -> resample。
// Speed 同 PitchSemitones 可同時用：KeepPitch 時 時間伸縮 做速度、resample
// 做移調；Resample 時 時間伸縮 只補償移調、resample 做速度×移調。
// KeepPitch 速度有效範圍 0.5–2.0（時間伸縮 限制），超出夾住，EffectiveSpeed
// 睇實際值。切換模式/啟用移調最好開播前設定，中途切換 時間伸縮 啱啱啟用
// 會有約一個窗長（~46ms）嘅位置感跳動。
public sealed class AudioFxFrontEnd : ISampleProvider
{
    private readonly SkipTrailingSilenceSampleProvider _trailing;
    private readonly TimeStretchSampleProvider _stretch;
    private readonly SpeedSampleProvider _resample;
    private double _speed = 1.0;
    private double _pitchSemitones;
    private int _mode = (int)SpeedMode.Resample;
    private double _audibleEndSecs = double.PositiveInfinity;
    private bool _skipTrailingEnabled;
    private double _resetStartSecs;

    public AudioFxFrontEnd(ISampleProvider source)
    {
        _trailing = new SkipTrailingSilenceSampleProvider(source);
        _stretch = new TimeStretchSampleProvider(_trailing);
        _resample = new SpeedSampleProvider(_stretch);
        WaveFormat = source.WaveFormat;
    }

    public WaveFormat WaveFormat { get; }

    public double Speed
    {
        get => Volatile.Read(ref _speed);
        set { Volatile.Write(ref _speed, Math.Clamp(value, 0.25, 4.0)); UpdateFx(); }
    }
    public SpeedMode Mode
    {
        get => (SpeedMode)Volatile.Read(ref _mode);
        set { Volatile.Write(ref _mode, (int)value); UpdateFx(); }
    }
    public double PitchSemitones
    {
        get => Volatile.Read(ref _pitchSemitones);
        set
        {
            Volatile.Write(ref _pitchSemitones, Math.Clamp(value, -12, 12));
            UpdateFx();
        }
    }
    public double EffectiveSpeed => Mode == SpeedMode.KeepPitch
        ? Math.Clamp(Speed, 0.5, 2.0) : Speed;

    // 略過結尾靜音：掃描結果（TrailingSilenceInfo.AudibleEndSeconds）填入，
    // SkipTrailingSilenceEnabled 開先生效。切歌時新鏈重新填。
    public bool SkipTrailingSilenceEnabled
    {
        get => Volatile.Read(ref _skipTrailingEnabled);
        set
        {
            Volatile.Write(ref _skipTrailingEnabled, value);
            _trailing.AudibleEndSeconds = value
                ? Volatile.Read(ref _audibleEndSecs)
                : double.PositiveInfinity;
        }
    }
    public double AudibleEndSeconds
    {
        get => Volatile.Read(ref _audibleEndSecs);
        set
        {
            Volatile.Write(ref _audibleEndSecs, value);
            if (SkipTrailingSilenceEnabled)
                _trailing.AudibleEndSeconds = value;
        }
    }

    // 已生成輸出對應嘅來源位置（音樂秒數，含 Reset 起點，近似）：
    // 進度/結尾判定用呢個，唔好用 reader 位置（解碼行前太多）。
    // KeepPitch：時間伸縮 分析位置本身就係來源位置，移調喺後面
    // resample 唔影響。Resample：resample 消耗嘅係 時間伸縮 輸出幀
    // （已按移調倍率伸縮），除返倍率先係來源秒數；舊版直接用
    // resample 位置，keepPitch 嗰陣行嘅係牆鐘速度、移調嗰陣
    // 仲要乘錯倍率，結尾判定全錯。
    public double SourcePositionSeconds => Mode == SpeedMode.KeepPitch
        ? _stretch.SourcePositionSeconds
        : _resetStartSecs
            + _resample.ConsumedSecondsSinceReset
                / Math.Pow(2, PitchSemitones / 12.0);
    public int LatencyFrames => _stretch.LatencyFrames;

    private void UpdateFx()
    {
        double pitchFactor = Math.Pow(2, PitchSemitones / 12.0);
        if (Mode == SpeedMode.KeepPitch)
        {
            _stretch.Tempo = EffectiveSpeed;
            _resample.Speed = pitchFactor;
        }
        else
        {
            _stretch.Tempo = 1.0 / pitchFactor;
            _resample.Speed = Speed * pitchFactor;
        }
    }

    // 原地 seek / 重播同一條鏈時呼叫（目標位置秒數）。
    public void Reset(double sourceStartSecs = 0)
    {
        _resetStartSecs = Math.Max(0, sourceStartSecs);
        _trailing.Reset(sourceStartSecs);
        _stretch.Reset(sourceStartSecs);
        _resample.Reset(sourceStartSecs);
    }

    public int Read(float[] buffer, int offset, int count) =>
        _resample.Read(buffer, offset, count);
}

// 後置段：EQ 之後、Tap 之前。混響 -> limiter（limiter 壓住 EQ 推大同
// 混響疊加嘅峰值）。細參數直接掂 Reverb / Limiter 物件。
public sealed class AudioFxBackEnd : ISampleProvider
{
    private readonly LimiterSampleProvider _limiter;

    public AudioFxBackEnd(ISampleProvider source)
    {
        Reverb = new ReverbSampleProvider(source);
        _limiter = new LimiterSampleProvider(Reverb);
        WaveFormat = source.WaveFormat;
    }

    public WaveFormat WaveFormat { get; }
    public ReverbSampleProvider Reverb { get; }
    public LimiterSampleProvider Limiter => _limiter;

    public bool ReverbEnabled
    {
        get => Reverb.Enabled;
        set => Reverb.Enabled = value;
    }
    public double ReverbWet
    {
        get => Reverb.Wet;
        set => Reverb.Wet = value;
    }
    public double ReverbRoomSize
    {
        get => Reverb.RoomSize;
        set => Reverb.RoomSize = value;
    }
    public bool LimiterEnabled
    {
        get => _limiter.Enabled;
        set => _limiter.Enabled = value;
    }
    public double LimiterCeilingDb
    {
        get => _limiter.CeilingDb;
        set => _limiter.CeilingDb = value;
    }

    public void Reset()
    {
        Reverb.Reset();
        _limiter.Reset();
    }

    public int Read(float[] buffer, int offset, int count) =>
        _limiter.Read(buffer, offset, count);
}
