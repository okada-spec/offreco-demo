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

        // **`-mc 0` と `-sns` は必須（T-33、実会議の録音で発見）。**
        // 既定（`-mc -1`＝直前の文字起こし結果を次のウィンドウの文脈として渡す）では、
        // 一度誤って「(笑い声)」等の非発話トークンを出力すると、その誤りが次の文脈に
        // 混入し、以後ずっと同じ文言を繰り返すループに陥ることがある。実会議の23分の
        // 録音で実際に発生し、6:33以降の16分（全体の72%）が「(笑い声)。」の繰り返しに
        // 置き換わり、黙って（エラーを返さずに）内容が失われた。
        // `-mc 0`（文脈の持ち越しを止める）と `-sns`（非発話トークンの抑止）を加えると
        // 同じ録音で再現しなくなった（実測、`poc/README.md` 6章）。
        var r = await ProcessRunner.RunAsync(tools.WhisperCli,
        [
            "-m", tools.WhisperModel,
            "-f", wavPath,
            "-l", "ja",                                   // 日本語のみを対象とする
            "-t", Environment.ProcessorCount.ToString(),  // **必須。既定の4スレッドでは1.7倍遅くなる**
            "-np",                                        // 標準出力への全文出力を抑止する
            "-oj",                                        // 時刻付きの構造化出力
            "-ojf",                                        // トークン単位の確信度を含める（低信頼区間の検出、下記参照）
            "-mc", "0",                                   // **必須。文脈の持ち越しを止める**（下記参照）
            "-sns",                                        // 非発話トークン（「(笑い声)」等）を抑止する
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

        var segments = CollapseRepeatedRuns(Parse(File.ReadAllText(jsonPath)));
        try { File.Delete(jsonPath); } catch (IOException) { /* 残っても害はない */ }
        return segments;
    }

    /// <summary>
    /// whisper.cpp が暴走し、同一文言を連続して出力し続けた区間を1件へ畳み込む（T-33、実会議の録音で発見）。
    ///
    /// **`-mc 0`（文脈の持ち越し停止）と `-sns`（非発話トークンの抑止）を指定しても、
    /// それ以外の文言で同じ暴走が起きることがある。** 実会議23分の録音で、"(笑い声)"以外の
    /// 文言（例：ある一文が10回以上一言一句同じまま）が連続して出力される区間が、small・medium
    /// のいずれのモデルでも再現した。**モデルを大きくしても解消しない**ため、モデル選択では
    /// 直せない（T-21・T-33）。
    ///
    /// 実際の会話でこの繰り返しは起こり得ないため、**3件以上連続して高い類似度（バイグラムの
    /// Jaccard係数 ≥ 0.80。5.4 の重複判定と同じ基準）を示す区間を1件へ畳み込む。** LLM段への
    /// 汚染（同じ誤りが繰り返し入力され、あたかも強調された発言のように抽出される）と、
    /// タイムライン上の水増しを防ぐ。
    ///
    /// **完全な解決ではない。** 畳み込みは繰り返しの水増しを防ぐだけであり、そもそもの
    /// 誤認識（畳み込み後に残る1件）はそのまま残る。暴走の引き金（音声側の要因）は未特定であり、
    /// T-33 は解消済みとしない。
    /// </summary>
    private static List<TranscriptSegment> CollapseRepeatedRuns(List<TranscriptSegment> segments)
    {
        if (segments.Count == 0) return segments;

        var result = new List<TranscriptSegment>();
        int i = 0;
        while (i < segments.Count)
        {
            // segments[i] を基準に、類似度0.80以上が連続する末尾（exclusive）を探す。
            var anchor = Bigrams(Normalize(segments[i].Text));
            int j = i + 1;
            while (j < segments.Count && Similarity(anchor, Bigrams(Normalize(segments[j].Text))) >= 0.80)
                j++;

            int runLength = j - i;
            if (runLength >= 3)
            {
                // 3件以上の暴走区間。1件へ畳み込む（開始は最初、終了は最後、本文は最初の1件分のみ）。
                // **RepeatCollapsed を立てる。** 暴走は自己強化的で確信度がむしろ高く出ることがあり
                // （実測、T-33）、AvgLogProb のしきい値だけでは検出できないため、検出済みの畳み込みで
                // あることを別途フラグとして残す（`Meetings/Models.cs` の `TranscriptSegment.IsLowConfidence`）。
                var worst = segments.Skip(i).Take(runLength).Min(s => s.AvgLogProb);
                result.Add(segments[i] with
                {
                    Id = result.Count, End = segments[j - 1].End,
                    RepeatCollapsed = true, AvgLogProb = worst
                });
            }
            else
            {
                // 1〜2件の一致は通常の相槌の繰り返し等もあり得るため、畳み込まずそのまま残す。
                for (int k = i; k < j; k++) result.Add(segments[k] with { Id = result.Count });
            }
            i = j;
        }
        return result;
    }

    private static string Normalize(string s) =>
        new([.. s.Where(c => !char.IsWhiteSpace(c) && !char.IsPunctuation(c))]);

    private static HashSet<string> Bigrams(string s)
    {
        var set = new HashSet<string>();
        if (s.Length == 1) { set.Add(s); return set; }
        for (int i = 0; i + 2 <= s.Length; i++) set.Add(s.Substring(i, 2));
        return set;
    }

    /// <summary>文字バイグラムの Jaccard 係数。日本語は語の区切りが無いため、文字単位で見る（5.4 と同じ考え方）。</summary>
    private static double Similarity(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        int intersection = a.Count <= b.Count ? a.Count(b.Contains) : b.Count(a.Contains);
        int union = a.Count + b.Count - intersection;
        return union == 0 ? 0 : (double)intersection / union;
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
                id++, TimeSpan.FromMilliseconds(fromMs), TimeSpan.FromMilliseconds(toMs), text,
                AvgLogProb: AverageLogProb(item)));
        }
        return list;
    }

    /// <summary>
    /// トークン平均対数確率（`-ojf`が出力する`tokens[].p`から算出。T-33）。
    ///
    /// **確信度の指標であり、暴走ループの検出には使えない。** 暴走は自己強化的であり、
    /// むしろ高い確信度で出力されることがある（実測：同一文言を50回繰り返した区間の
    /// 平均対数確率は、正常な区間の中央値より高かった）。暴走の検出は
    /// <see cref="CollapseRepeatedRuns"/> が別に担う。この値は、暴走ではない、
    /// 通常の意味で確信度が低い区間（雑音・不明瞭な発話等）を検出するためのものである。
    ///
    /// 特殊トークン（`[_BEG_]` 等）は本文の確信度と無関係なため除外する。
    /// </summary>
    private static double AverageLogProb(JsonElement item)
    {
        if (!item.TryGetProperty("tokens", out var tokens) || tokens.GetArrayLength() == 0)
            return double.NaN;

        double sum = 0;
        int count = 0;
        foreach (var tok in tokens.EnumerateArray())
        {
            var tokText = tok.TryGetProperty("text", out var tt) ? tt.GetString() ?? "" : "";
            if (tokText.StartsWith("[_")) continue;
            if (!tok.TryGetProperty("p", out var pEl)) continue;

            sum += Math.Log(Math.Max(pEl.GetDouble(), 1e-9));
            count++;
        }
        return count == 0 ? double.NaN : sum / count;
    }
}
