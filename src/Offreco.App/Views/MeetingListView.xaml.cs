using System.IO;
using System.Windows;
using System.Windows.Controls;
using Offreco.App.Services;
using Offreco.Core.Meetings;

namespace Offreco.App.Views;

/// <summary>
/// 会議一覧画面（docs/03 の3.1、F-27・F-28）。
/// **2回目以降の利用者が最初に見る画面である。** 一覧はフォルダの走査から再構築する（docs/04 の8.7）。
/// </summary>
public partial class MeetingListView : UserControl
{
    private readonly IShell _shell;

    public MeetingListView(IShell shell)
    {
        InitializeComponent();
        _shell = shell;
        Loaded += (_, _) => Refresh();
    }

    private void Refresh()
    {
        var meetings = AppServices.Store.List();

        // 会議が0件のときに、何をすればよいかを示す（docs/04 の8.7）。
        EmptyText.Visibility = meetings.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyText.Text = meetings.Count == 0
            ? "会議がまだありません。右上の「＋ 新しい会議」から始めてください。"
            : "";

        MeetingsList.ItemsSource = meetings.Select(m => new Row(m)).ToList();
        _shell.RefreshFooter();
    }

    private void NewMeetingButton_Click(object sender, RoutedEventArgs e)
    {
        var meeting = AppServices.Store.Create();
        _shell.Navigate(new CaptureView(_shell, meeting), "取り込み");
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        var meeting = ((Row)((Button)sender).Tag).Meeting;

        // 完了済みなら議事録へ、それ以外は取り込み・処理からやり直す（再開の細かな状態復元は初版の範囲外）。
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

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        var meeting = ((Row)((Button)sender).Tag).Meeting;
        var result = MessageBox.Show($"「{meeting.Title}」を削除します。録音・文字起こし・議事録が失われます。よろしいですか？",
            "オフレコ", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (result != MessageBoxResult.Yes) return;

        try { Directory.Delete(meeting.Folder, recursive: true); }
        catch (IOException ex) { MessageBox.Show($"削除できませんでした: {ex.Message}"); }

        Refresh();
    }

    /// <summary>一覧表示用の簡易ラッパー。Meeting 自体は表示専用のプロパティを持たない。</summary>
    private sealed class Row(Meeting meeting)
    {
        public Meeting Meeting { get; } = meeting;
        public string Title => Meeting.Title;
        public string StartedAtDisplay => Meeting.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        public string StateDisplay => Meeting.State switch
        {
            MeetingState.New => "未処理",
            MeetingState.Recorded => "録音済み",
            MeetingState.Transcribed => "処理中",
            MeetingState.Completed => "完了",
            MeetingState.Failed => "失敗",
            _ => Meeting.State.ToString()
        };
    }
}
