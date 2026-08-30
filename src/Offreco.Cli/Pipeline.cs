using System.Diagnostics;
using Offreco.Core.Export;
using Offreco.Core.Llm;
using Offreco.Core.Meetings;
using Offreco.Core.Pipeline;

namespace Offreco.Cli;

/// <summary>取り込みから書き出しまでの通し（docs/04 の4.1）。3段構成である。</summary>
internal static class PipelineCommand
{
    public static async Task<int> RunAsync(string audioPath, string? title, string? model)
    {
        audioPath = Path.GetFullPath(audioPath);
        if (!File.Exists(audioPath)) { Console.Error.WriteLine($"見つからない: {audioPath}"); return 1; }

        var tools = ToolPaths.Resolve();
        var store = new MeetingStore();
        var prompts = PromptSet.Load();
        using var ollama = new OllamaClient();
        model ??= "offreco-minutes:latest";

        // --- 処理開始前の検証（docs/04 の10.3）。始めてから失敗させない。
        var (reachable, models, error) = await ollama.PingAsync();
        if (!reachable)
        {
            Console.Error.WriteLine($"Ollama に接続できない（{ollama.BaseUrl}）: {error}");
            Console.Error.WriteLine("Ollama が起動しているか確認すること（docs/02 の9.1 の順序2）。");
            return 1;
        }
        if (!models.Contains(model))
        {
            Console.Error.WriteLine($"モデル '{model}' が未取得。取得済み: {string.Join(", ", models)}");
            return 1;
        }

        var meeting = store.Create(title);
        Console.WriteLine($"会議: {meeting.Title}  [{meeting.Id}]");
        Console.WriteLine($"保存先: {meeting.Folder}");
        Console.WriteLine();

        var total = Stopwatch.StartNew();

        // --- 1段目: 音声整形
        Console.Write("[1/3] 音声整形 … ");
        var sw = Stopwatch.StartNew();
        var prepared = await new AudioConverter(tools).PrepareAsync(audioPath, store.PreparedPath(meeting));
        var audioSeconds = WavFile.DurationSeconds(prepared);
        Console.WriteLine($"完了 ({sw.Elapsed.TotalSeconds:F1}秒) / 音声長 {TimeSpan.FromSeconds(audioSeconds):mm\\:ss}");

        // --- 2段目: 文字起こし
        // **直前に LLM をアンロードする**（docs/04 の4.6）。
        // 常駐で約9GB を占有し、CPU の食い合いで所要時間が約2倍になる。
        await ollama.UnloadAsync(model);

        Console.Write("[2/3] 文字起こし … ");
        sw.Restart();
        var segments = await new Transcriber(tools).TranscribeAsync(prepared);
        sw.Stop();
        var ratio = audioSeconds > 0 ? sw.Elapsed.TotalSeconds / audioSeconds : 0;
        Console.WriteLine($"完了 ({sw.Elapsed.TotalSeconds:F1}秒 / 実時間比 {ratio:F3}) / {segments.Count} セグメント");

        store.SaveTranscript(meeting, segments);
        meeting.State = MeetingState.Transcribed;
        meeting.DurationSeconds = audioSeconds;
        meeting.TranscribeModelRef = Path.GetFileName(tools.WhisperModel);
        store.Save(meeting);

        if (segments.Count == 0)
        {
            Console.Error.WriteLine("文字起こしが空である。音声に発話が含まれているか確認すること。");
            return 1;
        }

        // --- 3段目: 議事録生成
        Console.WriteLine("[3/3] 議事録生成 …");
        sw.Restart();
        var generator = new MinutesGenerator(ollama, prompts, model);
        var progress = new Progress<MinutesGenerator.Progress>(p =>
            Console.WriteLine($"      チャンク {p.ChunkIndex}/{p.ChunkCount}  抽出 {p.ItemsSoFar} 件  読み込み {p.ReadTps:F1} tok/s"));

        var items = await generator.GenerateAsync(segments, progress);
        sw.Stop();
        Console.WriteLine($"      完了 ({sw.Elapsed.TotalSeconds:F1}秒)");

        // **失敗は黙って捨てない**（docs/04 の5.5）。
        foreach (var f in generator.Failures) Console.Error.WriteLine($"      注意: {f}");

        store.SaveMinutes(meeting, items);
        meeting.PromptRef = generator.PromptRef;
        meeting.ModelRef = generator.ModelRef;
        meeting.State = MeetingState.Completed;
        store.Save(meeting);
        store.CleanIntermediate(meeting);

        // --- 書き出し（文字起こし全文を付録として含める。T-33、2026-08-30）
        var md = MarkdownExporter.Build(meeting, items, TimeSpan.FromSeconds(audioSeconds), segments);
        var outPath = Path.Combine(meeting.Folder, "minutes.md");
        await File.WriteAllTextAsync(outPath, md);

        total.Stop();
        Console.WriteLine();
        Console.WriteLine($"通し {total.Elapsed.TotalSeconds:F1} 秒 / 抽出 {items.Count} 件");
        Console.WriteLine($"書き出し: {outPath}");
        Console.WriteLine();
        Console.WriteLine(new string('-', 60));
        Console.WriteLine(md);
        return 0;
    }

