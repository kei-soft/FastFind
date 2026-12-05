using System.Windows;
using Forms = System.Windows.Forms;

namespace FastFind;

/// <summary>시계표시줄(알림 영역) 아이콘. 메인 창을 닫으면 숨기기만 하고, 아이콘으로 다시 연다.</summary>
static class Tray
{
    static Forms.NotifyIcon? icon;
    static Window? main;
    public static bool Quitting;      // true면 창 닫기가 실제 종료
    public static bool Active => icon != null;

    public static void Init(Window w)
    {
        main = w;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open FastFind", null, (_, _) => Show());
        menu.Items.Add("Exit", null, (_, _) => Quit());
        icon = new Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
            Text = "FastFind",
            Visible = true,
            ContextMenuStrip = menu,
        };
        icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) Show(); };
        Application.Current.SessionEnding += (_, _) => Quitting = true;   // 로그오프/종료를 막지 않는다
    }

    /// <summary>숨겨진 창을 다시 보여 앞으로 가져온다.</summary>
    public static void Show()
    {
        if (main == null) return;
        main.Show();
        if (main.WindowState == WindowState.Minimized) main.WindowState = WindowState.Normal;
        main.Activate();
    }

    /// <summary>실제 종료: 트레이 아이콘을 지우고 앱을 끝낸다.</summary>
    public static void Quit()
    {
        Quitting = true;
        if (icon != null) { icon.Visible = false; icon.Dispose(); icon = null; }
        Application.Current.Shutdown();
    }
}
