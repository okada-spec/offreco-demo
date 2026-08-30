namespace Offreco.Core.Meetings;

/// <summary>
/// 文字起こしセグメントを、無音の切れ目で束ねて表示用の1行にする（docs/03 の3.4、T-22）。
///
/// **画面（MinutesView）と書き出し（Export）の両方で同じ束ね方を使う。** 以前は
/// WPF 側にのみ実装があり、書き出しには文字起こしを含めていなかった。文字起こしを
/// 書き出しにも含めることになったため（T-33、利用者フィードバックにより2026-08-30
/// 追加）、束ねロジックを共有化した。**画面と書き出しで束ね方がずれると、同じ会議でも
/// 見た目が食い違う。**
/// </summary>
public static class TranscriptBundle
{
    // **無音ギャップだけでは足りない。** 実測で判明した問題：合成音声のように文間の無音が
    // 短い（または無い）音源では、ギャップが一度も閾値を超えず、10分・81セグメントが
    // 単一の塊になった。上限（時間・文字数）による強制分割を併用する（docs/04 の8.5）。
    private const double GapThresholdSeconds = 1.5;
    private const double MaxSpanSeconds = 20.0;
    private const int MaxChars = 200;

    public static List<Row> Build(IReadOnlyList<TranscriptSegment> segments)
    {
        var rows = new List<Row>();
        if (segments.Count == 0) return rows;

        var bucket = new List<TranscriptSegment> { segments[0] };
        for (int i = 1; i < segments.Count; i++)
        {
            var gap = segments[i].Start - segments[i - 1].End;
            var bucketSpan = (segments[i].Start - bucket[0].Start).TotalSeconds;
            var bucketChars = bucket.Sum(s => s.Text.Length);

            if (gap.TotalSeconds > GapThresholdSeconds || bucketSpan > MaxSpanSeconds || bucketChars > MaxChars)
            {
                rows.Add(Combine(bucket));
                bucket = [];
            }
            bucket.Add(segments[i]);
        }
        if (bucket.Count > 0) rows.Add(Combine(bucket));
        return rows;
    }

    private static Row Combine(List<TranscriptSegment> bucket) => new(
        FirstSegmentId: bucket[0].Id,
        LastSegmentId: bucket[^1].Id,
        Start: bucket[0].Start,
        Text: string.Join(" ", bucket.Select(s => s.Text)),
        // 束ねた区間のいずれか1件でも低信頼なら、行全体に注意を促す（T-33、04の8.5a）。
        IsLowConfidence: bucket.Any(s => s.IsLowConfidence));

    /// <summary>束ねた文字起こしの1行。</summary>
    public readonly record struct Row(
        int FirstSegmentId, int LastSegmentId, TimeSpan Start, string Text, bool IsLowConfidence);
}
