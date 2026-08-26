using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Offreco.Core.Llm;

/// <summary>
/// Ollama への HTTP 呼び出し（docs/04 の3.3・5.6、docs/03 の I-1）。
///
/// **実行ファイルのパス解決を行わない。** HTTP による疎通確認のみを行う（CLAUDE.md の絶対ルール4）。
/// </summary>
public sealed class OllamaClient : IDisposable
{
    private readonly HttpClient _http;

    public string BaseUrl { get; }

    public OllamaClient(string? baseUrl = null, TimeSpan? timeout = null)
    {
        var url = baseUrl
            ?? Environment.GetEnvironmentVariable("OLLAMA_HOST")
            ?? "http://127.0.0.1:11434";
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) url = "http://" + url;

        BaseUrl = url.TrimEnd('/');
        _http = new HttpClient { BaseAddress = new Uri(BaseUrl), Timeout = timeout ?? TimeSpan.FromHours(2) };
    }

    /// <summary>疎通とモデル一覧。失敗しても例外にせず、切り分けの手がかりを返す（docs/04 の3.3）。</summary>
    public async Task<(bool Reachable, IReadOnlyList<string> Models, string? Error)> PingAsync(CancellationToken ct = default)
    {
        try
        {
            using var res = await _http.GetAsync("/api/tags", ct);
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            var names = doc.RootElement.GetProperty("models").EnumerateArray()
                .Select(m => m.GetProperty("name").GetString() ?? "").Where(s => s.Length > 0).ToList();
            return (true, names, null);
        }
        catch (Exception ex)
        {
            return (false, [], ex.Message);
        }
    }

    /// <summary>
    /// モデルをメモリから降ろす（docs/04 の4.6）。
    /// **文字起こしの直前に必ず呼ぶこと。** 常駐で約9GBを占有し、CPU の食い合いで所要時間が約2倍になる。
    /// </summary>
    public async Task UnloadAsync(string model, CancellationToken ct = default)
    {
        try
        {
            using var res = await _http.PostAsJsonAsync("/api/generate",
                new { model, keep_alive = 0 }, ct);
        }
        catch (Exception)
        {
            // アンロードの失敗は致命的ではない。処理は続行してよい。
        }
    }

    /// <summary>
    /// モデルの取得（docs/03 の F-24）。進捗を提示しながら取得できること。
    /// Ollama の `/api/pull` は改行区切りの JSON を逐次返す。
    /// </summary>
    public async Task PullModelAsync(string model, IProgress<PullProgress>? progress, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/pull")
        {
            Content = JsonContent.Create(new { model, stream = true })
        };
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();

        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        string? line;
        while ((line = await reader.ReadLineAsync(ct)) is not null)
        {
            if (line.Length == 0) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            var status = root.TryGetProperty("status", out var st) ? st.GetString() ?? "" : "";
            var error = root.TryGetProperty("error", out var er) ? er.GetString() : null;
            if (error is not null) throw new InvalidOperationException($"モデルの取得に失敗した: {error}");

            long total = root.TryGetProperty("total", out var t) ? t.GetInt64() : 0;
            long completed = root.TryGetProperty("completed", out var c) ? c.GetInt64() : 0;
            progress?.Report(new PullProgress(status, completed, total));
        }
    }

    /// <summary>
    /// オフレコ専用モデルの作成（docs/04 の5.7）。
    ///
    /// **派生モデル（`gamma4-g-ja` 等）を既定にしてはならない。** 素の gemma4 を親とし、
    /// 本アプリ用のパラメータだけを被せる。システムプロンプトはここで焼き込まず、
    /// 実行時に渡す（5.8、F-30）。
    /// </summary>
    public async Task CreateModelAsync(
        string name, string from, IReadOnlyDictionary<string, object> parameters,
        IProgress<PullProgress>? progress = null, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/create")
        {
            Content = JsonContent.Create(new { model = name, from, parameters, stream = true })
        };
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();

        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        string? line;
        while ((line = await reader.ReadLineAsync(ct)) is not null)
        {
            if (line.Length == 0) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            var status = root.TryGetProperty("status", out var st) ? st.GetString() ?? "" : "";
            var error = root.TryGetProperty("error", out var er) ? er.GetString() : null;
            if (error is not null) throw new InvalidOperationException($"モデルの作成に失敗した: {error}");

            progress?.Report(new PullProgress(status, 0, 0));
        }
    }

    public async Task<GenerateResult> GenerateAsync(GenerateRequest request, CancellationToken ct = default)
    {
        using var res = await _http.PostAsJsonAsync("/api/generate", request, JsonOpts, ct);
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadAsStringAsync(ct);
        return JsonSerializer.Deserialize<GenerateResult>(body, JsonOpts)
               ?? throw new InvalidOperationException("Ollama の応答を解釈できない。");
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    public void Dispose() => _http.Dispose();
}

public sealed record PullProgress(string Status, long Completed, long Total)
{
    public double Ratio => Total > 0 ? (double)Completed / Total : 0;
}

public sealed record GenerateRequest
{
    [JsonPropertyName("model")]  public required string Model { get; init; }
    [JsonPropertyName("prompt")] public required string Prompt { get; init; }
    [JsonPropertyName("system")] public string? System { get; init; }
    [JsonPropertyName("stream")] public bool Stream { get; init; }

    /// <summary>**必須。** 有効時と約4倍の速度差が生じる（CLAUDE.md の絶対ルール6）。</summary>
    [JsonPropertyName("think")] public bool Think { get; init; }

    /// <summary>構造化出力。形式の逸脱を実行時に検出できない形にしない（docs/04 の5.5）。</summary>
    [JsonPropertyName("format")] public object? Format { get; init; }

    [JsonPropertyName("keep_alive")] public int KeepAlive { get; init; } = 300;
    [JsonPropertyName("options")]    public required GenerateOptions Options { get; init; }
}

public sealed record GenerateOptions
{
    /// <summary>**明示必須。** 未指定だと約2,051トークンで無言の切り捨てが起きる（docs/04 の5.2）。</summary>
    [JsonPropertyName("num_ctx")] public required int NumCtx { get; init; }

    [JsonPropertyName("num_predict")] public required int NumPredict { get; init; }
    [JsonPropertyName("temperature")] public double Temperature { get; init; } = 0.2;
}

public sealed record GenerateResult
{
    [JsonPropertyName("response")]           public string Response { get; init; } = "";
    [JsonPropertyName("done_reason")]        public string? DoneReason { get; init; }
    [JsonPropertyName("prompt_eval_count")]  public int PromptEvalCount { get; init; }
    [JsonPropertyName("prompt_eval_duration")] public long PromptEvalDurationNs { get; init; }
    [JsonPropertyName("eval_count")]         public int EvalCount { get; init; }
    [JsonPropertyName("eval_duration")]      public long EvalDurationNs { get; init; }

    public double ReadTokensPerSecond => PromptEvalDurationNs > 0 ? PromptEvalCount / (PromptEvalDurationNs / 1e9) : 0;
    public double GenTokensPerSecond  => EvalDurationNs > 0 ? EvalCount / (EvalDurationNs / 1e9) : 0;
}
