using System.Windows;
using Offreco.App.Services;

namespace Offreco.App;

public partial class App : Application
{
    public App()
    {
        // **Windowsのシステムテーマ（ライト/ダーク）に自動追従する**（UX改善、2026-09-01）。
        ThemeService.ApplyAndWatch();

        DispatcherUnhandledException += (_, e) =>
        {
            // 起動時や画面遷移時の例外で、確認なくクラッシュさせない（検証用の簡易ログ）。
            try
            {
                var log = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "offreco-crash.log");
                System.IO.File.WriteAllText(log, e.Exception.ToString());
            }
            catch { }
            MessageBox.Show(e.Exception.Message, "オフレコ - エラー");
            e.Handled = true;
        };
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppServices.Ollama.Dispose();
        base.OnExit(e);
    }
}
