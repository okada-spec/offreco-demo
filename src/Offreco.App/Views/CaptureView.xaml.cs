using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using Offreco.App.Services;
using Offreco.Core.Diagnostics;
using Offreco.Core.Meetings;
using Offreco.Core.Recording;

namespace Offreco.App.Views;

/// <summary>
/// 取り込み画面（docs/03 の3.1、F-1〜F-9）。
/// アプリ内録音とファイル取り込みの双方の入口。事前判定と所要時間の提示を行う。
/// </summary>
public partial class CaptureView : UserControl
{
    private readonly IShell _shell;
    private readonly Meeting _meeting;

    private MeetingRecorder? _recorder;
    private DispatcherTimer? _levelTimer;
    private string? _audioPath;

    public CaptureView(IShell shell, Meeting meeting)
    {
        InitializeComponent();
        _shell = shell;
        _meeting = meeting;
        TitleBox.Text = meeting.Title;
        ParticipantsBox.Text = string.Join("、", meeting.Participants);

        var devices = MeetingRecorder.GetDevices();
        foreach (var d in devices) DeviceCombo.Items.Add(d);
        if (devices.Count > 0)
        {
            var defIndex = devices.ToList().FindIndex(d => d.IsDefault);
            DeviceCombo.SelectedIndex = defIndex >= 0 ? defIndex : 0;
        }
        else
        {
            RecordButton.IsEnabled = false;
            // マイクが無い環境でも、外部ファイルの取り込み経路は成立する（docs/02 の3.3）。
            RecordButton.Content = "マイクなし";
        }

        Loaded += async (_, _) => await RunPreCheckAsync();
    }

    private void TitleBox_LostFocus(object sender, RoutedEventArgs e)
    {
        var title = TitleBox.Text.Trim();
        if (title.Length == 0) return; // 未入力は既定値のまま残す（docs/03 の2.12。必須にしない）
        _meeting.Title = title;
        AppServices.Store.Save(_meeting);
    }

    private void ParticipantsBox_LostFocus(object sender, RoutedEventArgs e)
    {
        _meeting.Participants.Clear();
        foreach (var name in ParticipantsBox.Text.Split(new[] { '、', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            _meeting.Participants.Add(name);
        AppServices.Store.Save(_meeting);
    }

    // --------------------------------------------------------------- 録音

    private void RecordButton_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is { IsRecording: true }) StopRecording();
        else StartRecording();
    }

    private void StartRecording()
    {
        _recorder = new MeetingRecorder();
        _recorder.Failed += (_, ex) => Dispatcher.Invoke(() =>
        {
            StopRecordingUi();
            MessageBox.Show($"録音に失敗しました: {ex.Message}", "オフレコ", MessageBoxButton.OK, MessageBoxImage.Error);
        });
        _recorder.LimitReached += (_, _) => Dispatcher.Invoke(StopRecording);

        var device = DeviceCombo.SelectedItem as AudioDevice;
        var path = AppServices.Store.RecordingPath(_meeting);

        try
        {
            _recorder.Start(path, device?.Id);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"録音を開始できませんでした: {ex.Message}", "オフレコ", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        _shell.IsBusy = true;
        RecordButton.Content = "■ 録音停止";
        ImportButton.IsEnabled = false;
        StartButton.IsEnabled = false;

        // 入力レベルを常時表示する。無音のまま録り続ける事故を防ぐ唯一の手段である（docs/02 の6.5）。
        _levelTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _levelTimer.Tick += (_, _) =>
        {
            if (_recorder is null) return;
            LevelBar.Value = _recorder.InputLevel;
            ElapsedText.Text = _recorder.Elapsed.ToString(@"mm\:ss");
        };
        _levelTimer.Start();
    }

    private void StopRecording()
    {
        _recorder?.Stop();
        _audioPath = AppServices.Store.RecordingPath(_meeting);
        _meeting.State = MeetingState.Recorded;
        AppServices.Store.Save(_meeting);
        StopRecordingUi();
    }

    private void StopRecordingUi()
    {
        _levelTimer?.Stop();
        _levelTimer = null;
        _shell.IsBusy = false;
        RecordButton.Content = "● 録音開始";
        ImportButton.IsEnabled = true;
        LevelBar.Value = 0;
        UpdateStartAvailability();
    }

    // --------------------------------------------------------------- ファイル取り込み

    private void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "音声・動画ファイル|*.wav;*.mp3;*.m4a;*.mp4|すべてのファイル|*.*",
            Title = "取り込むファイルを選択"
        };
        if (dialog.ShowDialog() != true) return;

        // 原本を変換せず保持する（docs/03 の F-7）。会議フォルダへコピーして残す。
        var dest = Path.Combine(_meeting.Folder, "recording" + Path.GetExtension(dialog.FileName));
        try
        {
            File.Copy(dialog.FileName, dest, overwrite: true);
        }
        catch (IOException ex)
        {
            MessageBox.Show($"取り込みに失敗しました: {ex.Message}", "オフレコ", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        _audioPath = dest;
        _meeting.State = MeetingState.Recorded;
        AppServices.Store.Save(_meeting);
        ImportedFileText.Text = $"取り込み済み: {Path.GetFileName(dialog.FileName)}";
        EstimateText.Text = "音声の長さに応じた見積もりは、処理開始後に表示します。";
        UpdateStartAvailability();
    }

    // --------------------------------------------------------------- 事前確認・開始

    private async Task RunPreCheckAsync()
    {
        // 処理開始前の検証（docs/04 の10.3）。導入時の15GBではなく、実行時の2GBを見る。
        var disk = SystemRequirements.CheckRuntimeDisk(AppServices.Store.Root);
        DiskStatus.Text = (disk.Ok ? "OK " : "NG ") + disk.Message;

        var (reachable, models, error) = await AppServices.Ollama.PingAsync();
        var modelOk = models.Contains(AppServices.ModelName);
        OllamaStatus.Text = reachable && modelOk
            ? "OK Ollama とモデルの準備ができています"
            : $"NG Ollama またはモデルの準備ができていません（{(reachable ? "モデル未取得" : error)}）";

        UpdateStartAvailability();
    }

    private void UpdateStartAvailability()
    {
        bool recording = _recorder is { IsRecording: true };
        bool diskOk = SystemRequirements.CheckRuntimeDisk(AppServices.Store.Root).Ok;
        StartButton.IsEnabled = !recording && _audioPath is not null && diskOk;
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        // 処理を始めてから失敗させない（docs/04 の10.3、F-8）。直前にもう一度確認する。
        var disk = SystemRequirements.CheckRuntimeDisk(AppServices.Store.Root);
        var (reachable, models, error) = await AppServices.Ollama.PingAsync();

        if (!disk.Ok || !reachable || !models.Contains(AppServices.ModelName))
        {
            MessageBox.Show(
                $"処理を開始できません。\nディスク: {disk.Message}\nOllama: {(reachable ? "OK" : error)}",
                "オフレコ", MessageBoxButton.OK, MessageBoxImage.Warning);
            await RunPreCheckAsync();
            return;
        }

        _shell.Navigate(new ProcessingView(_shell, _meeting, _audioPath!), "処理中");
    }
}
