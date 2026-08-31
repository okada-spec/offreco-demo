using System.Text.Json;

namespace Offreco.Core.Meetings;

/// <summary>
/// 会議の保存（docs/04 の7.0・7.5）。
///
/// 会議1件につき1フォルダとし、**一覧はフォルダの走査から再構築する。**
/// アプリケーション全体の索引ファイルに集約しない。索引が壊れると全会議が失われる。
/// </summary>
public sealed class MeetingStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string Root { get; }

    public MeetingStore(string? root = null)
    {
        Root = root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Offreco", "meetings");
        Directory.CreateDirectory(Root);
    }

    public string MeetingFolder(Meeting m) => Path.Combine(Root, m.Id);
    public string RecordingPath(Meeting m) => Path.Combine(MeetingFolder(m), "recording.wav");
    public string PreparedPath(Meeting m) => Path.Combine(MeetingFolder(m), "prepared.wav");

    /// <summary>
    /// 実際に存在する録音原本を探す（UX改善、2026-09-01。音声再生機能の追加で発見）。
    ///
    /// **`RecordingPath` は `recording.wav` 固定だが、外部ファイルの取り込みでは
    /// 原本の拡張子のまま保存する**（`CaptureView.ImportButton_Click`、docs/03 の F-7。
    /// 原本を変換せず保持するため）。そのため mp3/m4a/mp4 で取り込んだ会議では
    /// `recording.wav` が存在せず、固定パスに依存する呼び出し元（音声再生）が
    /// ファイルを見つけられなかった。
    /// </summary>
    public string? FindRecordingPath(Meeting m)
    {
        var wav = RecordingPath(m);
        if (File.Exists(wav)) return wav;

        return Directory.EnumerateFiles(MeetingFolder(m), "recording.*").FirstOrDefault();
    }

    public string TranscriptPath(Meeting m) => Path.Combine(MeetingFolder(m), "transcript.json");
    public string MinutesPath(Meeting m) => Path.Combine(MeetingFolder(m), "minutes.json");
    public string WaveformPath(Meeting m) => Path.Combine(MeetingFolder(m), "waveform.json");
    private static string MetaPath(string folder) => Path.Combine(folder, "meeting.json");

    public Meeting Create(string? title = null, DateTimeOffset? startedAt = null)
    {
        var at = startedAt ?? DateTimeOffset.Now;
        var meeting = new Meeting
        {
            Id = at.ToString("yyyyMMdd-HHmmss"),
            // 名称の入力を必須にしない。既定値を置き、後から変更できるようにする（docs/03 の2.12）。
            Title = string.IsNullOrWhiteSpace(title) ? $"会議 {at:yyyy-MM-dd HH:mm}" : title.Trim(),
            StartedAt = at
        };
        meeting.Folder = MeetingFolder(meeting);
        Directory.CreateDirectory(meeting.Folder);
        Save(meeting);
        return meeting;
    }

    public void Save(Meeting m)
    {
        Directory.CreateDirectory(MeetingFolder(m));
        File.WriteAllText(MetaPath(MeetingFolder(m)), JsonSerializer.Serialize(m, Json));
    }

    /// <summary>会議を一覧する。フォルダの走査のみで構築する（docs/04 の8.7）。</summary>
    public IReadOnlyList<Meeting> List()
    {
        var list = new List<Meeting>();
        if (!Directory.Exists(Root)) return list;

        foreach (var folder in Directory.EnumerateDirectories(Root))
        {
            var meta = MetaPath(folder);
            if (!File.Exists(meta)) continue;
            try
            {
                var m = JsonSerializer.Deserialize<Meeting>(File.ReadAllText(meta), Json);
                if (m is null) continue;
                m.Folder = folder;
                list.Add(m);
            }
            catch (JsonException)
            {
                // 1件が壊れても一覧全体を落とさない。索引に依存しない設計の利点である。
            }
        }
        return list.OrderByDescending(m => m.StartedAt).ToList();
    }

    public Meeting? Find(string id) => List().FirstOrDefault(m => m.Id == id);

    public void SaveTranscript(Meeting m, IReadOnlyList<TranscriptSegment> segments) =>
        File.WriteAllText(TranscriptPath(m), JsonSerializer.Serialize(segments, Json));

    public IReadOnlyList<TranscriptSegment> LoadTranscript(Meeting m)
    {
        var path = TranscriptPath(m);
        if (!File.Exists(path)) return [];
        return JsonSerializer.Deserialize<List<TranscriptSegment>>(File.ReadAllText(path), Json) ?? [];
    }

    public void SaveMinutes(Meeting m, IReadOnlyList<MinutesItem> items) =>
        File.WriteAllText(MinutesPath(m), JsonSerializer.Serialize(items, Json));

    /// <summary>
    /// 波形データの保存（docs/04 の8.1）。**事前計算し、保存する。再描画のたびに音声を読み直さない。**
    /// </summary>
    public void SaveWaveform(Meeting m, float[] buckets) =>
        File.WriteAllText(WaveformPath(m), JsonSerializer.Serialize(buckets, Json));

    public float[]? LoadWaveform(Meeting m)
    {
        var path = WaveformPath(m);
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<float[]>(File.ReadAllText(path), Json);
    }

    public IReadOnlyList<MinutesItem> LoadMinutes(Meeting m)
    {
        var path = MinutesPath(m);
        if (!File.Exists(path)) return [];
        return JsonSerializer.Deserialize<List<MinutesItem>>(File.ReadAllText(path), Json) ?? [];
    }

    /// <summary>
    /// 保存先の総使用量（docs/03 の D-10）。
    /// **継続利用に伴い増加し続けることを、利用者に明示すること。** 自動削除はしない。
    /// </summary>
    public long TotalSizeBytes()
    {
        if (!Directory.Exists(Root)) return 0;
        long total = 0;
        foreach (var f in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
        {
            try { total += new FileInfo(f).Length; } catch (IOException) { }
        }
        return total;
    }

    /// <summary>中間ファイルを削除する。**録音原本は削除しない**（docs/04 の7.5）。</summary>
    public void CleanIntermediate(Meeting m)
    {
        var prepared = PreparedPath(m);
        if (File.Exists(prepared) && !string.Equals(prepared, RecordingPath(m), StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(prepared); } catch (IOException) { /* 残っても害はない */ }
        }
    }
}
