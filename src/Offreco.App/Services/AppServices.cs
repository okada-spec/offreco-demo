using System.IO;
using Offreco.Core.Llm;
using Offreco.Core.Meetings;
using Offreco.Core.Pipeline;

namespace Offreco.App.Services;

/// <summary>アプリ全体で共有する道具（docs/04 の3章）。ウィンドウをまたいで使い回す。</summary>
public static class AppServices
{
    public static MeetingStore Store { get; } = new();
    public static OllamaClient Ollama { get; } = new();

    /// <summary>
    /// 使うモデル名。**派生モデルを既定にしてはならない**（docs/04 の5.7）。
    /// `gamma4-g-ja` は利用者自身のチャット用であり、本アプリからは触れない。
    /// `offreco-minutes` は `ollama/Offreco.Modelfile` から作成した本アプリ専用モデル。
    /// </summary>
    public const string ModelName = "offreco-minutes:latest";

    private static PromptSet? _prompts;

    /// <summary>プロンプトの読み込みは初回参照時に行う。無ければ呼び出し側へ例外を投げる。</summary>
    public static PromptSet Prompts => _prompts ??= PromptSet.Load();

    public static ToolPaths? TryResolveTools()
    {
        try { return ToolPaths.Resolve(); }
        catch (FileNotFoundException) { return null; }
    }

    /// <summary>
    /// `ollama/Offreco.Modelfile` の `PARAMETER` 行を読む。
    /// **単一の情報源とする。** `/api/create` に渡す値と、配布する Modelfile の中身を
    /// 別々に保守しない（実装時に食い違う事故を防ぐ）。
    /// </summary>
    public static IReadOnlyDictionary<string, object> LoadModelfileParameters()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "ollama", "Offreco.Modelfile");
        var result = new Dictionary<string, object>();
        if (!File.Exists(path)) return result;

        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (!line.StartsWith("PARAMETER ", StringComparison.OrdinalIgnoreCase)) continue;

            var parts = line.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) continue;

            var key = parts[1];
            var value = parts[2];
            result[key] = double.TryParse(value, out var d)
                ? (d == Math.Floor(d) && !value.Contains('.') ? (object)(int)d : d)
                : value;
        }
        return result;
    }
}
