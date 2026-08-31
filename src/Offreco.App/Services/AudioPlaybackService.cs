using System.IO;
using NAudio.Wave;

namespace Offreco.App.Services;

/// <summary>
/// 根拠時刻からの音声再生（UX改善、2026-09-01）。
///
/// **以前の「▶」ボタンは実は音声を再生せず、文字起こし欄の該当行へスクロールする
/// だけだった。** アイコンが「再生」を示すのに機能が伴っておらず、原本の録音で
/// 文字起こしの真偽を確認できないという指摘を受けて実装した（T-33、02の10.2の
/// 「人が確認する」前提を実際に支える機能）。
///
/// NAudio は録音（`MeetingRecorder`）で既に依存済みであり、追加の依存は無い。
/// </summary>
public sealed class AudioPlaybackService : IDisposable
{
    private AudioFileReader? _reader;
    private WaveOut? _output;

    /// <summary>再生が終端に達した、または <see cref="Stop"/> が呼ばれた。</summary>
    public event Action? Stopped;

    /// <summary>録音原本（<paramref name="wavPath"/>）を、<paramref name="startAt"/>から再生する。</summary>
    public void Play(string wavPath, TimeSpan startAt)
    {
        Stop();

        if (!File.Exists(wavPath)) throw new FileNotFoundException("録音原本が見つからない。", wavPath);

        _reader = new AudioFileReader(wavPath);
        // 開始位置が録音長を超える場合は末尾扱いにする（暴走ループの畳み込みで
        // 秒数がずれても、例外で落ちないようにする）。
        var clamped = startAt < _reader.TotalTime ? startAt : _reader.TotalTime;
        _reader.CurrentTime = clamped < TimeSpan.Zero ? TimeSpan.Zero : clamped;

        _output = new WaveOut();
        _output.Init(_reader);
        _output.PlaybackStopped += (_, _) => Stopped?.Invoke();
        _output.Play();
    }

    public void Stop()
    {
        _output?.Stop();
        _output?.Dispose();
        _output = null;
        _reader?.Dispose();
        _reader = null;
    }

    public void Dispose() => Stop();
}
