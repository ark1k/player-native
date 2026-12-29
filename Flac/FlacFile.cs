// Adapted from CSCore (Ms-PL, see LICENSE-CSCore.md): FLAC decoder
// with frame-index seeking, adapted to NAudio WaveStream.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using NAudio.Wave;


namespace MusicPlayerNative.Flac
{
    /// <summary>
    ///     Provides a decoder for decoding flac (Free Lostless Audio Codec) data.
    /// </summary>
    public class FlacFile : WaveStream
    {
        private readonly Stream _stream;
        private readonly WaveFormat _waveFormat;
        private readonly FlacMetadataStreamInfo _streamInfo;
        // Frame index 背景掃：開檔唔再同步掃晒成個檔先出聲
        // （隨機抽中未預載嘅 FLAC 嗰陣，prescan 就係撳下一首
        // 之後嗰段 delay）。掃描用另一個檔案 handle，唔同播緊
        // 嗰條 stream 爭位置；掃完先一次過 publish。未掃完
        // 照順序解碼播，seek 先等佢完成（見 Position setter）。
        private volatile FlacPreScan _scan;
        private readonly ManualResetEventSlim _scanReady = new(true);

        private readonly object _bufferLock = new object();

        private readonly bool _closeStream;

        //overflow:
        private byte[] _overflowBuffer;

        private int _overflowCount;
        private int _overflowOffset;

        private int _frameIndex;

        /// <summary>
        ///     Gets a list with all found metadata fields.
        /// </summary>
        public ReadOnlyCollection<FlacMetadata> Metadata { get; protected set; }

        /// <summary>
        ///     Gets the output <see cref="CSCore.WaveFormat" /> of the decoder.
        /// </summary>
        public override WaveFormat WaveFormat
        {
            get { return _waveFormat; }
        }

        /// <summary>
        ///     Gets a value which indicates whether the seeking is supported. True means that seeking is supported; False means
        ///     that seeking is not supported.
        /// </summary>
        public bool CanSeek
        {
            get { return _scan != null; }
        }

        private FlacFrame _frame;

        private FlacFrame Frame
        {
            get { return _frame ?? (_frame = FlacFrame.FromStream(_stream, _streamInfo)); }
        }

        /// <summary>
        ///     Initializes a new instance of the <see cref="FlacFile" /> class.
        /// </summary>
        /// <param name="fileName">Filename which of a flac file which should be decoded.</param>
        public FlacFile(string fileName)
            : this(File.OpenRead(fileName), FlacPreScanMode.Default, null,
                CacheKeyFor(fileName), fileName)
        {
            _closeStream = true;
        }

        // Frame index 快取：prescan 要掃成個檔搵 frame，同一首歌
        // seek/重播唔使再掃。key 包檔案大細同修改時間，檔變咗自動失效。
        private static readonly Dictionary<string, (List<FlacFrameInformation> Frames,
            long TotalSamples)> ScanCache = new();
        private static readonly object ScanCacheLock = new();

        private static string? CacheKeyFor(string fileName)
        {
            try
            {
                var info = new FileInfo(fileName);
                return $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
            }
            catch { return null; }
        }

        /// <summary>
        ///     Initializes a new instance of the <see cref="FlacFile" /> class.
        /// </summary>
        /// <param name="stream">Stream which contains flac data which should be decoded.</param>
        public FlacFile(Stream stream)
            : this(stream, FlacPreScanMode.Default)
        {
        }

        /// <summary>
        ///     Initializes a new instance of the <see cref="FlacFile" /> class.
        /// </summary>
        /// <param name="stream">Stream which contains flac data which should be decoded.</param>
        /// <param name="scanFlag">Scan mode which defines how to scan the flac data for frames.</param>
        public FlacFile(Stream stream, FlacPreScanMode scanFlag)
            : this(stream, scanFlag, null)
        {
        }

