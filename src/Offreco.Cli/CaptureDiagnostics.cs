using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Offreco.Cli;

/// <summary>
/// WASAPI の取り込み構成を実測で比較する。
///
/// 録音が動かないとき、原因が「権限」「デバイス」「取り込み構成」のどれにあるかを
/// 切り分ける手段が要る（docs/02 の9.2）。推測で構成を変えないための道具である。
/// </summary>
internal static class CaptureDiagnostics
{
    public static int Run(int seconds = 3)
    {
        using var enumerator = new MMDeviceEnumerator();

        var candidates = new (string Name, Func<MMDevice, WasapiRecorderBuilder> Configure)[]
        {
            ("共有モードのみ",            d => new WasapiRecorderBuilder().WithDevice(d).WithSharedMode()),
            ("共有＋イベント同期",        d => new WasapiRecorderBuilder().WithDevice(d).WithSharedMode().WithEventSync()),
            ("共有＋ポーリング同期",      d => new WasapiRecorderBuilder().WithDevice(d).WithSharedMode().WithPollingSync()),
            ("共有＋通信モード",          d => new WasapiRecorderBuilder().WithDevice(d).WithSharedMode().WithCommunicationsMode()),
            ("共有＋通信＋イベント同期",  d => new WasapiRecorderBuilder().WithDevice(d).WithSharedMode().WithCommunicationsMode().WithEventSync()),
        };

        foreach (var role in new[] { Role.Communications, Role.Console })
        {
            MMDevice device;
            try { device = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, role); }
            catch (Exception ex) { Console.WriteLine($"[{role}] 既定デバイスを取得できない: {ex.Message}"); continue; }

            using (device)
            {
                Console.WriteLine();
                Console.WriteLine($"=== 既定デバイス（{role}）: {device.FriendlyName}");
                Console.WriteLine($"    状態: {device.State} / 音量: {device.AudioEndpointVolume.MasterVolumeLevelScalar:P0} / ミュート: {device.AudioEndpointVolume.Mute}");

                foreach (var (name, configure) in candidates)
                {
                    Console.Write($"  {name,-22} … ");
                    Console.WriteLine(Probe(device, configure, seconds));
                }
            }
        }
        return 0;
    }

    private static string Probe(MMDevice device, Func<MMDevice, WasapiRecorderBuilder> configure, int seconds)
    {
        long bytes = 0;
        int callbacks = 0;
        float peak = 0f;
        Exception? failure = null;

        try
        {
            using var rec = configure(device).Build();
            var format = rec.WaveFormat;

            rec.DataAvailable += (buffer, flags, devicePosition, qpcPosition) =>
            {
                Interlocked.Increment(ref callbacks);
                Interlocked.Add(ref bytes, buffer.Length);

                if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
                {
                    for (int i = 0; i + 4 <= buffer.Length; i += 4)
                        peak = Math.Max(peak, Math.Abs(BitConverter.ToSingle(buffer.Slice(i, 4))));
                }
                else if (format.BitsPerSample == 16)
                {
                    for (int i = 0; i + 2 <= buffer.Length; i += 2)
                        peak = Math.Max(peak, Math.Abs(BitConverter.ToInt16(buffer.Slice(i, 2)) / 32768f));
                }
            };
            rec.RecordingStopped += (_, e) => failure ??= e.Exception;

            rec.StartRecording();
            Thread.Sleep(seconds * 1000);
            rec.StopRecording();
            Thread.Sleep(300);

            if (failure is not null) return $"停止時に例外: {failure.Message}";

            double expected = format.AverageBytesPerSecond * (double)seconds;
            double ratio = expected > 0 ? bytes / expected : 0;
            return $"{bytes,10:N0} バイト / {callbacks,4} 回 / 期待比 {ratio,5:P0} / 最大振幅 {peak,6:P1} / {format}";
        }
        catch (Exception ex)
        {
            return $"構築または開始に失敗: {ex.GetType().Name}: {ex.Message}";
        }
    }
}
