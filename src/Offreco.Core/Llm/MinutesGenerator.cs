using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Offreco.Core.Meetings;

namespace Offreco.Core.Llm;

/// <summary>
/// 議事録生成（docs/04 の5章）。map 方式で分割し、統合に LLM を使わない。
///
/// **LLM に時刻を書かせない。** セグメント ID を返させ、時刻は機械が引く。
/// これにより幻覚した時刻が議事録に入る経路が塞がれる（docs/04 の5.3）。
/// </summary>
public sealed class MinutesGenerator(OllamaClient ollama, PromptSet prompts, string model = "gemma4:latest")
{
    /// <summary>チャンクの目安トークン数（docs/04 の5.3）。具体値は T-27。</summary>
    public int ChunkTargetTokens { get; init; } = 2500;

    /// <summary>前チャンクの末尾を何セグメント重ねるか。話題の切れ目をまたぐ決定を落とさないため。</summary>
    public int OverlapSegments { get; init; } = 2;

    public string ModelRef => model;
    public string PromptRef => prompts.Reference;

    public sealed record Progress(int ChunkIndex, int ChunkCount, int ItemsSoFar, double ReadTps);

    public async Task<IReadOnlyList<MinutesItem>> GenerateAsync(
        IReadOnlyList<TranscriptSegment> segments,
        IProgress<Progress>? progress = null,
        CancellationToken ct = default)
    {
        if (segments.Count == 0) return [];

        var byId = segments.ToDictionary(s => s.Id);
        var chunks = Split(segments);
        var collected = new List<MinutesItem>();
        var failures = new List<string>();

        for (int i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            var body = string.Join('\n', chunk.Select(s => $"[{s.Id}] {s.Text}"));

            // 想定トークン数から num_ctx を決める。
            // **日本語は1文字あたり約 0.55 トークン**（実測。docs/01 の付録B.7）。
            // 安全側に 0.7 を用いる。過大に見積もっても num_ctx が少し大きくなるだけである。
            int estimated = (int)((prompts.System.Length + body.Length) * 0.7) + 512;
            int numCtx = Math.Max(2048, (int)Math.Ceiling(estimated / 512.0) * 512);

            var request = new GenerateRequest
            {
                Model = model,
                System = prompts.System,
                Prompt = body,
                Think = false,
                Format = MinutesSchema,
                KeepAlive = 300,
                Options = new GenerateOptions { NumCtx = numCtx, NumPredict = 2048, Temperature = 0.2 }
            };

            var result = await ollama.GenerateAsync(request, ct);

            // **切り捨ての検証を省いてはならない**（docs/04 の5.2）。
            if (IsTruncated(result.PromptEvalCount, estimated, numCtx))
            {
                failures.Add(
                    $"チャンク {i + 1}: 入力が切り捨てられた疑いがある" +
                    $"（見積もり {estimated} トークンに対し {result.PromptEvalCount} しか読まれていない）");
            }

            var (items, error) = ParseItems(result.Response, chunk, byId);
            if (error is not null) failures.Add($"チャンク {i + 1}: {error}");
            collected.AddRange(items);

            progress?.Report(new Progress(i + 1, chunks.Count, collected.Count, result.ReadTokensPerSecond));
        }

        if (failures.Count > 0)
        {
            // **黙って捨ててはならない**（docs/04 の5.5）。呼び出し側へ伝える。
            Failures = failures;
        }

        return Reduce(collected);
    }

    /// <summary>
    /// 入力が切り捨てられたかを判定する（docs/04 の5.2）。
    ///
    /// **見積もりとの比だけで判定してはならない。** 文字数からトークン数への換算には
    /// 2倍近い幅があり（日本語 0.55／英数字の記法 0.3 前後）、比だけを見ると
    /// 正常な処理を誤検出する。実際に誤検出した。
    ///
    /// **切り捨ての実際の兆候は「既定の上限で頭打ちになること」である。**
    /// `num_ctx` が効いていない場合、読み込み量は約 2,051 トークンで止まる。
    /// </summary>
    private static bool IsTruncated(int actual, int estimated, int numCtx)
    {
        // 既定の上限付近で頭打ち。これが切り捨ての決定的な兆候である。
        const int DefaultCap = 2048;
        if (numCtx > DefaultCap + 512 && Math.Abs(actual - DefaultCap) <= 64) return true;

        // 指定した num_ctx で頭打ちになっている場合も、入力が入りきっていない。
        if (actual >= numCtx - 8) return true;

        // 換算の幅を踏まえても説明がつかないほど少ない場合。
        return actual < estimated * 0.25;
    }

    /// <summary>パースまたは切り捨てで問題があったチャンクの記録。利用者へ提示すること。</summary>
    public IReadOnlyList<string> Failures { get; private set; } = [];

