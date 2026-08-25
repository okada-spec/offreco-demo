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

    /// <summary>使うモデル名。派生モデルを既定にしてはならない（docs/04 の5.7）。</summary>
    public const string ModelName = "gemma4:latest";

    private static PromptSet? _prompts;

    /// <summary>プロンプトの読み込みは初回参照時に行う。無ければ呼び出し側へ例外を投げる。</summary>
    public static PromptSet Prompts => _prompts ??= PromptSet.Load();

    public static ToolPaths? TryResolveTools()
    {
        try { return ToolPaths.Resolve(); }
        catch (FileNotFoundException) { return null; }
    }
}
