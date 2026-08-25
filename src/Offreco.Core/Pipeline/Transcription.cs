using System.Text.Json;
using Offreco.Core.Meetings;

namespace Offreco.Core.Pipeline;

/// <summary>音声整形（docs/04 の4.3）。ffmpeg を1回起動し、16kHz・モノラル・16bit の wav へ変換する。</summary>
public sealed class AudioConverter(ToolPaths tools)
{
    /// <summary>ffmpeg の応答待ちの上限。変換は音声長に依らず短時間で終わるため、固定値で足りる。</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    public async Task<string> PrepareAsync(string input, string output, CancellationToken ct = default)
    {
        // 原本を変更しない。変換結果は作業領域へ置く（docs/04 の4.3）。
        var r = await ProcessRunner.RunAsync(tools.Ffmpeg,
            ["-y", "-i", input, "-ar", "16000", "-ac", "1", "-c:a", "pcm_s16le", "-f", "wav", output],
            Timeout, ct);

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

        // **whisper.cpp は無応答になることがある。** 実機検証で、無音に近い極端に短い音声を
        // 与えたところ、全コアを使い切ったまま数分間戻らなかった。60分・600秒の実音声では
        // 一度も起きていないが、上限が無いと利用者から見て「固まった」状態になる。
        //
        // 実測の最悪値（medium・エミュレーション、実時間の1.398倍）に大きめの余裕を持たせる。
        // 極端に短い音声でも、下限（120秒）より早く諦めることはない。
        var audioSeconds = WavFile.DurationSeconds(wavPath);
        var timeout = TimeSpan.FromSeconds(Math.Max(120, audioSeconds * 5));

        var r = await ProcessRunner.RunAsync(tools.WhisperCli,
        [
            "-m", tools.WhisperModel,
            "-f", wavPath,
            "-l", "ja",                                   // 日本語のみを対象とする
            "-t", Environment.ProcessorCount.ToString(),  // **必須。既定の4スレッドでは1.7倍遅くなる**
            "-np",                                        // 標準出力への全文出力を抑止する
            "-oj",                                        // 時刻付きの構造化出力
            "-of", outBase
        ], timeout, ct);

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
