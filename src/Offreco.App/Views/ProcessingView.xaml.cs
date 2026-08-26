using System.IO;
using System.Windows;
using System.Windows.Controls;
using Offreco.App.Services;
using Offreco.Core.Llm;
using Offreco.Core.Meetings;
using Offreco.Core.Pipeline;

namespace Offreco.App.Views;

/// <summary>
/// 処理中画面（docs/03 の3.1、F-20〜F-22）。
/// 最も長く表示される画面である。段ごとに独立して進捗を提示する（docs/04 の4.2）。
/// </summary>
public partial class ProcessingView : UserControl
{
    private readonly IShell _shell;
    private readonly Meeting _meeting;
    private readonly string _audioPath;

    public ProcessingView(IShell shell, Meeting meeting, string audioPath)
    {
        InitializeComponent();
        _shell = shell;
        _meeting = meeting;
        _audioPath = audioPath;
        Loaded += async (_, _) => await RunAsync();
    }

    private async Task RunAsync()
    {
        _shell.IsBusy = true;
        var store = AppServices.Store;

        try
        {
            var tools = ToolPaths.Resolve();

            // --- 1段目：音声整形
            Stage1Text.Text = "変換しています…";
            var prepared = await new AudioConverter(tools).PrepareAsync(_audioPath, store.PreparedPath(_meeting));
            var audioSeconds = WavFile.DurationSeconds(prepared);
            Stage1Bar.IsIndeterminate = false;
            Stage1Bar.Value = 1;
            Stage1Bar.Maximum = 1;
            Stage1Text.Text = $"完了　音声長 {TimeSpan.FromSeconds(audioSeconds):mm\\:ss}";

            // 波形は事前計算して保存する。再描画のたびに音声を読み直さない（docs/04 の8.1）。
            try
            {
                var buckets = Offreco.Core.Meetings.WaveformSummary.Compute(prepared);
                store.SaveWaveform(_meeting, buckets);
            }
            catch (IOException) { /* 波形が無くても議事録画面自体は成立する */ }

            // --- 2段目：文字起こし
            // 直前に LLM をアンロードする（docs/04 の4.6）。常駐で約9GBを占有し、CPU の食い合いで所要時間が約2倍になる。
            await AppServices.Ollama.UnloadAsync(AppServices.ModelName);

            Stage2Bar.IsIndeterminate = true;
            var estimateSec = audioSeconds * 0.2; // 実測レンジ 0.159〜0.193 倍（docs/01 の付録B.3）を目安に使う
            Stage2Text.Text = $"実行中…（目安 約{TimeSpan.FromSeconds(estimateSec):mm\\:ss}）";

            var segments = await new Transcriber(tools).TranscribeAsync(prepared);
            Stage2Bar.IsIndeterminate = false;
            Stage2Bar.Value = 1;
            Stage2Bar.Maximum = 1;
            Stage2Text.Text = $"完了　{segments.Count} セグメント";

            store.SaveTranscript(_meeting, segments);
            _meeting.State = MeetingState.Transcribed;
            _meeting.DurationSeconds = audioSeconds;
            _meeting.TranscribeModelRef = System.IO.Path.GetFileName(tools.WhisperModel);
            store.Save(_meeting);

            if (segments.Count == 0)
            {
                ShowError("文字起こしが空でした。音声に発話が含まれているか確認してください。録音・取り込んだファイルは保持されています。");
                return;
            }

            // --- 3段目：議事録生成
            var prompts = AppServices.Prompts;
            var generator = new MinutesGenerator(AppServices.Ollama, prompts, AppServices.ModelName);
            Stage3Bar.Maximum = 1;

            var progress = new Progress<MinutesGenerator.Progress>(p =>
            {
                Stage3Bar.Maximum = p.ChunkCount;
                Stage3Bar.Value = p.ChunkIndex;
                Stage3Text.Text = $"チャンク {p.ChunkIndex}/{p.ChunkCount}　抽出 {p.ItemsSoFar} 件　読み込み {p.ReadTps:F1} tok/s";
            });

            var items = await generator.GenerateAsync(segments, progress);

            // 失敗は黙って捨てない（docs/04 の5.5）。
            if (generator.Failures.Count > 0)
                Stage3Text.Text += $"　注意: {generator.Failures.Count} 件の警告（{string.Join(" / ", generator.Failures)}）";

            store.SaveMinutes(_meeting, items);
            _meeting.PromptRef = generator.PromptRef;
            _meeting.ModelRef = generator.ModelRef;
            _meeting.State = MeetingState.Completed;
            store.Save(_meeting);
            store.CleanIntermediate(_meeting);

            _shell.IsBusy = false;
            _shell.NotifyCompleted("議事録が完成しました", $"{_meeting.Title}　抽出 {items.Count} 件");
            _shell.Navigate(new MinutesView(_shell, _meeting, items), _meeting.Title);
        }
        catch (Exception ex)
        {
            _meeting.State = MeetingState.Failed;
            store.Save(_meeting);
            // 既に得られた成果物を捨てない（docs/04 の10.4）。録音・文字起こしは残る。
            ShowError($"処理に失敗しました: {ex.Message}\n録音・文字起こしなど、既に得られた成果物は保持されています。");
        }
    }

    private void ShowError(string message)
    {
        _shell.IsBusy = false;
        _shell.NotifyCompleted("処理に失敗しました", _meeting.Title);
        ErrorText.Text = message;
        ErrorBox.Visibility = Visibility.Visible;
    }

    private void BackButton_Click(object sender, RoutedEventArgs e) =>
        _shell.Navigate(new CaptureView(_shell, _meeting), "取り込み");
}
