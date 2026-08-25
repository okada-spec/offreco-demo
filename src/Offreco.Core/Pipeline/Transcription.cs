using System.Text.Json;
using Offreco.Core.Meetings;

namespace Offreco.Core.Pipeline;

/// <summary>音声整形（docs/04 の4.3）。ffmpeg を1回起動し、16kHz・モノラル・16bit の wav へ変換する。</summary>
public sealed class AudioConverter(ToolPaths tools)
{
    public async Task<string> PrepareAsync(string input, string output, CancellationToken ct = default)
    {
        // 原本を変更しない。変換結果は作業領域へ置く（docs/04 の4.3）。
        var r = await ProcessRunner.RunAsync(tools.Ffmpeg,
            ["-y", "-i", input, "-ar", "16000", "-ac", "1", "-c:a", "pcm_s16le", "-f", "wav", output], ct);

        if (r.ExitCode != 0)
        {
            // 標準エラー出力を保持し、利用者へ提示する（docs/04 の10.4）。
            var tail = string.Join('\n', r.StdErr.Split('\n').TakeLast(6));
            throw new InvalidOperationException($"音声の変換に失敗した（ffmpeg 終了コード {r.ExitCode}）。\n{tail}");
        }
        return output;
    }
}

/// <summary>文字起こし（docs/04 の4.4）。whisper.cpp を1回起動し、時刻付きの出力を得る。</summary>
public sealed class Transcriber(ToolPaths tools)
{
    public async Task<IReadOnlyList<TranscriptSegment>> TranscribeAsync(
        string wavPath, CancellationToken ct = default)
    {
        var outBase = Path.Combine(Path.GetDirectoryName(wavPath)!, "transcript-raw");

        var r = await ProcessRunner.RunAsync(tools.WhisperCli,
        [
            "-m", tools.WhisperModel,
            "-f", wavPath,
            "-l", "ja",                                   // 日本語のみを対象とする
            "-t", Environment.ProcessorCount.ToString(),  // **必須。既定の4スレッドでは1.7倍遅くなる**
            "-np",                                        // 標準出力への全文出力を抑止する
            "-oj",                                        // 時刻付きの構造化出力
            "-of", outBase
        ], ct);

        if (r.ExitCode != 0)
        {
            var tail = string.Join('\n', r.StdErr.Split('\n').TakeLast(6));
            throw new InvalidOperationException($"文字起こしに失敗した（whisper 終了コード {r.ExitCode}）。\n{tail}");
        }

        var jsonPath = outBase + ".json";
        if (!File.Exists(jsonPath))
            throw new InvalidOperationException($"文字起こしの出力が見つからない: {jsonPath}");

        var segments = Parse(File.ReadAllText(jsonPath));
        try { File.Delete(jsonPath); } catch (IOException) { /* 残っても害はない */ }
        return segments;
    }

    /// <summary>whisper.cpp の JSON 出力からセグメント列を作る。単位はそのまま使い、再分割しない。</summary>
    private static List<TranscriptSegment> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<TranscriptSegment>();

        if (!doc.RootElement.TryGetProperty("transcription", out var items)) return list;

        int id = 0;
        foreach (var item in items.EnumerateArray())
        {
            var text = item.TryGetProperty("text", out var t) ? (t.GetString() ?? "").Trim() : "";
            if (text.Length == 0) continue;

            long fromMs = 0, toMs = 0;
            if (item.TryGetProperty("offsets", out var offsets))
            {
                if (offsets.TryGetProperty("from", out var f)) fromMs = f.GetInt64();
                if (offsets.TryGetProperty("to", out var to)) toMs = to.GetInt64();
            }

            list.Add(new TranscriptSegment(
                id++, TimeSpan.FromMilliseconds(fromMs), TimeSpan.FromMilliseconds(toMs), text));
        }
        return list;
    }
}
