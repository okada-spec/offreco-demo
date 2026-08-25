using Offreco.Cli;
using Offreco.Core.Meetings;
using Offreco.Core.Recording;

// オフレコ CLI。ベータ段階では、パイプラインの各段を個別に叩いて検証するための入口である。
// 日常運用の入口は WPF 側（Offreco.App）であり、本 CLI は開発と切り分けのための道具とする。

if (args.Length == 0) { PrintUsage(); return 0; }

try
{
    switch (args[0])
    {
        case "devices": return Devices();
        case "rec":     return Record(args);
        case "repair":  return Repair(args);
        case "diag":    return CaptureDiagnostics.Run(args.Length > 1 && int.TryParse(args[1], out var d) ? d : 3);
        case "run":     return args.Length < 2 ? Usage() : await PipelineCommand.RunAsync(args[1], args.Length > 2 ? args[2] : null, args.Length > 3 ? args[3] : null);
        case "list":    return Meetings();
        case "redo":    return args.Length < 2 ? Usage() : await PipelineCommand.RedoAsync(args[1], args.Length > 2 ? args[2] : null);
        case "export":  return args.Length < 4 ? Usage() : await PipelineCommand.ExportAsync(args[1], args[2], args[3]);
        default:        PrintUsage(); return 1;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine($"失敗: {ex.Message}");
    return 1;
}

static int Usage() { PrintUsage(); return 1; }

static void PrintUsage()
{
    Console.WriteLine("""
        オフレコ CLI

          devices                       録音デバイスを一覧する
          rec <出力.wav> [秒] [デバイスID]  マイク録音する（既定10秒）
          repair <入力.wav>             ヘッダが未確定の録音を復旧する
          diag [秒]                     WASAPI 取り込み構成を実測で比較する
          run <音声> [会議名] [モデル]     取り込みから議事録の書き出しまで通す
          list                          会議を一覧する
          redo <会議ID> [モデル]          文字起こしを再利用し、議事録だけ作り直す
          export <会議ID> <md|txt|docx> <出力先>  保存済みの議事録を書き出す
        """);
}

static int Devices()
{
    var devices = MeetingRecorder.GetDevices();
    if (devices.Count == 0)
    {
        Console.WriteLine("録音デバイスが見つからない。");
        Console.WriteLine("マイクが無くても、外部ファイルを取り込む経路は成立する（docs/02 の3.3）。");
        return 0;
    }
    foreach (var d in devices)
    {
        Console.WriteLine($"{(d.IsDefault ? "*" : " ")} {d.Name}");
        Console.WriteLine($"    {d.Id}");
    }
    Console.WriteLine();
    Console.WriteLine("* = 既定デバイス。既定が意図したマイクとは限らない（docs/04 の6.2）。");
    return 0;
}

static int Record(string[] args)
{
    if (args.Length < 2) { PrintUsage(); return 1; }

    var path = Path.GetFullPath(args[1]);
    var seconds = args.Length > 2 && int.TryParse(args[2], out var s) ? s : 10;
    var deviceId = args.Length > 3 ? args[3] : null;

    using var rec = new MeetingRecorder();
    Exception? failure = null;
    rec.Failed += (_, ex) => failure = ex;

    Console.WriteLine($"録音先: {path}");
    rec.Start(path, deviceId);

    // 入力レベルを常時表示する。無音のまま録り続ける事故を防ぐ唯一の手段である（docs/02 の6.5）。
    var deadline = DateTime.UtcNow.AddSeconds(seconds);
    while (DateTime.UtcNow < deadline && failure is null)
    {
        Thread.Sleep(200);
        var level = rec.InputLevel;
        var bars = (int)Math.Round(level * 40);
        Console.Write($"\r  {rec.Elapsed:mm\\:ss}  [{new string('#', bars).PadRight(40)}] {level,5:P0}   ");
    }
    Console.WriteLine();

    rec.Stop();
    Thread.Sleep(500); // 停止処理とヘッダ確定を待つ

    if (failure is not null)
    {
        Console.Error.WriteLine($"録音に失敗した: {failure.Message}");
        return 1;
    }

    var info = new FileInfo(path);
    Console.WriteLine($"完了: {info.Length:N0} バイト / {rec.Elapsed.TotalSeconds:F1} 秒");
    Console.WriteLine($"形式: {MeetingRecorder.TargetSampleRate}Hz / モノラル / {MeetingRecorder.TargetBitsPerSample}bit");
    return 0;
}

static int Repair(string[] args)
{
    if (args.Length < 2) { PrintUsage(); return 1; }
    var path = Path.GetFullPath(args[1]);
    var repaired = WavHeader.TryRepair(path);
    Console.WriteLine(repaired ? $"復旧した: {path}" : "復旧の必要はない（ヘッダは健全、または対象外の形式）。");
    return 0;
}

static int Meetings()
{
    var store = new MeetingStore();
    var all = store.List();
    Console.WriteLine($"保存先: {store.Root}");
    Console.WriteLine();
    if (all.Count == 0)
    {
        // 0件のときに何をすればよいかを示す（docs/04 の8.7）。
        Console.WriteLine("会議がまだありません。");
        Console.WriteLine("  offreco run <音声ファイル> \"会議名\"   で1件目を作れます。");
        return 0;
    }
    foreach (var m in all)
    {
        Console.WriteLine($"{m.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm}  {m.State,-11}  {m.Title}");
        Console.WriteLine($"    {m.Folder}");
    }
    return 0;
}
