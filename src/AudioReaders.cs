using System.Diagnostics;
using System.IO;
using MusicPlayerNative.Flac;
using NAudio.Vorbis;
using NAudio.Wave;

namespace MusicPlayerNative;

// 可 seek 解碼路線（beta1.13）：唔再靠解碼丟棄做 seek。
// FLAC: CSCore FLAC 解碼器（Ms-PL，見 Flac/LICENSE-CSCore.md），
//       frame index 定位，seek 即刻跳到目標 frame。
// MP3:  NAudio Mp3FileReader，TOC 定位。
// WAV:  NAudio WaveFileReader，byte 定位。
// OGG:  NAudio.Vorbis (NVorbis)，sample 定位。
// M4A/AAC/WMA/其他: Media Foundation 原生 seek（SetCurrentPosition），
//       設定後驗證位置，唔生效先退回解碼丟棄保底。
public static class AudioReaders
{
    private static readonly AlacDecodeCache AlacCache = new();

    public static WaveStream Create(string path, double startSecs, out string route)
    {
        // ALAC：MF seek 唔可靠，行解碼快取 WAV（第一次成首解碼，
        // 呼叫方背景線程；crossfade 同步路第一次播 ALAC 會等解碼）。
        // 解碼失敗退回 MF 直接播，唔好成首播唔到。
        if (AlacDecodeCache.IsAlacFile(path))
        {
            try { return AlacCache.OpenReader(path, startSecs, out route); }
            catch { /* 落去 MF 路線 */ }
        }
        string ext = Path.GetExtension(path).ToLowerInvariant();
        WaveStream reader;
        switch (ext)
        {
            case ".flac":
            case ".fla":
                reader = new FlacFile(path);
                route = "FLAC frame seek";
                break;
            case ".mp3":
                reader = new Mp3FileReader(path);
                route = "MP3 TOC seek";
                break;
            case ".wav":
            case ".wave":
                reader = new WaveFileReader(path);
                route = "WAV byte seek";
                break;
            case ".ogg":
                reader = new VorbisWaveReader(path);
                route = "Ogg Vorbis seek";
                break;
            default:
                reader = new MediaFoundationReader(path);
                route = "Media Foundation seek";
                break;
        }
        if (startSecs > 0)
        {
            var sw = Stopwatch.StartNew();
            reader.CurrentTime = TimeSpan.FromSeconds(startSecs);
            // MF 有啲檔案 seek 靜默唔生效：驗證位置，差太遠就
            // 退回解碼丟棄保底（慢但保證位置啱），路線寫明。
            if (reader is MediaFoundationReader
                && Math.Abs(reader.CurrentTime.TotalSeconds - startSecs) > 2)
            {
                long skipBytes = (long)(startSecs
                    * reader.WaveFormat.AverageBytesPerSecond);
                var skip = new SkipWaveStream(reader, skipBytes);
                skip.PreSkip();
                route = "MF seek 未生效，改用解碼丟棄方式";
                return skip;
            }
            route += $"（{sw.ElapsedMilliseconds}ms）";
        }
        return reader;
    }

    // 原地 seek：唔重建管線，直接改 reader 位置。
    // 回傳路線同耗時俾診斷顯示；actualSecs 係 seek 後 reader
    // 實際位置，MF 有啲檔案靜默 seek 唔生效，呼叫方要驗證，
    // 差太遠就重建管線（Create 嗰邊有解碼丟棄保底）。
    public static string SeekInPlace(WaveStream reader, double targetSecs,
        out double actualSecs)
    {
        var sw = Stopwatch.StartNew();
        string route = reader switch
        {
            FlacFile => "FLAC frame seek",
            Mp3FileReader => "MP3 TOC seek",
            WaveFileReader => "WAV byte seek",
            VorbisWaveReader => "Ogg Vorbis seek",
            SkipWaveStream => "解碼丟棄（需重建）",
            MediaFoundationReader => "Media Foundation seek",
            _ => reader.GetType().Name,
        };
        reader.CurrentTime = TimeSpan.FromSeconds(targetSecs);
        actualSecs = reader.CurrentTime.TotalSeconds;
        return $"{route}（{sw.ElapsedMilliseconds}ms）";
    }
}
