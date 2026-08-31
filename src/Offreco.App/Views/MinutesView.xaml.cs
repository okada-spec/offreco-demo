using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Offreco.App.Services;
using Offreco.Core.Meetings;

namespace Offreco.App.Views;

/// <summary>
/// 議事録画面（docs/03 の3.1・3.3、F-13〜F-18）。
///
/// 話者分離を非ゴールとしたため、成立条件は3点（波形マーカー・担当者の1クリック選択・語句検索）で置く（docs/03 の3.3）。
/// </summary>
public partial class MinutesView : UserControl
{
    private readonly IShell _shell;
    private readonly Meeting _meeting;
    private readonly List<MinutesRow> _allRows;
    private readonly List<TranscriptRow> _transcriptRows;
    private readonly TimeSpan _duration;
    private readonly float[]? _waveform;

    // **根拠時刻からの音声再生**（UX改善、2026-09-01）。原本の録音で文字起こしの
    // 真偽を確認できるようにする。「▶」は以前、文字起こし欄へスクロールするだけで
    // 実際には再生していなかった（利用者からの指摘により発見）。
    private readonly AudioPlaybackService _audio = new();
    private Button? _playingButton;

    public MinutesView(IShell shell, Meeting meeting, IReadOnlyList<MinutesItem> items)
    {
        InitializeComponent();
        _shell = shell;
        _meeting = meeting;

        // 担当者の候補：会議の参加者に加え、過去にこの会議で使われた名前を再利用できる（docs/04 の8.3）。
        var choices = new List<string>(meeting.Participants);
        foreach (var it in items)
            if (!string.IsNullOrWhiteSpace(it.Owner) && !choices.Contains(it.Owner!))
                choices.Add(it.Owner!);

        _allRows = items.Select(i => MinutesRow.From(i, choices)).ToList();

        var segments = AppServices.Store.LoadTranscript(meeting);
        _transcriptRows = BuildTranscriptRows(segments);
        _waveform = AppServices.Store.LoadWaveform(meeting);
        _duration = TimeSpan.FromSeconds(meeting.DurationSeconds);

        MeetingTitleText.Text = meeting.Title;
        MeetingMetaText.Text = $"{meeting.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm}　・　録音の長さ {FormatTime(_duration)}" +
            (meeting.Participants.Count > 0 ? $"　・　参加者: {string.Join("、", meeting.Participants)}" : "");

        TranscriptList.ItemsSource = _transcriptRows;
        Refresh();

        Loaded += (_, _) => DrawWaveform();
        Unloaded += (_, _) => _audio.Dispose();

        // 再生が終端に達したら、ボタンの見た目（▶）を戻す。
        // NAudio のコールバックは UI スレッドとは限らないため Dispatcher で戻す。
        _audio.Stopped += () => Dispatcher.Invoke(() =>
        {
            if (_playingButton is not null) _playingButton.Content = "▶";
            _playingButton = null;
        });
    }

    // ------------------------------------------------------------ 議事録一覧・検索（F-15・F-17）