        /// <summary>
        ///     Initializes a new instance of the <see cref="FlacFile" /> class.
        /// </summary>
        /// <param name="stream">Stream which contains flac data which should be decoded.</param>
        /// <param name="scanFlag">Scan mode which defines how to scan the flac data for frames.</param>
        /// <param name="onscanFinished">
        ///     Callback which gets called when the pre scan processes finished. Should be used if the
        ///     <paramref name="scanFlag" /> argument is set the <see cref="FlacPreScanMode.Async" />.
        /// </param>
        public FlacFile(Stream stream, FlacPreScanMode scanFlag,
            Action<FlacPreScanFinishedEventArgs> onscanFinished,
            string? cacheKey = null, string? fileName = null)
        {
            if (stream == null)
                throw new ArgumentNullException();
            if (!stream.CanRead)
                throw new ArgumentException("Stream is not readable.", "stream");

            _stream = stream;
            _closeStream = true;

            SkipId3v2(stream);
            long flacOffset = stream.Position; // prescan 要知 fLaC 實際位置

            //read fLaC sync
            var beginSync = new byte[4];
            int read = stream.Read(beginSync, 0, beginSync.Length);
            if (read < beginSync.Length)
                throw new EndOfStreamException("Can not read \"fLaC\" sync.");
            if (beginSync[0] == 0x66 && beginSync[1] == 0x4C && //Check for 'fLaC' signature
                beginSync[2] == 0x61 && beginSync[3] == 0x43)
            {
                //read metadata
                List<FlacMetadata> metadata = FlacMetadata.ReadAllMetadataFromStream(stream).ToList();

                Metadata = metadata.AsReadOnly();
                if (metadata.Count <= 0)
                    throw new FlacException("No Metadata found.", FlacLayer.Metadata);

                var streamInfo =
                    metadata.First(x => x.MetaDataType == FlacMetaDataType.StreamInfo) as FlacMetadataStreamInfo;
                if (streamInfo == null)
                    throw new FlacException("No StreamInfo-Metadata found.", FlacLayer.Metadata);

                _streamInfo = streamInfo;
                _waveFormat = CreateWaveFormat(streamInfo);
                Debug.WriteLine("Flac StreamInfo found -> WaveFormat: " + _waveFormat);
                Debug.WriteLine("Flac-File-Metadata read.");
            }
            else
                throw new FlacException("Invalid Flac-File. \"fLaC\" Sync not found.", FlacLayer.OutSideOfFrame);

            //prescan stream（有快取就唔掃）
            if (scanFlag != FlacPreScanMode.None)
            {
                FlacPreScan cachedScan = null;
                if (cacheKey != null)
                {
                    lock (ScanCacheLock)
                    {
                        if (ScanCache.TryGetValue(cacheKey, out var hit))
                        {
                            cachedScan = new FlacPreScan(stream, flacOffset);
                            cachedScan.UseCached(hit.Frames, hit.TotalSamples);
                        }
                    }
                }
                if (cachedScan != null)
                {
                    _scan = cachedScan;
                }
                else if (fileName != null)
                {
                    // 背景掃 frame index，開檔即刻返去播：掃描開
                    // 第二個 handle 讀同一檔案，唔郁播緊嗰條
                    // stream 嘅位置。掃完入快取再 publish，
                    // 之後 seek/結尾判定先用 index。
                    _scanReady.Reset();
                    var streamInfo = _streamInfo;
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            using var scanStream = File.OpenRead(fileName);
                            var scan = new FlacPreScan(scanStream, flacOffset);
                            scan.ScanFinished += (s, e) =>
                                onscanFinished?.Invoke(e);
                            scan.ScanStream(streamInfo,
                                FlacPreScanMode.Default);
                            if (cacheKey != null && scan.Frames != null)
                            {
                                lock (ScanCacheLock)
                                {
                                    ScanCache.Remove(cacheKey);
                                    ScanCache[cacheKey] =
                                        (scan.Frames, scan.TotalSamples);
                                    while (ScanCache.Count > 24)
                                        ScanCache.Remove(
                                            ScanCache.Keys.First());
                                }
                            }
                            _scan = scan;
                        }
                        catch
                        {
                            // 掃唔到照順序播；seek 嗰陣冇 index
                            // 就唔跳（Position setter 會等完先知）。
                        }
                        finally { _scanReady.Set(); }
                    });
                }
                else
                {
                    // 冇檔案路徑（外部 stream）：冇第二個 handle
                    // 可以背景掃，照舊同步掃完先返。
                    var scan = new FlacPreScan(stream, flacOffset);
                    scan.ScanFinished += (s, e) =>
                        onscanFinished?.Invoke(e);
                    scan.ScanStream(_streamInfo, scanFlag);
                    _scan = scan;
                }
            }
        }

        private WaveFormat CreateWaveFormat(FlacMetadataStreamInfo streamInfo)
        {
            return new WaveFormat(streamInfo.SampleRate, streamInfo.BitsPerSample,
                streamInfo.Channels);
        }

        private static void SkipId3v2(Stream stream)
        {
            while (true)
            {
                long pos = stream.Position;
                var header = new byte[10];
                if (stream.Read(header, 0, 10) < 10) { stream.Position = pos; return; }
                if (header[0] != (byte)'I' || header[1] != (byte)'D' || header[2] != (byte)'3')
                { stream.Position = pos; return; }
                int size = ((header[6] & 0x7F) << 21) | ((header[7] & 0x7F) << 14)
                    | ((header[8] & 0x7F) << 7) | (header[9] & 0x7F);
                stream.Position = pos + 10 + size + ((header[5] & 0x10) != 0 ? 10 : 0);
            }
        }

        /// <summary>
        ///     Reads a sequence of bytes from the <see cref="FlacFile" /> and advances the position within the stream by the
        ///     number of bytes read.
        /// </summary>
        /// <param name="buffer">
        ///     An array of bytes. When this method returns, the <paramref name="buffer" /> contains the specified
        ///     byte array with the values between <paramref name="offset" /> and (<paramref name="offset" /> +
        ///     <paramref name="count" /> - 1) replaced by the bytes read from the current source.
        /// </param>
        /// <param name="offset">
        ///     The zero-based byte offset in the <paramref name="buffer" /> at which to begin storing the data
        ///     read from the current stream.
        /// </param>
        /// <param name="count">The maximum number of bytes to read from the current source.</param>
        /// <returns>The total number of bytes read into the buffer.</returns>
        public override int Read(byte[] buffer, int offset, int count)
        {
            CheckForDisposed();

            int read = 0;
            count -= (count % WaveFormat.BlockAlign);

            lock (_bufferLock)
            {
                read += GetOverflows(buffer, ref offset, count);

                while (read < count)
                {
                    FlacFrame frame = Frame;
                    if (frame == null)
                        return read;

                    while (!frame.NextFrame())
                    {
                        var scan = _scan;
                        if (scan?.Frames == null)
                        {
                            // Frame index 未掃完/掃唔到：順序解碼
                            // 去到壞 frame/EOF 就停，唔好喺度
                            // 無限 loop 等 index。
                            return read;
                        }
                        //go to next frame
                        if (++_frameIndex >= scan.Frames.Count)
                            return read;
                        _stream.Position = scan.Frames[_frameIndex].StreamOffset;
                    }
                    _frameIndex++;

                    int bufferlength = frame.GetBuffer(ref _overflowBuffer);
                    int bytesToCopy = Math.Min(count - read, bufferlength);
                    Array.Copy(_overflowBuffer, 0, buffer, offset, bytesToCopy);
                    read += bytesToCopy;
                    offset += bytesToCopy;

                    _overflowCount = ((bufferlength > bytesToCopy) ? (bufferlength - bytesToCopy) : 0);
                    _overflowOffset = ((bufferlength > bytesToCopy) ? (bytesToCopy) : 0);
                }
            }
_position += read;

            return read;
        }

        private int GetOverflows(byte[] buffer, ref int offset, int count)
        {
            if (_overflowCount != 0 && _overflowBuffer != null && count > 0)
            {
                int bytesToCopy = Math.Min(count, _overflowCount);
                Array.Copy(_overflowBuffer, _overflowOffset, buffer, offset, bytesToCopy);

                _overflowCount -= bytesToCopy;
                _overflowOffset += bytesToCopy;
                offset += bytesToCopy;
                return bytesToCopy;
            }
            return 0;
        }

