using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Offreco.Core.Meetings;

namespace Offreco.Core.Export;

/// <summary>
/// Word (.docx) への書き出し（docs/03 の F-19）。
///
/// **依存を増やさないため、OpenXML SDK は使わず最小限の OOXML を直接組み立てる。**
/// 見出し・段落のみを持つ、Word で開ける最小構成である。
/// </summary>
public static class DocxExporter
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    public static void Save(
        string path, Meeting meeting, IReadOnlyList<MinutesItem> items, TimeSpan? duration = null,
        IReadOnlyList<TranscriptSegment>? transcript = null)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        WriteEntry(zip, "[Content_Types].xml", ContentTypesXml);
        WriteEntry(zip, "_rels/.rels", RelsXml);
        WriteEntry(zip, "word/document.xml", BuildDocumentXml(meeting, items, duration, transcript));
    }

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static string BuildDocumentXml(
        Meeting meeting, IReadOnlyList<MinutesItem> items, TimeSpan? duration,
        IReadOnlyList<TranscriptSegment>? transcript)
    {
        var body = new XElement(W + "body");

        body.Add(Paragraph(meeting.Title, bold: true, sizeHalfPoints: 32));
        body.Add(Paragraph($"日時: {meeting.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm}"));
        if (meeting.Participants.Count > 0)
            body.Add(Paragraph($"参加者: {string.Join("、", meeting.Participants)}"));
        if (duration is { } d) body.Add(Paragraph($"録音の長さ: {FormatTime(d)}"));

        // AI 下書きである旨。受け取った人にも見えること（docs/03 の F-26）。
        body.Add(Paragraph("この議事録は AI による下書きです。内容の正確性は保証されません。原本の録音で確認してください。", italic: true));

        Section(body, "決定事項", items.Where(i => i.Kind == MinutesKind.Decision));
        Section(body, "ToDo", items.Where(i => i.Kind == MinutesKind.Todo), showOwner: true);
        Section(body, "未決事項", items.Where(i => i.Kind == MinutesKind.Open));

        // --- 付録：文字起こし全文（T-33、⚠は低信頼・暴走検出区間。原本の録音で確認すること）
        if (transcript is { Count: > 0 })
        {
            body.Add(Paragraph("付録：文字起こし全文", bold: true, sizeHalfPoints: 26));
            body.Add(Paragraph(
                "⚠ の区間は文字起こしの確信度が低い、または暴走ループとして検出された。原本の録音で確認すること。",
                italic: true));
            foreach (var row in TranscriptBundle.Build(transcript))
            {
                var mark = row.IsLowConfidence ? "⚠ " : "";
                body.Add(Paragraph($"{mark}[{FormatTime(row.Start)}] {row.Text}"));
            }
        }

        body.Add(new XElement(W + "sectPr"));

        var doc = new XElement(W + "document",
            new XAttribute(XNamespace.Xmlns + "w", W.NamespaceName), body);

        return new XDeclaration("1.0", "UTF-8", "yes") + Environment.NewLine + doc;
    }

    private static void Section(XElement body, string title, IEnumerable<MinutesItem> items, bool showOwner = false)
    {
        body.Add(Paragraph(title, bold: true, sizeHalfPoints: 26));

        var list = items.OrderBy(i => i.EvidenceAt).ToList();
        if (list.Count == 0) { body.Add(Paragraph("なし")); return; }

        foreach (var item in list)
        {
            var owner = showOwner ? $"（担当: {(string.IsNullOrWhiteSpace(item.Owner) ? "未定" : item.Owner)}）" : "";
            body.Add(Paragraph($"[{FormatTime(item.EvidenceAt)}] {item.Text} {owner}"));
        }
    }

    private static XElement Paragraph(string text, bool bold = false, bool italic = false, int? sizeHalfPoints = null)
    {
        var rPr = new XElement(W + "rPr");
        if (bold) rPr.Add(new XElement(W + "b"));
        if (italic) rPr.Add(new XElement(W + "i"));
        if (sizeHalfPoints is { } sz) rPr.Add(new XElement(W + "sz", new XAttribute(W + "val", sz)));

        var run = new XElement(W + "r");
        if (rPr.HasElements) run.Add(rPr);
        run.Add(new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), text));

        return new XElement(W + "p", run);
    }

    private static string FormatTime(TimeSpan t) =>
        t.TotalHours >= 1
            ? t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : t.ToString(@"mm\:ss", CultureInfo.InvariantCulture);

    private const string ContentTypesXml = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
          <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
          <Default Extension="xml" ContentType="application/xml"/>
          <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
        </Types>
        """;

    private const string RelsXml = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
          <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
        </Relationships>
        """;
}
