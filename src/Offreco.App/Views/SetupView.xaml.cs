using System.Windows;
using System.Windows.Controls;
using Offreco.App.Services;
using Offreco.Core.Diagnostics;
using Offreco.Core.Llm;

namespace Offreco.App.Views;

/// <summary>
/// セットアップ画面（docs/03 の3.1、F-23・F-24）。
/// Ollama の検出とモデルの取得を、案内に従うだけで完了させる。
/// </summary>
public partial class SetupView : UserControl
{
    private const string BaseModel = "gemma4:latest";

    private readonly IShell _shell;
    private bool _modelPresent;
    private bool _baseModelPresent;

    public SetupView(IShell shell)
    {
        InitializeComponent();
        _shell = shell;
        Loaded += async (_, _) => await CheckAsync();
    }

    private async void RecheckButton_Click(object sender, RoutedEventArgs e) => await CheckAsync();

    private async Task CheckAsync()
    {
        ContinueButton.IsEnabled = false;
        PullButton.Visibility = Visibility.Collapsed;
        WarnText.Visibility = Visibility.Collapsed;

        // --- 起動時の検証（docs/04 の10.3）：メモリ
        var mem = SystemRequirements.CheckMemory();
        MemoryStatus.Text = (mem.Ok ? "✓ " : "✗ ") + mem.Message;

        // --- 同梱ツール（whisper.cpp / ffmpeg / 文字起こしモデル）
        var tools = AppServices.TryResolveTools();
        ToolsStatus.Text = tools is not null
            ? "✓ 同梱ツール（whisper.cpp / ffmpeg / 文字起こしモデル）を検出しました"
            : "✗ 同梱ツールが見つかりません。tools/ と models/ を確認してください（docs/04 の3.2）";

        // --- Ollama の検出（F-23）。実行ファイルのパス解決は行わず、HTTP 疎通のみで判定する。
        var (reachable, models, error) = await AppServices.Ollama.PingAsync();
        OllamaStatus.Text = reachable
            ? $"✓ Ollama に接続できました（{AppServices.Ollama.BaseUrl}）"
            : $"✗ Ollama に接続できません。起動しているか確認してください（{error}）";

        _modelPresent = models.Contains(AppServices.ModelName);
        _baseModelPresent = models.Contains(BaseModel);

        ModelStatus.Text = _modelPresent
            ? $"✓ モデル {AppServices.ModelName} を検出しました"
            : _baseModelPresent
                ? $"○ 親モデル（{BaseModel}）はあるが、専用モデル {AppServices.ModelName} が未作成です"
                : $"○ モデル {AppServices.ModelName} が未取得です（{BaseModel} の取得から必要）";

        // 派生モデルを既定にしてはならない（docs/04 の5.7）。gamma4-g-ja 等は利用者自身の
        // 用途であり、本アプリからは触れない。ここでは気づかせるだけにとどめる。
        var others = models.Where(m => m != AppServices.ModelName && m != BaseModel).ToList();
        if (!_modelPresent && others.Count > 0)
        {
            WarnText.Text = $"他のモデル（{string.Join(", ", others)}）が見つかりましたが、本用途には使いません。" +
                             $"{AppServices.ModelName} を別途用意します。";
            WarnText.Visibility = Visibility.Visible;
        }

        PullButton.Visibility = reachable && !_modelPresent ? Visibility.Visible : Visibility.Collapsed;
        PullButton.Content = _baseModelPresent ? "専用モデルを作成" : "モデルを取得して作成";

        ContinueButton.IsEnabled = mem.Ok && tools is not null && reachable && _modelPresent;
    }

    private async void PullButton_Click(object sender, RoutedEventArgs e)
    {
        PullButton.IsEnabled = false;
        RecheckButton.IsEnabled = false;
        PullBar.Visibility = Visibility.Visible;
        PullText.Visibility = Visibility.Visible;

        var progress = new Progress<PullProgress>(p =>
        {
            PullBar.Value = p.Ratio;
            var mb = p.Total > 0 ? $"{p.Completed / 1024.0 / 1024:F0} / {p.Total / 1024.0 / 1024:F0} MB" : "";
            PullText.Text = $"{p.Status} {mb}";
        });

        try
        {
            // --- 親モデルが無ければ、まず取得する（レジストリからの pull）。
            if (!_baseModelPresent)
            {
                PullText.Text = $"{BaseModel} を取得しています…";
                await AppServices.Ollama.PullModelAsync(BaseModel, progress);
            }

            // --- 専用モデルを作成する（レジストリには存在しないため pull ではなく create）。
            PullBar.IsIndeterminate = true;
            PullText.Text = $"{AppServices.ModelName} を作成しています…";

            var modelfile = AppServices.LoadModelfileParameters();
            var createProgress = new Progress<PullProgress>(p => PullText.Text = p.Status);
            await AppServices.Ollama.CreateModelAsync(AppServices.ModelName, BaseModel, modelfile, createProgress);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"モデルの準備に失敗しました: {ex.Message}", "オフレコ", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            PullBar.IsIndeterminate = false;
            RecheckButton.IsEnabled = true;
            await CheckAsync();
        }
    }

    private void ContinueButton_Click(object sender, RoutedEventArgs e) =>
        _shell.Navigate(new MeetingListView(_shell), "会議一覧");
}
