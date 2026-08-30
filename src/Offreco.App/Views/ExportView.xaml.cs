using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Offreco.App.Services;
using Offreco.Core.Export;
using Offreco.Core.Meetings;

namespace Offreco.App.Views;

/// <summary>
/// 書き出し画面（docs/03 の3.1、F-19・F-29）。
/// Markdown / Word / テキストで書き出す。書き出し先は利用者が指定する。
/// </summary>
public partial class ExportView : UserControl
{
    private readonly IShell _shell;
    private readonly Meeting _meeting;
    private readonly IReadOnlyList<MinutesItem> _items;
    private readonly IReadOnlyList<TranscriptSegment> _transcript;
    private string? _lastSavedPath;

    public ExportView(IShell shell, Meeting meeting, IReadOnlyList<MinutesItem> items)
    {
        InitializeComponent();
        _shell = shell;
        _meeting = meeting;
        _items = items;
        // **文字起こし全文を付録として書き出す**（T-33、利用者フィードバックにより2026-08-30追加）。
        _transcript = AppServices.Store.LoadTranscript(meeting);
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var duration = TimeSpan.FromSeconds(_meeting.DurationSeconds);
        var safeTitle = string.Join("_", _meeting.Title.Split(Path.GetInvalidFileNameChars()));

        var dialog = new SaveFileDialog { FileName = safeTitle };

        if (WordRadio.IsChecked == true)
            dialog.Filter = "Word 文書 (*.docx)|*.docx";
        else if (TextRadio.IsChecked == true)
            dialog.Filter = "テキスト (*.txt)|*.txt";
        else
            dialog.Filter = "Markdown (*.md)|*.md";

        if (dialog.ShowDialog() != true) return;

        try
        {
            if (WordRadio.IsChecked == true)
            {
                DocxExporter.Save(dialog.FileName, _meeting, _items, duration, _transcript);
            }
            else if (TextRadio.IsChecked == true)
            {
                var text = PlainTextExporter.Build(_meeting, _items, duration, _transcript);
                File.WriteAllText(dialog.FileName, text);
            }
            else
            {
                var md = MarkdownExporter.Build(_meeting, _items, duration, _transcript);
                File.WriteAllText(dialog.FileName, md);
            }
        }
        catch (IOException ex)
        {
            MessageBox.Show($"書き出しに失敗しました: {ex.Message}", "オフレコ", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        _lastSavedPath = dialog.FileName;
        ResultText.Text = $"書き出しました: {dialog.FileName}";
        ResultBox.Visibility = Visibility.Visible;
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_lastSavedPath is null) return;
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastSavedPath}\"") { UseShellExecute = true });
    }

    private void BackToList_Click(object sender, RoutedEventArgs e) =>
        _shell.Navigate(new MeetingListView(_shell), "会議一覧");
}
