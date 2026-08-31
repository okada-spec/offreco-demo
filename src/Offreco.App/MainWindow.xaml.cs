using System.Windows;
using System.Windows.Controls;
using Offreco.App.Services;
using Offreco.App.Views;

namespace Offreco.App;

public partial class MainWindow : Window, IShell
{
    private readonly Stack<(UserControl View, string Title)> _history = new();
    private readonly TrayNotifier _tray = new();

    public bool IsBusy { get; set; }

    public MainWindow()
    {
        InitializeComponent();
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        Closed += (_, _) => _tray.Dispose();
        RefreshFooter();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // 起動時の検証（docs/04 の10.3）：OS・アーキテクチャは対象前提のため、ここではメモリのみ見る。
        var mem = Core.Diagnostics.SystemRequirements.CheckMemory();
        var tools = AppServices.TryResolveTools();
        var (reachable, models, _) = await AppServices.Ollama.PingAsync();

        bool ready = mem.Ok && tools is not null && reachable && models.Contains(AppServices.ModelName);

        // **ダッシュボードを最初の画面にする**（UX改善、2026-09-01）。詳しい一覧はここから遷移する。
        if (ready) Navigate(new DashboardView(this), "ダッシュボード", resetHistory: true);
        else Navigate(new SetupView(this), "セットアップ", resetHistory: true);
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!IsBusy) return;

        // **録音の欠落は回復不能である**（docs/02 の6.4）。閉じる前に必ず確認する。
        var result = MessageBox.Show(
            "録音または処理が実行中です。今閉じると失われる可能性があります。本当に終了しますか？",
            "オフレコ", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (result == MessageBoxResult.No) e.Cancel = true;
    }

    public void Navigate(UserControl view, string title) => Navigate(view, title, resetHistory: false);

    private void Navigate(UserControl view, string title, bool resetHistory)
    {
        if (resetHistory) _history.Clear();
        else if (ContentHost.Content is UserControl current) _history.Push((current, TitleText.Text));

        ContentHost.Content = view;
        TitleText.Text = title;
        BackButton.Visibility = _history.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshFooter();
    }

    public void GoBack()
    {
        if (_history.Count == 0) return;
        var (view, title) = _history.Pop();
        ContentHost.Content = view;
        TitleText.Text = title;
        BackButton.Visibility = _history.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshFooter();
    }

    private void BackButton_Click(object sender, RoutedEventArgs e) => GoBack();

    /// <summary>
    /// 全画面共通の提示（docs/03 の3.2、T-36）。
    /// 保存先パス（D-1）・無保証および AI 下書きである旨（F-26）・使用量の増加（D-10）。
    /// </summary>
    /// <summary>処理完了の通知（T-26）。ウィンドウが前面に無くても気づけるようにする。</summary>
    public void NotifyCompleted(string title, string message)
    {
        TrayNotifier.FlashTaskbar(this);
        _tray.NotifyCompleted(title, message);
    }

    public void RefreshFooter()
    {
        var sizeGb = AppServices.Store.TotalSizeBytes() / 1024.0 / 1024.0 / 1024.0;
        FooterText.Text =
            $"保存先: {AppServices.Store.Root}　|　会議データ: {sizeGb:F2} GB（自動削除しません。増え続けます）\n" +
            "無保証で配布しています。議事録は AI による下書きです。内容は必ず人が確認してください。";
    }
}
