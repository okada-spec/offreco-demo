using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Offreco.App.Services;
using Offreco.Core.Meetings;

namespace Offreco.App.Views;

/// <summary>
/// ダッシュボード画面（UX改善、2026-09-01）。
///
/// **セットアップ完了後の最初の画面にする**（利用者フィードバック。以前は会議一覧が
/// 最初の画面だった）。直接録音・取り込みへの入口をここに集約し、最近の会議と
/// 要確認件数を一目で見せる。詳しい一覧は引き続き `MeetingListView` が担う。
/// </summary>
public partial class DashboardView : UserControl
{
    private readonly IShell _shell;
    private const int RecentCount = 8;

    public DashboardView(IShell shell)
    {
        InitializeComponent();
        _shell = shell;
        Loaded += (_, _) => Refresh();
    }

    private void Refresh()
    {
        var all = AppServices.Store.List();
        var recent = all.Take(RecentCount).ToList();

        SubtitleText.Text = $"{DateTime.Now:yyyy年M月d日（ddd）}・すべてローカルで処理されます";
        TotalCountText.Text = all.Count.ToString();
        BusyCountText.Text = all.Count(m => m.State is MeetingState.Recorded or MeetingState.Transcribed).ToString();

        var rows = recent.Select(m => new Row(m, HasLowConfidence(m))).ToList();
        WarnCountText.Text = rows.Count(r => r.IsLowConfidence).ToString();

        EmptyText.Visibility = all.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = all.Count == 0
            ? "会議がまだありません。上の「録音を開始」または「音声を取り込む」から始めてください。"
            : "";

        RecentList.ItemsSource = rows;
        _shell.RefreshFooter();
    }

    /// <summary>
    /// 直近の会議に低信頼区間（T-33、反復・確信度・文字密度のいずれか）があるか。
    /// **直近の表示分のみを見る。**全履歴を毎回スキャンすると会議数が増えたときに遅くなる。
    /// </summary>
    private static bool HasLowConfidence(Meeting m)
    {
        if (m.State != MeetingState.Completed) return false;
        try { return AppServices.Store.LoadTranscript(m).Any(s => s.IsLowConfidence); }
        catch { return false; }
    }

    private void RecordCard_Click(object sender, RoutedEventArgs e)
    {
        var meeting = AppServices.Store.Create();
        _shell.Navigate(new CaptureView(_shell, meeting), "取り込み");
    }

    private void ImportCard_Click(object sender, RoutedEventArgs e)
    {
        var meeting = AppServices.Store.Create();
        _shell.Navigate(new CaptureView(_shell, meeting), "取り込み");
    }

    private void ShowAll_Click(object sender, MouseButtonEventArgs e) =>
        _shell.Navigate(new MeetingListView(_shell), "会議一覧");

    private void Row_Click(object sender, MouseButtonEventArgs e)
    {
        var meeting = ((Row)((FrameworkElement)sender).Tag).Meeting;

        if (meeting.State == MeetingState.Completed)
        {
            var items = AppServices.Store.LoadMinutes(meeting);
            _shell.Navigate(new MinutesView(_shell, meeting, items), meeting.Title);
        }
        else
        {
            _shell.Navigate(new CaptureView(_shell, meeting), "取り込み");
        }
    }

    /// <summary>一覧表示用の簡易ラッパー（`MeetingListView.Row` と同種の役割）。</summary>
    private sealed class Row
    {
        public Meeting Meeting { get; }
        public bool IsLowConfidence { get; }

        public Row(Meeting meeting, bool isLowConfidence)
        {
            Meeting = meeting;
            IsLowConfidence = isLowConfidence;
        }

        public string Title => Meeting.Title;

        public string MetaDisplay
        {
            get
            {
                var when = Meeting.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                var dur = Meeting.DurationSeconds > 0
                    ? TimeSpan.FromSeconds(Meeting.DurationSeconds).ToString(@"mm\:ss")
                    : "—";
                return $"{when}　・　{dur}";
            }
        }

        public string ChipText => (Meeting.State, IsLowConfidence) switch
        {
            (_, true) => "要確認",
            (MeetingState.Completed, _) => "完了",
            (MeetingState.Failed, _) => "失敗",
            (MeetingState.New, _) => "未処理",
            _ => "処理中",
        };

        private static Brush Res(string key) => (Brush)Application.Current.Resources[key];

        public Brush ChipBackground => (Meeting.State, IsLowConfidence) switch
        {
            (_, true) => Res("OchreSoftBrush"),
            (MeetingState.Completed, _) => Res("SageSoftBrush"),
            (MeetingState.Failed, _) => Res("BrickSoftBrush"),
            _ => Res("IndigoSoftBrush"),
        };

        public Brush ChipForeground => (Meeting.State, IsLowConfidence) switch
        {
            (_, true) => Res("OchreBrush"),
            (MeetingState.Completed, _) => Res("SageBrush"),
            (MeetingState.Failed, _) => Res("BrickBrush"),
            _ => Res("IndigoBrush"),
        };
    }
}
