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
public sealed record TranscriptSegment(int Id, TimeSpan Start, TimeSpan End, string Text);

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
