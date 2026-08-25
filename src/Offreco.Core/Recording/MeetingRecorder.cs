using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Offreco.Core.Recording;

/// <summary>
/// WASAPI によるマイク録音。16kHz / モノラル / 16bit の wav を逐次書き出す。
///
/// 録音は本アプリケーションで唯一やり直しの効かない処理である（docs/02 の6.4）。
/// 実装の優先順位は録音が最上位であり、処理速度より安定性を優先する（docs/04 の6.1）。
/// </summary>
public sealed class MeetingRecorder : IDisposable
{
    /// <summary>文字起こし段が要求する形式（docs/02 の6.2）。</summary>
    public const int TargetSampleRate = 16_000;
    public const int TargetChannels = 1;
    public const int TargetBitsPerSample = 16;
    private const int TargetBytesPerSecond = TargetSampleRate * TargetChannels * (TargetBitsPerSample / 8);

    /// <summary>
    /// 逐次書き出しの間隔（docs/04 の6.3）。
    /// 短くすると I/O が増え、長くすると異常終了で失う範囲が広がる。
    /// 10秒を目安とし、60秒を超えてはならない。
    /// </summary>
    public static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(10);

    /// <summary>録音1件の上限（docs/02 の6.3）。</summary>
    public static readonly TimeSpan MaxDuration = TimeSpan.FromHours(3);

    /// <summary>上限に対応するデータ部のバイト数。</summary>
    private static readonly long MaxBytes = (long)MaxDuration.TotalSeconds * TargetBytesPerSecond;

    private readonly object _gate = new();
    private WasapiRecorder? _capture;
    private FileStream? _file;
    private BufferedWaveProvider? _buffer;
    private IWaveProvider? _pipeline;
    private byte[] _readBuffer = new byte[16384];
    private DateTime _lastFlush = DateTime.UtcNow;
    private long _dataBytes;
    private bool _disposed;

    /// <summary>直近の入力レベル（0.0〜1.0）。無音のまま録り続ける事故を防ぐ唯一の手段（docs/02 の6.5）。</summary>
    public float InputLevel { get; private set; }

    /// <summary>録音済みの長さ。</summary>
    public TimeSpan Elapsed => TimeSpan.FromSeconds((double)_dataBytes / TargetBytesPerSecond);

    public string? OutputPath { get; private set; }
    public bool IsRecording { get; private set; }

    /// <summary>録音が異常停止した場合に通知される。呼び出し側は利用者へ即座に提示すること。</summary>
    public event EventHandler<Exception>? Failed;

    /// <summary>上限（3時間）に達して自動停止した場合に通知される。</summary>
    public event EventHandler? LimitReached;

    /// <summary>利用可能な録音デバイス。既定のデバイスが意図したマイクとは限らない（docs/04 の6.2）。</summary>
    public static IReadOnlyList<AudioDevice> GetDevices()
    {
        using var enumerator = new MMDeviceEnumerator();
        string? defaultId = null;
        try
        {
            using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            defaultId = def.ID;
        }
        catch (Exception)
        {
            // 録音デバイスが1台も無い環境では既定デバイスを取得できない。これは異常ではない。
            // マイクの有無は動作可否の判定条件に含めない（docs/02 の3.1・3.3）。
        }

        var list = new List<AudioDevice>();
        foreach (var d in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            using (d) list.Add(new AudioDevice(d.ID, d.FriendlyName, d.ID == defaultId));
        }
        return list;
    }

    /// <summary>
    /// 録音を開始する。<paramref name="outputPath"/> には 16kHz/モノラル/16bit の wav が書かれる。
    /// </summary>
    /// <param name="deviceId">録音デバイスの ID。null なら既定デバイス。</param>
    public void Start(string outputPath, string? deviceId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_gate)
        {
            if (IsRecording) throw new InvalidOperationException("既に録音中である。");

            var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            using var enumerator = new MMDeviceEnumerator();
            var device = deviceId is null
                ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)
                : enumerator.GetDevice(deviceId);

            _capture = new WasapiRecorderBuilder()
                .WithDevice(device)
                .WithSharedMode()          // 排他モードにしない。他アプリの音声を止めてしまう
                .WithCommunicationsMode()  // 会議用途。既定の通信デバイスの扱いに合わせる
                .WithEventSync()
                .Build();

            // 取り込みはデバイスの既定形式で行い、目標形式へは自前で変換する。
            // 変換を完全なマネージド実装に閉じることで、ARM64 でのネイティブ依存を避ける。
            _buffer = new BufferedWaveProvider(_capture.WaveFormat, TimeSpan.FromSeconds(5))
            {
                DiscardOnBufferOverflow = true
            };
            _pipeline = BuildPipeline(_buffer);

            _file = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            WavHeader.WritePlaceholder(_file, TargetSampleRate, TargetChannels, TargetBitsPerSample);

            OutputPath = outputPath;
            _dataBytes = 0;
            _lastFlush = DateTime.UtcNow;
            InputLevel = 0f;

