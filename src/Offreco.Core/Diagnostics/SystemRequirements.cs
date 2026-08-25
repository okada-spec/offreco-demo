namespace Offreco.Core.Diagnostics;

/// <summary>
/// 動作要件の事前判定（docs/03 の F-8、docs/02 の3.1）。
///
/// **処理を始めてから失敗させない。** 起動時と処理開始前の2回検証する（docs/04 の10.3）。
/// </summary>
public static class SystemRequirements
{
    /// <summary>
    /// **16.0 ではなく 15.0 を境界に使う。**
    /// Windows は「16GB」と表示される機体でも、ハードウェア予約分により実測は約15.x GBになる。
    /// 検証機自体が 15.6 GB であり（docs/01 の付録B.1）、境界を 16.0 とすると検証機自身が
    /// 判定に落ちる（実機検証で発見）。A-2 の実際の必要量は約9〜10GBであり、15GBには十分な余裕がある。
    /// </summary>
    public const double MinMemoryGb = 15.0;

    /// <summary>導入時に必要な空きディスク（docs/02 の3.1・3.2）。モデル取得を含む総所要量。</summary>
    public const double InstallDiskGb = 15.0;

    /// <summary>
    /// 処理実行時に必要な空きディスク（docs/02 の3.1）。
    /// **導入時の値（15GB）と混同してはならない。** 2回目以降の処理でこれを要求してはならない。
    /// </summary>
    public const double RuntimeDiskGb = 2.0;

    public sealed record CheckResult(bool Ok, string Message);

    /// <summary>
    /// 物理メモリの概算。<see cref="GC.GetGCMemoryInfo"/> の総利用可能量を用いる。
    /// 追加の P/Invoke を避けるための実用上の近似であり、厳密な物理メモリ量ではない。
    /// </summary>
    public static double TotalMemoryGb =>
        GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024.0 / 1024.0 / 1024.0;

    public static double FreeDiskGb(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return 0;
            return new DriveInfo(root).AvailableFreeSpace / 1024.0 / 1024.0 / 1024.0;
        }
        catch (IOException) { return 0; }
        catch (ArgumentException) { return 0; }
    }

    public static CheckResult CheckMemory()
    {
        var gb = TotalMemoryGb;
        return gb >= MinMemoryGb
            ? new CheckResult(true, $"メモリ {gb:F1} GB")
            : new CheckResult(false, $"メモリ不足（{gb:F1} GB）。16GB 以上が必要です（docs/01 の1.3）。");
    }

    /// <summary>処理実行時の判定（2GB）。導入時判定（15GB）とは別の値を使うこと。</summary>
    public static CheckResult CheckRuntimeDisk(string path)
    {
        var gb = FreeDiskGb(path);
        return gb >= RuntimeDiskGb
            ? new CheckResult(true, $"空きディスク {gb:F1} GB")
            : new CheckResult(false, $"空きディスク不足（{gb:F1} GB）。{RuntimeDiskGb} GB 以上が必要です。");
    }
}
