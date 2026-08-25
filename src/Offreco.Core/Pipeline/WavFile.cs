namespace Offreco.Core.Pipeline;

/// <summary>16bit PCM wav の長さを読む。単一の実装に集約する（以前は CLI と WPF に重複していた）。</summary>
public static class WavFile
{
    public static double DurationSeconds(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs);
            if (fs.Length < 44) return 0;

            fs.Position = 24; int sampleRate = br.ReadInt32();
            fs.Position = 22; int channels = br.ReadInt16();
            fs.Position = 34; int bits = br.ReadInt16();

            long dataBytes = fs.Length - 44;
            int bytesPerSecond = sampleRate * channels * (bits / 8);
            return bytesPerSecond > 0 ? (double)dataBytes / bytesPerSecond : 0;
        }
        catch (IOException) { return 0; }
    }
}