            _capture.DataAvailable += OnDataAvailable;
            _capture.RecordingStopped += OnRecordingStopped;
            _capture.StartRecording();
            IsRecording = true;
        }
    }

    /// <summary>録音を停止し、wav ヘッダを確定させる。</summary>
    public void Stop()
    {
        WasapiRecorder? capture;
        lock (_gate)
        {
            if (!IsRecording) return;
            IsRecording = false;
            capture = _capture;
        }
        capture?.StopRecording();
    }

    private static IWaveProvider BuildPipeline(BufferedWaveProvider source)
    {
        ISampleProvider samples = source.ToSampleProvider();

        // 多チャンネルはモノラルへ落とす。
        if (samples.WaveFormat.Channels == 2)
        {
            samples = new StereoToMonoSampleProvider(samples) { LeftVolume = 0.5f, RightVolume = 0.5f };
        }
        else if (samples.WaveFormat.Channels > 2)
        {
            samples = new MultiplexingSampleProvider([samples], 1);
        }

        // WDL のリサンプラは完全なマネージド実装である。
        // MediaFoundation を使わないのは、ARM64 でのネイティブ依存を持ち込まないためである。
        if (samples.WaveFormat.SampleRate != TargetSampleRate)
        {
            samples = new WdlResamplingSampleProvider(samples, TargetSampleRate);
        }

        return new SampleToWaveProvider16(samples);
    }

    private void OnDataAvailable(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        bool limitReached = false;
        try
        {
            lock (_gate)
            {
                if (!IsRecording || _buffer is null || _pipeline is null || _file is null) return;

                // 無音フラグが立っている区間は 0 が来る。レベル表示のためにそのまま扱う。
                InputLevel = PeakOf(buffer, _capture!.WaveFormat);
                _buffer.AddSamples(buffer);

                DrainPipeline();

                // 逐次フラッシュ。異常終了で失う範囲を FlushInterval に限定する。
                if (DateTime.UtcNow - _lastFlush >= FlushInterval)
                {
                    _file.Flush(flushToDisk: true);
                    _lastFlush = DateTime.UtcNow;
                }

                if (_dataBytes >= MaxBytes)
                {
                    IsRecording = false;
                    limitReached = true;
                }
            }
        }
        catch (Exception ex)
        {
            // 録音の失敗は最も重い。握り潰さず、即座に呼び出し側へ通知する（docs/04 の10.4）。
            IsRecording = false;
            Failed?.Invoke(this, ex);
            return;
        }

        if (limitReached)
        {
            _capture?.StopRecording();
            LimitReached?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// 変換段から取り出せるだけ取り出してファイルへ書く。呼び出し側で _gate を保持していること。
    ///
    /// **取り出し量はバッファ済みの入力量から算出する。**
    /// <see cref="BufferedWaveProvider"/> は既定（<c>ReadFully = true</c>）でバッファが空でも
    /// 無音を詰めて要求量を返すため、「返り値が 0 になるまで読む」形にすると終了条件が成立せず、
    /// 無音を書き続けてディスクを埋める（実測で 9.2GB を生成した）。
    ///
    /// 一方 <c>ReadFully = false</c> にすると、変換段が短い読み出しを入力の終端と解釈して
    /// 以後 0 を返し続け、録音がほぼ空になる（実測で6秒の録音が 320 バイトになった）。
    ///
    /// **どちらの既定にも頼らず、取り出し量を自分で決めるのが正しい。**
    /// </summary>
    private void DrainPipeline()
    {
        if (_buffer is null || _pipeline is null || _file is null) return;

        int inputRate = _buffer.WaveFormat.AverageBytesPerSecond;
        if (inputRate <= 0) return;

        // バッファ済みの入力秒数に対応する出力バイト数。取りすぎて無音を混ぜないよう、
        // ブロック境界へ切り下げたうえで安全側に丸める。
        double bufferedSeconds = (double)_buffer.BufferedBytes / inputRate;
        int available = (int)(bufferedSeconds * TargetBytesPerSecond);
        available -= available % (TargetChannels * (TargetBitsPerSample / 8));

        while (available > 0 && _dataBytes < MaxBytes)
        {
            int want = Math.Min(available, _readBuffer.Length);
            int read = _pipeline.Read(_readBuffer.AsSpan(0, want));
            if (read <= 0) break;

            _file.Write(_readBuffer, 0, read);
            _dataBytes += read;
            available -= read;
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        lock (_gate)
        {
            if (_file is not null)
            {
                // 残りを吐き出してからヘッダを確定させる。
                try { DrainPipeline(); }
                catch (Exception)
                {
                    // 末尾の取りこぼしより、ヘッダを確定させることを優先する。
                }

                WavHeader.FinalizeSizes(_file, _dataBytes);
                _file.Flush(flushToDisk: true);
                _file.Dispose();
                _file = null;
            }

            _capture?.Dispose();
            _capture = null;
            _buffer = null;
            _pipeline = null;
            IsRecording = false;
        }

        if (e.Exception is not null) Failed?.Invoke(this, e.Exception);
    }

    private static float PeakOf(ReadOnlySpan<byte> buffer, WaveFormat format)
    {
        if (buffer.Length == 0) return 0f;

        float peak = 0f;
        if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
        {
            for (int i = 0; i + 4 <= buffer.Length; i += 4)
                peak = Math.Max(peak, Math.Abs(BitConverter.ToSingle(buffer.Slice(i, 4))));
        }
        else if (format.BitsPerSample == 16)
        {
            for (int i = 0; i + 2 <= buffer.Length; i += 2)
                peak = Math.Max(peak, Math.Abs(BitConverter.ToInt16(buffer.Slice(i, 2)) / 32768f));
        }
        return Math.Min(peak, 1f);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Stop(); }
        catch (Exception) { /* 破棄中の例外は伝播させない */ }
        _capture?.Dispose();
        _file?.Dispose();
    }
}

/// <param name="IsDefault">既定デバイスであるか。既定が意図したマイクとは限らない。</param>
public sealed record AudioDevice(string Id, string Name, bool IsDefault);
