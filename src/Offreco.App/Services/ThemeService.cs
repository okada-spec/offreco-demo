using System.Windows;
using Microsoft.Win32;

namespace Offreco.App.Services;

/// <summary>
/// Windows のシステムテーマ（ライト/ダーク）に自動追従する（UX改善、2026-09-01）。
///
/// **通信は発生しない。** レジストリの読み取りのみで、セットアップ完了後は
/// 一切通信しないという方針（docs/02 の1.3・N-14）に反しない。
///
/// `Themes/Light.xaml` と `Themes/Dark.xaml` は同じキー名の `SolidColorBrush` を
/// 持ち、画面側は `{DynamicResource ...}` でこれらを参照する。切り替えは
/// `Application.Resources.MergedDictionaries` の中身を丸ごと入れ替えることで行う。
/// </summary>
public static class ThemeService
{
    private const string RegistryPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string RegistryValue = "AppsUseLightTheme";

    private static bool _watching;

    /// <summary>現在の Windows テーマを判定し、対応するリソースを適用する。以後の変更も監視する。</summary>
    public static void ApplyAndWatch()
    {
        Apply(IsSystemLight());

        if (_watching) return;
        _watching = true;

        // **ユーザーが設定アプリでテーマを切り替えたら、アプリ再起動なしで追従する。**
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category != UserPreferenceCategory.General) return;
            Application.Current?.Dispatcher.Invoke(() => Apply(IsSystemLight()));
        };
    }

    private static bool IsSystemLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryPath);
            var value = key?.GetValue(RegistryValue);
            // **既定はライト。** 値が読めない環境（古いWindowsやポリシー制限）では
            // 安全側としてライトテーマを使う。
            return value is not int i || i != 0;
        }
        catch
        {
            return true;
        }
    }

    private static void Apply(bool light)
    {
        var app = Application.Current;
        if (app is null) return;

        var uri = new Uri(light ? "Themes/Light.xaml" : "Themes/Dark.xaml", UriKind.Relative);
        var dict = new ResourceDictionary { Source = uri };

        // 既存のテーマ辞書だけを差し替える（他のリソースは触らない）。
        var merged = app.Resources.MergedDictionaries;
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            if (merged[i].Source is { } src && src.OriginalString.Contains("Themes/"))
                merged.RemoveAt(i);
        }
        merged.Add(dict);
    }
}
