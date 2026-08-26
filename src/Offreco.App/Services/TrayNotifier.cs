using System.Drawing;
using System.Windows.Forms;

namespace Offreco.App.Services;

/// <summary>
/// 処理完了時の通知（docs/04 の10.2、T-26）。
///
/// **トースト通知は見送る。** 非パッケージ配布ではアプリ ID の登録が必要になり、
/// 追加の依存が増える。**タスクバーの点滅＋トレイのバルーン通知を採用する。**
/// 追加の依存（Windows App SDK 等）を持たない、`System.Windows.Forms.NotifyIcon` のみで足りる。
/// </summary>
public sealed class TrayNotifier : IDisposable
{
    private readonly NotifyIcon _icon;

    public TrayNotifier()
    {
        _icon = new NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = "オフレコ",
            Visible = false
        };
    }

    /// <summary>
    /// 完了を通知する（F-21）。**ウィンドウを閉じていても処理は継続するため**、
    /// 前面に無いときに気づける手段が要る。
    /// </summary>
    public void NotifyCompleted(string title, string message)
    {
        _icon.Visible = true;
        _icon.BalloonTipTitle = title;
        _icon.BalloonTipText = message;
        _icon.ShowBalloonTip(5000);
    }

    /// <summary>タスクバーの点滅（10.2）。ウィンドウが前面に無いときの補助。</summary>
    public static void FlashTaskbar(System.Windows.Window window)
    {
        if (!System.Windows.Interop.ComponentDispatcher.IsThreadModal)
        {
            var helper = new System.Windows.Interop.WindowInteropHelper(window);
            if (helper.Handle != IntPtr.Zero) NativeFlash(helper.Handle);
        }
    }

    private static void NativeFlash(IntPtr hwnd)
    {
        var info = new FLASHWINFO
        {
            cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<FLASHWINFO>(),
            hwnd = hwnd,
            dwFlags = 0x00000003, // FLASHW_ALL
            uCount = 3,
            dwTimeout = 0
        };
        FlashWindowEx(ref info);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
