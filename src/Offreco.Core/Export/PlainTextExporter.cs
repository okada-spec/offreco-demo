using System.Globalization;
using System.Text;
using Offreco.Core.Meetings;

namespace Offreco.Core.Export;

/// <summary>テキスト形式での書き出し（docs/03 の F-19）。Markdown の記法を持たない同一構成。</summary>
public static class PlainTextExporter
{
    public static string Build(
        Meeting meeting, IReadOnlyList<MinutesItem> items, TimeSpan? duration = null,
        IReadOnlyList<TranscriptSegment>? transcript = null)
    {
        var sb = new StringBuilder();

        sb.AppendLine(meeting.Title);
        sb.AppendLine(new string('=', Width(meeting.Title)));
        sb.AppendLine();
        sb.AppendLine($"日時: {meeting.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm}");
        if (meeting.Participants.Count > 0)
            sb.AppendLine($"参加者: {string.Join("、", meeting.Participants)}");
        if (duration is { } d) sb.AppendLine($"録音の長さ: {FormatTime(d)}");
        sb.AppendLine();
        sb.AppendLine("この議事録は AI による下書きです。内容の正確性は保証されません。原本の録音で確認してください。");
        sb.AppendLine();

        Section(sb, "決定事項", items.Where(i => i.Kind == MinutesKind.Decision));
        Section(sb, "ToDo", items.Where(i => i.Kind == MinutesKind.Todo), showOwner: true);
        Section(sb, "未決事項", items.Where(i => i.Kind == MinutesKind.Open));

        // --- 付録：文字起こし全文（T-33、⚠は低信頼・暴走検出区間。原本の録音で確認すること）
        if (transcript is { Count: > 0 })
        {
            sb.AppendLine("[付録：文字起こし全文]");
            sb.AppendLine("⚠ の区間は文字起こしの確信度が低い、または暴走ループとして検出された。原本の録音で確認すること。");
            sb.AppendLine();
            foreach (var row in TranscriptBundle.Build(transcript))
            {
                var mark = row.IsLowConfidence ? "⚠ " : "  ";
                sb.AppendLine($"{mark}[{FormatTime(row.Start)}] {row.Text}");
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static void Section(StringBuilder sb, string title, IEnumerable<MinutesItem> items, bool showOwner = false)
    {
        sb.AppendLine($"[{title}]");
        var list = items.OrderBy(i => i.EvidenceAt).ToList();
        if (list.Count == 0) { sb.AppendLine("  なし"); sb.AppendLine(); return; }

        foreach (var item in list)
        {
            var owner = showOwner ? $"（担当: {(string.IsNullOrWhiteSpace(item.Owner) ? "未定" : item.Owner)}）" : "";
            sb.AppendLine($"  [{FormatTime(item.EvidenceAt)}] {item.Text} {owner}");
        }
        sb.AppendLine();
    }

    // 全角文字を2幅として見出し罫線の長さを合わせる（見た目だけの調整であり、精度は求めない）。
    private static int Width(string s) => s.Sum(c => c > 0x2E80 ? 2 : 1);

    private static string FormatTime(TimeSpan t) =>
        t.TotalHours >= 1
            ? t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : t.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
}
