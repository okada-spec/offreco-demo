using System.Globalization;
using System.Text;
using Offreco.Core.Meetings;

namespace Offreco.Core.Export;

/// <summary>
/// 議事録の書き出し（docs/03 の2.8、docs/04 の7.4）。
///
/// **書き出した文書は、アプリケーションを持たない相手に渡る。**
/// 画面で見えていた文脈は一切引き継がれない。
/// </summary>
public static class MarkdownExporter
{
    public static string Build(
        Meeting meeting, IReadOnlyList<MinutesItem> items, TimeSpan? duration = null,
        IReadOnlyList<TranscriptSegment>? transcript = null)
    {
        var sb = new StringBuilder();

        // --- 会議のメタデータ。単体で議事録として成立させるため必須（docs/01 の AC-U12）
        sb.AppendLine($"# {meeting.Title}");
        sb.AppendLine();
        sb.AppendLine($"- 日時: {meeting.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm}");
        if (meeting.Participants.Count > 0)
            sb.AppendLine($"- 参加者: {string.Join("、", meeting.Participants)}");
        if (duration is { } d)
            sb.AppendLine($"- 録音の長さ: {FormatTime(d)}");
        sb.AppendLine();

        // --- AI 下書きである旨。受け取った人にも見えること（docs/03 の F-26）
        sb.AppendLine("> **この議事録は AI による下書きです。** 各項目の時刻は、根拠となった発言の位置を示します。");
        sb.AppendLine("> 内容の正確性は保証されません。**原本の録音で確認してください。**");
        sb.AppendLine();

        // --- 3区分。0件でも見出しを残す（docs/03 の2.8）
        Section(sb, "決定事項", items.Where(i => i.Kind == MinutesKind.Decision));
        Section(sb, "ToDo", items.Where(i => i.Kind == MinutesKind.Todo), showOwner: true);
        Section(sb, "未決事項", items.Where(i => i.Kind == MinutesKind.Open));

        // --- 付録：文字起こし全文（利用者フィードバックにより2026-08-30追加）。
        // **画面と同じ束ね（T-22）・同じ低信頼マーク（T-33、⚠）を使う。** 生の文字起こしを
        // 「正式な記録」であるかのように見せないため、⚠は書き出しでも必ず残すこと。
        if (transcript is { Count: > 0 })
        {
            sb.AppendLine("## 付録：文字起こし全文");
            sb.AppendLine();
            sb.AppendLine("> ⚠ の区間は文字起こしの確信度が低い、または暴走ループとして検出された。原本の録音で確認すること（T-33）。");
            sb.AppendLine();
            foreach (var row in TranscriptBundle.Build(transcript))
            {
                var mark = row.IsLowConfidence ? "⚠ " : "";
                sb.AppendLine($"{mark}[{FormatTime(row.Start)}] {row.Text}");
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    private static void Section(StringBuilder sb, string title, IEnumerable<MinutesItem> items, bool showOwner = false)
    {
        sb.AppendLine($"## {title}");
        sb.AppendLine();

        var list = items.OrderBy(i => i.EvidenceAt).ToList();
        if (list.Count == 0)
        {
            // **見出しごと消さない。** 抽出されなかったのか、元々無かったのかを判別できるようにする。
            sb.AppendLine("なし");
            sb.AppendLine();
            return;
        }

        foreach (var item in list)
        {
            // **修正した項目に印を付けない**（docs/03 の2.8）。文書全体が下書きである。
            var owner = showOwner ? $"【担当: {(string.IsNullOrWhiteSpace(item.Owner) ? "未定" : item.Owner)}】" : "";
            sb.AppendLine($"- {item.Text} {owner}`[{FormatTime(item.EvidenceAt)}]`");
        }
        sb.AppendLine();
    }

    /// <summary>根拠時刻の表記（docs/04 の7.4）。1時間を超える会議は `[H:MM:SS]`。</summary>
    private static string FormatTime(TimeSpan t) =>
        t.TotalHours >= 1
            ? t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : t.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
}
