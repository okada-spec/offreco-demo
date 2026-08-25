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
    private readonly IShell _shell;
    private bool _modelPresent;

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
        ModelStatus.Text = _modelPresent
            ? $"✓ モデル {AppServices.ModelName} を検出しました"
            : $"○ モデル {AppServices.ModelName} が未取得です";

        // 派生モデルを既定にしてはならない（docs/04 の5.7）。存在に気づかせる。
        var derived = models.Where(m => m != AppServices.ModelName &&
            m.Contains("gemma", StringComparison.OrdinalIgnoreCase)).ToList();
        if (!_modelPresent && derived.Count > 0)
        {
            WarnText.Text = $"派生モデル（{string.Join(", ", derived)}）が見つかりましたが、本用途には使えません。" +
                             $"{AppServices.ModelName} を別途取得してください。";
            WarnText.Visibility = Visibility.Visible;
        }

        PullButton.Visibility = reachable && !_modelPresent ? Visibility.Visible : Visibility.Collapsed;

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
            await AppServices.Ollama.PullModelAsync(AppServices.ModelName, progress);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"モデルの取得に失敗しました: {ex.Message}", "オフレコ", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            RecheckButton.IsEnabled = true;
            await CheckAsync();
        }
    }

    private void ContinueButton_Click(object sender, RoutedEventArgs e) =>
        _shell.Navigate(new MeetingListView(_shell), "会議一覧");
}