private long _position;
        private bool _disposed;

        /// <summary>
        ///     Gets or sets the position of the <see cref="FlacFile" /> in bytes.
        /// </summary>
        public override long Position
        {
            get
            {
                if (_disposed)
                    return 0;

                lock (_bufferLock)
                {
                    // Frame index 未掃完都照報順序解碼位置，
                    // 進度/結尾判定唔使等 prescan。
                    return _position;
                }
            }
            set
            {
                CheckForDisposed();

                // Seek 要 frame index：未掃完就等背景掃描完成
                // 先跳（正常播放唔經呢度，唔受影響；用戶啱啱
                // 切歌即刻拉進度先會等埋嗰少少）。
                _scanReady.Wait();
                if (!CanSeek || _scan.Frames == null)
                    return;
                lock (_bufferLock)
                {
                    value = Math.Max(Math.Min(value, Length), 0);
                    value -= (value % WaveFormat.BlockAlign);

                    for (int i = 0; i < _scan.Frames.Count; i++)
                    {
                        if ((value / WaveFormat.BlockAlign) <= _scan.Frames[i].SampleOffset)
                        {
                            if (i != 0)
                                i--;

                            _stream.Position = _scan.Frames[i].StreamOffset;
                            _frameIndex = i;
                            if (_stream.Position >= _stream.Length)
                                throw new EndOfStreamException("Stream got EOF.");
_position = _scan.Frames[i].SampleOffset * WaveFormat.BlockAlign;
                            _overflowCount = 0;
                            _overflowOffset = 0;

                            int diff = (int) (value - Position);
                            diff -= (diff % WaveFormat.BlockAlign);
                            if (diff > 0)
                            {
                                ReadAndDiscard(diff);
                            }

                            return;
                        }
                    }
                    // 目標喺最後一 frame 之後（拉去最後幾秒）：
                    // 去最後一 frame 再讀走差額，唔好唔郁。
                    if (_scan.Frames.Count > 0)
                    {
                        int last = _scan.Frames.Count - 1;
                        _stream.Position = _scan.Frames[last].StreamOffset;
                        _frameIndex = last;
                        _position = _scan.Frames[last].SampleOffset * WaveFormat.BlockAlign;
                        _overflowCount = 0;
                        _overflowOffset = 0;
                        int diff = (int)(value - _position);
                        diff -= (diff % WaveFormat.BlockAlign);
                        if (diff > 0) ReadAndDiscard(diff);
                    }
                }
            }
        }

        /// <summary>
        ///     Gets the length of the <see cref="FlacFile" /> in bytes.
        /// </summary>
        public override long Length
        {
            get
            {
                if (_disposed)
                    return 0;
                // STREAMINFO 嘅 total samples 係編碼器寫死嘅
                // 精確總長（0 = 未知先退回 prescan）。prescan
                // 係掃 sync pattern 搵 frame header 加總，
                // 漏掃 frame 嗰陣總長會短幾秒，攞嚟計結尾
                // 觸發淡入淡出即係提早幾秒 cut 走尾巴。Index
                // 未掃完嗰陣 STREAMINFO 有數就照用，唔使等。
                long totalSamples = _streamInfo.TotalSamples > 0
                    ? _streamInfo.TotalSamples
                    : _scan?.TotalSamples ?? 0;
                return totalSamples > 0
                    ? totalSamples * WaveFormat.BlockAlign
                    : -1;
            }
        }

        /// <summary>
        ///     Disposes the <see cref="FlacFile" /> instance and disposes the underlying stream.
        /// </summary>
        // WaveStream.Dispose() calls Dispose(bool) below.

        /// <summary>
        ///     Disposes the <see cref="FlacFile" /> instance and disposes the underlying stream.
        /// </summary>
        /// <param name="disposing">
        ///     True to release both managed and unmanaged resources; false to release only unmanaged
        ///     resources.
        /// </param>
        protected override void Dispose(bool disposing)
        {
            lock (_bufferLock)
            {
                if (!_disposed)
                {
                    if (_frame != null)
                    {
                        _frame.Dispose();
                        _frame = null;
                    }

                    if (_stream != null && true && _closeStream)
                        _stream.Dispose();

                    _disposed = true;
                }
            }
        }

        private void ReadAndDiscard(int count)
        {
            var buf = new byte[Math.Min(count, 65536)];
            int remaining = count;
            while (remaining > 0)
            {
                int read = Read(buf, 0, Math.Min(buf.Length, remaining));
                if (read <= 0) break;
                remaining -= read;
            }
        }

        private void CheckForDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(GetType().FullName);
        }

        /// <summary>
        ///     Destructor which calls the <see cref="Dispose(bool)" /> method.
        /// </summary>
        ~FlacFile()
        {
            Dispose(false);
        }
    }
}