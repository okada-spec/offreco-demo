using System.Text;

namespace Offreco.Core.Recording;

/// <summary>
/// wav ヘッダの書き込みと、異常終了したファイルの復旧（docs/04 の6.3、T-31）。
///
/// wav はサイズ欄を先頭に持つため、録音中は確定できない。電源断やクラッシュで
/// サイズ欄が 0 のまま残ると、多くの再生器と ffmpeg がファイルを空と見なす。
/// 逐次書き出し（docs/04 の6.3）で本体は残っているのに、ヘッダだけの理由で
/// 会議が失われる — これを防ぐのが本クラスの役割である。
/// </summary>
public static class WavHeader
{
    public const int HeaderBytes = 44;
    private const int RiffSizeOffset = 4;
    private const int DataSizeOffset = 40;

    /// <summary>サイズ欄を 0 にした 44 バイトのヘッダを書く。</summary>
    public static void WritePlaceholder(Stream stream, int sampleRate, int channels, int bitsPerSample)
    {
        int blockAlign = channels * bitsPerSample / 8;
        int byteRate = sampleRate * blockAlign;

        using var w = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        w.Write(0);                                     // 後で確定させる
        w.Write(Encoding.ASCII.GetBytes("WAVE"));
        w.Write(Encoding.ASCII.GetBytes("fmt "));
        w.Write(16);                                    // PCM の fmt チャンク長
        w.Write((short)1);                              // PCM
        w.Write((short)channels);
        w.Write(sampleRate);
        w.Write(byteRate);
        w.Write((short)blockAlign);
        w.Write((short)bitsPerSample);
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write(0);                                     // 後で確定させる
        w.Flush();
    }

    /// <summary>サイズ欄を確定させる。ストリームは書き込み後、末尾へ戻される。</summary>
    public static void FinalizeSizes(Stream stream, long dataBytes)
    {
        if (!stream.CanSeek) return;

        long resume = stream.Position;

        stream.Position = RiffSizeOffset;
        WriteInt32(stream, checked((int)(dataBytes + HeaderBytes - 8)));

        stream.Position = DataSizeOffset;
        WriteInt32(stream, checked((int)dataBytes));

        stream.Position = resume;
    }

    /// <summary>
    /// ヘッダが未確定の録音ファイルを復旧する（T-31）。
    ///
    /// 起動時に会議フォルダを走査して呼び出すこと。実ファイル長からサイズ欄を
    /// 再構成する。**録音本体は逐次書き出し済みであり、失われていない。**
    /// </summary>
    /// <returns>復旧した場合は true。健全なファイルや対象外の場合は false。</returns>
    public static bool TryRepair(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length <= HeaderBytes) return false;

        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Span<byte> head = stackalloc byte[HeaderBytes];
        if (fs.Read(head) != HeaderBytes) return false;
        if (!head[..4].SequenceEqual("RIFF"u8) || !head.Slice(8, 4).SequenceEqual("WAVE"u8)) return false;

        long actualData = info.Length - HeaderBytes;
        int recordedData = BitConverter.ToInt32(head.Slice(DataSizeOffset, 4));

        // サイズ欄が実態と一致していれば健全である。触らない。
        if (recordedData == actualData) return false;

        fs.Position = 0;
        FinalizeSizes(fs, actualData);
        fs.Flush(flushToDisk: true);
        return true;
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BitConverter.TryWriteBytes(buf, value);
        stream.Write(buf);
    }
}