    private void Refresh(string? query = null)
    {
        IEnumerable<MinutesRow> Filter(IEnumerable<MinutesRow> src) =>
            string.IsNullOrWhiteSpace(query)
                ? src
                : src.Where(r => r.Text.Contains(query!, StringComparison.OrdinalIgnoreCase));

        DecisionList.ItemsSource = Filter(_allRows.Where(r => r.Kind == MinutesKind.Decision)).ToList();
        TodoList.ItemsSource = Filter(_allRows.Where(r => r.Kind == MinutesKind.Todo)).ToList();
        OpenList.ItemsSource = Filter(_allRows.Where(r => r.Kind == MinutesKind.Open)).ToList();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var query = SearchBox.Text.Trim();
        Refresh(query);

        // 会議内検索の対象は文字起こし全文と議事録本文の両方である（docs/03 の T-18 解消済み）。
        if (query.Length == 0)
        {
            TranscriptList.ItemsSource = _transcriptRows;
        }
        else
        {
            var matches = _transcriptRows
                .Where(r => r.Text.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
            TranscriptList.ItemsSource = matches;
            if (matches.Count > 0)
            {
                TranscriptList.SelectedItem = matches[0];
                TranscriptList.ScrollIntoView(matches[0]);
            }
        }
    }

    private void ItemText_Changed(object sender, TextChangedEventArgs e)
    {
        // 編集は保持するが、書き出しでは印を付けない（docs/03 の2.8）。未修正の項目の信頼性を高く見せないためである。
        if (((FrameworkElement)sender).Tag is MinutesRow row) row.Edited = true;
    }

    /// <summary>
    /// 「▶」ボタン。文字起こし欄の該当行へ移動しつつ、根拠時刻から録音を再生する。
    /// 同じ項目をもう一度押すと停止する（UX改善、2026-09-01）。
    /// </summary>
    private void Play_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        if (button.Tag is not MinutesRow row) return;

        JumpToRow(row);

        if (ReferenceEquals(_playingButton, button))
        {
            StopPlayback();
            return;
        }

        StopPlayback();

        // **`recording.wav` 固定では見つからない場合がある。** 外部ファイルの取り込みは
        // 原本の拡張子のまま保存するため（docs/03 の F-7）、`FindRecordingPath` で探す。
        var path = AppServices.Store.FindRecordingPath(_meeting);
        if (path is null)
        {
            MessageBox.Show("録音原本が見つかりません。", "オフレコ", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            _audio.Play(path, row.EvidenceAt);
            _playingButton = button;
            button.Content = "■";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"再生できませんでした: {ex.Message}", "オフレコ", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void StopPlayback()
    {
        _audio.Stop();
        if (_playingButton is not null) _playingButton.Content = "▶";
        _playingButton = null;
    }

    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        var items = _allRows.Select(r => r.ToItem()).ToList();
        AppServices.Store.SaveMinutes(_meeting, items); // 修正の保存（docs/03 の F-15）
        _shell.Navigate(new ExportView(_shell, _meeting, items), "書き出し");
    }

    // ------------------------------------------------------------ 波形とマーカー（docs/04 の8.1・8.2）

    private void WaveCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => DrawWaveform();

    private void DrawWaveform()
    {
        WaveCanvas.Children.Clear();
        double w = WaveCanvas.ActualWidth, h = WaveCanvas.ActualHeight;
        if (w <= 0 || h <= 0) return;

        if (_waveform is { Length: > 0 })
        {
            double barW = w / _waveform.Length;
            for (int i = 0; i < _waveform.Length; i++)
            {
                double amp = Math.Max(0.03, _waveform[i]);
                double barH = amp * (h - 20);
                var rect = new Rectangle { Width = Math.Max(1, barW - 1), Height = barH, Fill = Brushes.SteelBlue };
                Canvas.SetLeft(rect, i * barW);
                Canvas.SetTop(rect, (h - 20 - barH) / 2 + 4);
                WaveCanvas.Children.Add(rect);
            }
        }
        else
        {
            var label = new TextBlock { Text = "波形データがありません", Foreground = Brushes.Gray, FontSize = 11 };
            Canvas.SetLeft(label, 8);
            Canvas.SetTop(label, h / 2 - 8);
            WaveCanvas.Children.Add(label);
        }

        if (_duration.TotalSeconds > 0) DrawMarkers(w);
    }

    private void DrawMarkers(double w)
    {
        // 波形上のマーカーが密集した場合、束ねて件数を示し、押すと展開する（docs/04 の8.2、T-16）。
        const double clusterPx = 10;
        var points = _allRows
            .Select(r => (X: r.EvidenceAt.TotalSeconds / _duration.TotalSeconds * w, Row: r))
            .OrderBy(p => p.X).ToList();

        var clusters = new List<List<(double X, MinutesRow Row)>>();
        foreach (var p in points)
        {
            if (clusters.Count > 0 && p.X - clusters[^1][^1].X <= clusterPx) clusters[^1].Add(p);
            else clusters.Add([p]);
        }

        foreach (var cluster in clusters)
        {
            double x = cluster.Average(c => c.X);
            var brush = cluster[0].Row.Kind switch
            {
                MinutesKind.Decision => Brushes.SteelBlue,
                MinutesKind.Todo => Brushes.SeaGreen,
                _ => Brushes.DarkOrange
            };

            var marker = new Ellipse
            {
                Width = 14,
                Height = 14,
                Fill = brush,
                Stroke = Brushes.White,
                StrokeThickness = 1,
                Cursor = Cursors.Hand,
                ToolTip = cluster.Count == 1 ? Trim(cluster[0].Row.Text) : $"{cluster.Count} 件"
            };
            Canvas.SetLeft(marker, x - 7);
            Canvas.SetTop(marker, 2);

            var captured = cluster;
            marker.MouseLeftButtonUp += (_, _) => OnMarkerClick(marker, captured);
            WaveCanvas.Children.Add(marker);

            if (cluster.Count > 1)
            {
                var count = new TextBlock { Text = cluster.Count.ToString(), FontSize = 9, Foreground = Brushes.White };
                Canvas.SetLeft(count, x - 4);
                Canvas.SetTop(count, 3);
                WaveCanvas.Children.Add(count);
            }
        }
    }

    private void OnMarkerClick(UIElement placementTarget, List<(double X, MinutesRow Row)> cluster)
    {
        if (cluster.Count == 1) { JumpToRow(cluster[0].Row); return; }

        // 束ねたマーカーを押すと展開する（T-16）。
        var menu = new ContextMenu { PlacementTarget = placementTarget };
        foreach (var (_, row) in cluster)
        {
            var mi = new MenuItem { Header = $"[{row.TimeLabel}] {Trim(row.Text)}" };
            mi.Click += (_, _) => JumpToRow(row);
            menu.Items.Add(mi);
        }
        menu.IsOpen = true;
    }

    private void JumpToRow(MinutesRow row)
    {
        // 根拠時刻から該当する発言箇所への移動（docs/03 の F-16）。
        var target = _transcriptRows.FirstOrDefault(t =>
            row.EvidenceSegmentId >= t.FirstSegmentId && row.EvidenceSegmentId <= t.LastSegmentId);
        if (target is null) return;

        if (!ReferenceEquals(TranscriptList.ItemsSource, _transcriptRows)) TranscriptList.ItemsSource = _transcriptRows;
        TranscriptList.SelectedItem = target;
        TranscriptList.ScrollIntoView(target);
    }

    private static string Trim(string s) => s.Length > 34 ? s[..34] + "…" : s;

    // ------------------------------------------------------------ 文字起こしの束ね（docs/04 の8.5）

    // **束ねロジックは Offreco.Core.Meetings.TranscriptBundle を使う（画面・書き出し共有、T-22）。**
    // 以前はここに独自実装を持っていたが、書き出し（Export）にも文字起こしを含めることに
    // なったため（2026-08-30）、共有化した。
    private static List<TranscriptRow> BuildTranscriptRows(IReadOnlyList<TranscriptSegment> segments) =>
        TranscriptBundle.Build(segments).Select(r => new TranscriptRow
        {
            FirstSegmentId = r.FirstSegmentId,
            LastSegmentId = r.LastSegmentId,
            Start = r.Start,
            Text = r.Text,
            IsLowConfidence = r.IsLowConfidence
        }).ToList();

    private static string FormatTime(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");
}

/// <summary>議事録1項目の編集用の表示行。<see cref="MinutesItem"/> は init 専用のため、編集にはこちらを介する。</summary>
internal sealed class MinutesRow
{
    public MinutesKind Kind { get; set; }
    public string Text { get; set; } = "";
    public int EvidenceSegmentId { get; set; }
    public TimeSpan EvidenceAt { get; set; }
    public string? Owner { get; set; }
    public bool Edited { get; set; }
    public List<string> ParticipantChoices { get; init; } = [];

    public string TimeLabel => EvidenceAt.TotalHours >= 1 ? EvidenceAt.ToString(@"h\:mm\:ss") : EvidenceAt.ToString(@"mm\:ss");

    public static MinutesRow From(MinutesItem item, List<string> choices) => new()
    {
        Kind = item.Kind,
        Text = item.Text,
        EvidenceSegmentId = item.EvidenceSegmentId,
        EvidenceAt = item.EvidenceAt,
        Owner = item.Owner,
        Edited = item.Edited,
        ParticipantChoices = choices
    };

    public MinutesItem ToItem() => new()
    {
        Kind = Kind,
        Text = Text,
        EvidenceSegmentId = EvidenceSegmentId,
        EvidenceAt = EvidenceAt,
        Owner = string.IsNullOrWhiteSpace(Owner) ? null : Owner,
        Edited = Edited
    };
}

/// <summary>無音の長さで束ねた文字起こしの1まとまり（docs/04 の8.5）。</summary>
internal sealed class TranscriptRow
{
    public required int FirstSegmentId { get; init; }
    public required int LastSegmentId { get; init; }
    public required TimeSpan Start { get; init; }
    public required string Text { get; init; }

    /// <summary>原本の録音で確認すべき区間か（T-33、04の8.5a）。低信頼または暴走ループとして検出済み。</summary>
    public bool IsLowConfidence { get; init; }

    public string Display =>
        $"{(IsLowConfidence ? "⚠ " : "")}[{(Start.TotalHours >= 1 ? Start.ToString(@"h\:mm\:ss") : Start.ToString(@"mm\:ss"))}] {Text}";
}