    /// <summary>
    /// 保存済みの文字起こしから議事録だけを作り直す。
    ///
    /// **文字起こしは何度でも再実行できるが、時間がかかる**（10分の音声で約2分）。
    /// プロンプトやモデルを変えて試すとき、毎回やり直す必要はない（docs/04 の5.8）。
    /// </summary>
    public static async Task<int> RedoAsync(string meetingId, string? model)
    {
        var store = new MeetingStore();
        var meeting = store.Find(meetingId);
        if (meeting is null) { Console.Error.WriteLine($"会議が見つからない: {meetingId}"); return 1; }

        var segments = store.LoadTranscript(meeting);
        if (segments.Count == 0) { Console.Error.WriteLine("文字起こしが保存されていない。"); return 1; }

        var prompts = PromptSet.Load();
        using var ollama = new OllamaClient();
        model ??= meeting.ModelRef ?? "offreco-minutes:latest";

        Console.WriteLine($"会議: {meeting.Title}  [{meeting.Id}]");
        Console.WriteLine($"文字起こし: {segments.Count} セグメント（再利用）");
        Console.WriteLine($"プロンプト: {prompts.Reference}");
        Console.WriteLine();

        var sw = Stopwatch.StartNew();
        var generator = new MinutesGenerator(ollama, prompts, model);
        var progress = new Progress<MinutesGenerator.Progress>(p =>
            Console.WriteLine($"  チャンク {p.ChunkIndex}/{p.ChunkCount}  抽出 {p.ItemsSoFar} 件  読み込み {p.ReadTps:F1} tok/s"));

        var items = await generator.GenerateAsync(segments, progress);
        sw.Stop();

        foreach (var f in generator.Failures) Console.Error.WriteLine($"  注意: {f}");

        store.SaveMinutes(meeting, items);
        meeting.PromptRef = generator.PromptRef;
        meeting.ModelRef = generator.ModelRef;
        store.Save(meeting);

        var md = MarkdownExporter.Build(meeting, items, TimeSpan.FromSeconds(meeting.DurationSeconds), segments);
        var outPath = Path.Combine(meeting.Folder, "minutes.md");
        await File.WriteAllTextAsync(outPath, md);

        Console.WriteLine();
        Console.WriteLine($"完了 {sw.Elapsed.TotalSeconds:F1} 秒 / 抽出 {items.Count} 件");
        Console.WriteLine(new string('-', 60));
        Console.WriteLine(md);
        return 0;
    }

    /// <summary>
    /// 保存済みの議事録を、指定形式で書き出す（docs/03 の F-19）。
    /// WPF 側の書き出し画面と同じ実装（Offreco.Core.Export）を使う。
    /// </summary>
    public static Task<int> ExportAsync(string meetingId, string format, string outPath)
    {
        var store = new MeetingStore();
        var meeting = store.Find(meetingId);
        if (meeting is null) { Console.Error.WriteLine($"会議が見つからない: {meetingId}"); return Task.FromResult(1); }

        var items = store.LoadMinutes(meeting);
        if (items.Count == 0) { Console.Error.WriteLine("議事録が保存されていない。"); return Task.FromResult(1); }

        // **文字起こし全文を付録として書き出す**（T-33、利用者フィードバックにより2026-08-30追加）。
        var transcript = store.LoadTranscript(meeting);

        var duration = TimeSpan.FromSeconds(meeting.DurationSeconds);
        outPath = Path.GetFullPath(outPath);

        switch (format.ToLowerInvariant())
        {
            case "md":
            case "markdown":
                File.WriteAllText(outPath, MarkdownExporter.Build(meeting, items, duration, transcript));
                break;
            case "txt":
            case "text":
                File.WriteAllText(outPath, PlainTextExporter.Build(meeting, items, duration, transcript));
                break;
            case "docx":
            case "word":
                DocxExporter.Save(outPath, meeting, items, duration, transcript);
                break;
            default:
                Console.Error.WriteLine($"未対応の形式: {format}（md / txt / docx のいずれかを指定すること）");
                return Task.FromResult(1);
        }

        Console.WriteLine($"書き出した: {outPath}");
        return Task.FromResult(0);
    }
}
