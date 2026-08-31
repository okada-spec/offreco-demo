using System.Text.Json.Serialization;

namespace Offreco.Core.Meetings;

/// <summary>議事録の項目の種別（docs/01 の2章）。「論点」は初版の対象外である。</summary>
public enum MinutesKind
{
    /// <summary>会議で結論に至った事項。結論を述べた発言に帰着できるものに限る。</summary>
    Decision,

    /// <summary>会議後に誰かが行う作業。担当者は生成時点では空欄とする。</summary>
    Todo,

    /// <summary>議題に上がったが結論に至らなかった事項。議論の要約ではない。</summary>
    Open
}

/// <summary>
/// 文字起こしの1セグメント（docs/04 の7.1）。
/// whisper.cpp が出力する単位をそのまま使い、独自に再分割しない。
/// </summary>
/// <param name="AvgLogProb">
/// トークン平均対数確率（whisper.cppの`-ojf`出力から算出）。**未計算（過去の保存データ等）は `NaN`。**
/// </param>
/// <param name="RepeatCollapsed">
/// 暴走ループとして畳み込まれた区間か（`Transcriber.CollapseRepeatedRuns`、T-33）。
/// </param>
public sealed record TranscriptSegment(
    int Id, TimeSpan Start, TimeSpan End, string Text,
    double AvgLogProb = double.NaN, bool RepeatCollapsed = false)
{
    /// <summary>
    /// 画面で「原本の録音で確認を」と促すべきか（T-33、04の8.5a）。
    ///
    /// **確信度だけでは暴走ループを検出できない。** 暴走は自己強化的であり、
    /// むしろ通常より高い確信度で出力されることが実測で確認された（同一文言を
    /// 50回繰り返した区間の平均対数確率は、正常な区間の中央値より高かった）。
    /// そのため、畳み込み検出（<see cref="RepeatCollapsed"/>）と確信度のしきい値、
    /// **両方のいずれかに該当すれば低信頼とする。**
    /// </summary>
    public bool IsLowConfidence =>
        RepeatCollapsed
        || (!double.IsNaN(AvgLogProb) && AvgLogProb <= LowConfidenceThreshold)
        || IsImplausiblyDense;

    /// <summary>
    /// **実測による暫定値（T-33、2026-08-27〜28）。** 実会議の録音で、崩れた区間は
    /// -1.4以下、正常な区間は概ね-0.9より上だった。評価セット（T-39）が無いため、
    /// 安全側に-1.0で線を引く。**件数が少なく、確定した閾値ではない。**
    /// </summary>
    public const double LowConfidenceThreshold = -1.0;

    /// <summary>
    /// 文字密度（文字数÷秒数）が、人間の発話として物理的にありえない水準か
    /// （T-33、2026-08-31、Qiitaのコミュニティ知見を踏まえた検証で発見）。
    ///
    /// **`RepeatCollapsed` は連続する複数セグメントの反復しか検出できない。**
    /// 暴走ループの中には、1セグメント単体に大量の文字が極端に短い時間へ
    /// 押し込まれる異常（例：0.1秒に約90文字＝約900文字/秒）があり、これは
    /// 連続一致を前提とした畳み込みでは捉えられない。**確信度も効かないことが
    /// 実測済み**（自己強化的な暴走はむしろ高確信度になる）ため、3つ目の独立した
    /// 軸として文字密度を見る。
    /// </summary>
    private bool IsImplausiblyDense
    {
        get
        {
            var seconds = (End - Start).TotalSeconds;
            return seconds > 0 && Text.Length / seconds > MaxPlausibleCharsPerSecond;
        }
    }

    /// <summary>
    /// **実測による閾値（T-33、2026-08-31）。** 実会議の録音（271セグメント）で、
    /// 正常な区間の文字密度は最大でも約15.3文字/秒だった（中央値4.0、p99で11.7）。
    /// 安全マージンを見て20文字/秒とする。暴走ループの実例（約900文字/秒）はこの
    /// 45倍であり、判別に十分な余裕がある。
    /// </summary>
    public const double MaxPlausibleCharsPerSecond = 20.0;
}

/// <summary>
/// 議事録の1項目（docs/04 の7.3）。
/// <see cref="EvidenceSegmentId"/> は必須。根拠を辿れない項目は出力しない。
/// </summary>
public sealed record MinutesItem
{
    public required MinutesKind Kind { get; init; }
    public required string Text { get; init; }

    /// <summary>根拠となったセグメントの ID。空を許さない（docs/03 の F-13）。</summary>
    public required int EvidenceSegmentId { get; init; }

    /// <summary>根拠時刻。**LLM に書かせず、セグメント ID から機械が引く**（docs/04 の5.3）。</summary>
    public required TimeSpan EvidenceAt { get; init; }

    /// <summary>担当者。ToDo のみ。生成時点では空（docs/03 の F-14）。</summary>
    public string? Owner { get; init; }

    /// <summary>利用者が編集したか。書き出しでは区別しない（docs/03 の2.8）。</summary>
    public bool Edited { get; init; }
}

/// <summary>
/// 会議。本アプリケーションが扱う処理の単位であり、録音ファイルではない（docs/01 の2章）。
/// </summary>
public sealed record Meeting
{
    public required string Id { get; init; }

    /// <summary>会議の名称。空を許さない。未入力時は日時から既定値を作る（docs/04 の7.0）。</summary>
    public required string Title { get; set; }

    public required DateTimeOffset StartedAt { get; set; }
    public IList<string> Participants { get; init; } = new List<string>();
    public double DurationSeconds { get; set; }
    public MeetingState State { get; set; } = MeetingState.New;

    /// <summary>使用したプロンプトのファイル名とハッシュ。**省くと評価が成立しない**（docs/04 の7.0）。</summary>
    public string? PromptRef { get; set; }

    public string? ModelRef { get; set; }
    public string? TranscribeModelRef { get; set; }

    [JsonIgnore] public string Folder { get; set; } = "";
}

public enum MeetingState { New, Recorded, Transcribed, Completed, Failed }
