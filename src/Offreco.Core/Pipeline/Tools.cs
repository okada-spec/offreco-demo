using System.Diagnostics;

namespace Offreco.Core.Pipeline;

/// <summary>
/// 同梱ツールの解決（docs/04 の3.1・3.2、CLAUDE.md の絶対ルール4）。
///
/// **PATH を参照してはならない。** 利用者環境の別バージョンを誤って拾う事故を防ぐ。
/// 実行ファイルの配置場所からの相対パスで解決する。
///
/// ベータ段階では同梱がまだ整っていないため、環境変数による指定を許す。
/// **配布時には `tools/` への同梱に一本化すること。**
/// </summary>
public sealed class ToolPaths
{
    public required string Ffmpeg { get; init; }
    public required string WhisperCli { get; init; }
    public required string WhisperModel { get; init; }

    public static ToolPaths Resolve()
    {
        var baseDir = AppContext.BaseDirectory;

        return new ToolPaths
        {
            Ffmpeg = Pick("OFFRECO_FFMPEG", Path.Combine(baseDir, "tools", "ffmpeg.exe"), "ffmpeg"),
            WhisperCli = Pick("OFFRECO_WHISPER", Path.Combine(baseDir, "tools", "whisper-cli.exe"), "whisper-cli"),
            WhisperModel = Pick("OFFRECO_WHISPER_MODEL", Path.Combine(baseDir, "models", "ggml-small.bin"), "文字起こしモデル")
        };
    }

    private static string Pick(string envVar, string bundled, string label)
    {
        var fromEnv = Environment.GetEnvironmentVariable(envVar);
        if (!string.IsNullOrWhiteSpace(fromEnv) && File.Exists(fromEnv)) return fromEnv;
        if (File.Exists(bundled)) return bundled;

        throw new FileNotFoundException(
            $"{label} が見つからない。同梱先 '{bundled}' に存在せず、環境変数 {envVar} も指定されていない。");
    }
}

/// <summary>外部プロセスの起動（docs/04 の3.1）。ライブラリをリンクせず、別プロセスとして呼ぶ。</summary>
public static class ProcessRunner
{
    public sealed record Result(int ExitCode, string StdOut, string StdErr);

    public static async Task<Result> RunAsync(
        string exe, IEnumerable<string> args, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"起動できない: {exe}");

        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);

        return new Result(p.ExitCode, await stdout, await stderr);
    }
}
