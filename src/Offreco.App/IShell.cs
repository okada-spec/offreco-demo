using System.Windows.Controls;

namespace Offreco.App;

/// <summary>各画面がホスト（MainWindow）へ要求できること。画面はこれ以外を直接操作しない。</summary>
public interface IShell
{
    void Navigate(UserControl view, string title);
    void GoBack();

    /// <summary>録音中・処理中であることを示す。閉じる操作の確認に使う（docs/02 の6.4・N-4）。</summary>
    bool IsBusy { get; set; }

    void RefreshFooter();

    /// <summary>処理完了の通知（docs/04 の10.2、F-21・T-26）。タスクバーの点滅＋トレイのバルーン通知。</summary>
    void NotifyCompleted(string title, string message);
}
