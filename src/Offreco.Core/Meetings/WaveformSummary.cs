namespace Offreco.Core.Meetings;

/// <summary>
/// 波形の振幅要約（docs/04 の8.1）。
///
/// **整形済み wav から振幅の要約を事前計算する。** 再描画のたびに音声を読み直さない。
/// 解像度（バケット数）は T-28。ここでは固定値を用いる。
/// </summary>
public static class WaveformSummary
{
    public static float[] Compute(string wavPath, int buckets = 400)
    {
        using var fs = File.OpenRead(wavPath);
        using var br = new BinaryReader(fs);

        // 本アプリケーションが生成する wav は 44 バイトの標準ヘッダを持つ 16bit PCM モノラルである。
        const int HeaderBytes = 44;
        long dataBytes = fs.Length - HeaderBytes;
        long sampleCount = dataBytes / 2;
        var result = new float[buckets];
        if (sampleCount <= 0) return result;

        long samplesPerBucket = Math.Max(1, sampleCount / buckets);
        fs.Position = HeaderBytes;

        for (int b = 0; b < buckets; b++)
        {
            long remaining = Math.Min(samplesPerBucket, sampleCount - b * samplesPerBucket);
            if (remaining <= 0) break;

            short max = 0;
            for (long i = 0; i < remaining; i++)
            {
                if (fs.Position + 2 > fs.Length) break;
                short s = br.ReadInt16();
                short abs = s < 0 ? (short)-s : s;
                if (abs > max) max = abs;
            }
            result[b] = max / 32768f;
        }
        return result;
    }
}