    /// <summary>セグメント列を、セグメントの途中で切らずにまとめる（docs/04 の5.3）。</summary>
    private List<List<TranscriptSegment>> Split(IReadOnlyList<TranscriptSegment> segments)
    {
        var chunks = new List<List<TranscriptSegment>>();
        var current = new List<TranscriptSegment>();
        int chars = 0;
        int targetChars = (int)(ChunkTargetTokens / 0.55);   // 日本語の実測値（docs/01 の付録B.7）

        foreach (var s in segments)
        {
            current.Add(s);
            chars += s.Text.Length + 8;   // ID 表記の分

            if (chars >= targetChars)
            {
                chunks.Add(current);
                // 重なりを持たせる。話題の切れ目をまたぐ決定を落とさないため。
                current = current.TakeLast(Math.Min(OverlapSegments, current.Count)).ToList();
                chars = current.Sum(x => x.Text.Length + 8);
            }
        }
        if (current.Count > 0 && (chunks.Count == 0 || current.Count > OverlapSegments)) chunks.Add(current);
        return chunks;
    }

    /// <summary>統合（docs/04 の5.4）。**LLM を使わない。** 重複除去は機械で足りる。</summary>
    private static List<MinutesItem> Reduce(List<MinutesItem> items)
    {
        var seen = new HashSet<string>();
        var result = new List<MinutesItem>();

        foreach (var item in items.OrderBy(i => i.EvidenceAt))
        {
            // 同一セグメントを根拠とし、本文が一致する項目はまとめる。
            var key = $"{item.Kind}|{item.EvidenceSegmentId}|{Normalize(item.Text)}";
            if (seen.Add(key)) result.Add(item);
        }
        return result;
    }

    private static string Normalize(string s) =>
        new(s.Where(c => !char.IsWhiteSpace(c) && !char.IsPunctuation(c)).ToArray());

    private (List<MinutesItem> Items, string? Error) ParseItems(
        string response, List<TranscriptSegment> chunk, Dictionary<int, TranscriptSegment> byId)
    {
        var items = new List<MinutesItem>();
        try
        {
            using var doc = JsonDocument.Parse(response);
            if (!doc.RootElement.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return (items, "応答に items 配列が無い");

            int dropped = 0;
            foreach (var el in arr.EnumerateArray())
            {
                var kindText = el.TryGetProperty("kind", out var k) ? k.GetString() : null;
                var text = el.TryGetProperty("text", out var t) ? t.GetString() : null;
                if (string.IsNullOrWhiteSpace(text) || kindText is null) { dropped++; continue; }

                if (!el.TryGetProperty("evidence", out var ev) || !ev.TryGetInt32(out var segId))
                {
                    dropped++;    // **根拠を持てない項目は出力しない**（docs/03 の F-13）
                    continue;
                }

                // LLM が範囲外の ID を返した場合は捨てる。時刻は機械が引く。
                if (!byId.TryGetValue(segId, out var seg)) { dropped++; continue; }

                var kind = kindText switch
                {
                    "decision" or "決定事項" => MinutesKind.Decision,
                    "todo" or "ToDo"        => MinutesKind.Todo,
                    "open" or "未決事項"     => MinutesKind.Open,
                    _ => (MinutesKind?)null
                };
                if (kind is null) { dropped++; continue; }

                items.Add(new MinutesItem
                {
                    Kind = kind.Value,
                    Text = text.Trim(),
                    EvidenceSegmentId = segId,
                    EvidenceAt = seg.Start
                });
            }
            return (items, dropped > 0 ? $"{dropped} 件を根拠不備で捨てた" : null);
        }
        catch (JsonException ex)
        {
            return (items, $"応答を JSON として解釈できない: {ex.Message}");
        }
    }

    /// <summary>構造化出力のスキーマ（docs/04 の5.5）。形式を強制する。</summary>
    private static readonly object MinutesSchema = JsonSerializer.Deserialize<JsonElement>("""
        {
          "type": "object",
          "properties": {
            "items": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "kind":     { "type": "string", "enum": ["decision", "todo", "open"] },
                  "text":     { "type": "string" },
                  "evidence": { "type": "integer" }
                },
                "required": ["kind", "text", "evidence"]
              }
            }
          },
          "required": ["items"]
        }
        """);
}

/// <summary>
/// プロンプト（docs/04 の5.8）。**コードに埋め込まず、外部ファイルから読む。**
/// 使用したファイル名とハッシュを記録し、評価（5.9）を成立させる。
/// </summary>
public sealed record PromptSet(string System, string Reference)
{
    public static PromptSet Load(string? path = null)
    {
        path ??= Path.Combine(AppContext.BaseDirectory, "prompts", "minutes.ja.md");

        if (!File.Exists(path))
            throw new FileNotFoundException($"プロンプトが見つからない: {path}");

        var text = File.ReadAllText(path);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12].ToLowerInvariant();
        return new PromptSet(text, $"{Path.GetFileName(path)}@{hash}");
    }
}
