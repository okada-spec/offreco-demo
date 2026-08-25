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

    /// <summary>
    /// 外部プロセスが応答しなくなった場合に投げる。
    ///
    /// **実機検証で発生した。** whisper.cpp に無音に近い極端に短い音声を与えたところ、
    /// 全8コアを使い切ったまま数分間戻らなかった（クラッシュではなく、CPU を消費し続ける形）。
    /// 60分・600秒の実音声では一度も起きていない。**タイムアウトが無いと、これが
    /// 無期限のハングになる。**
    /// </summary>
    public sealed class ProcessTimeoutException(string exe, TimeSpan timeout)
        : Exception($"{Path.GetFileName(exe)} が {timeout.TotalSeconds:F0}秒以内に終了しなかった。強制終了した。");

    public static async Task<Result> RunAsync(
        string exe, IEnumerable<string> args, TimeSpan? timeout = null, CancellationToken ct = default)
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

        if (timeout is { } t)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(t);
            try
            {
                await p.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // タイムアウト。呼び出し側のキャンセルではない。
                TryKill(p);
                throw new ProcessTimeoutException(exe, t);
            }
        }
        else
        {
            await p.WaitForExitAsync(ct);
        }

        return new Result(p.ExitCode, await stdout, await stderr);
    }

    private static void TryKill(Process p)
    {
        try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
    }
}
