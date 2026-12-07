using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinRT.Interop;

namespace DouyinLiveAssistant;

/// <summary>右下角 Fluent toast 通知，3.6 秒后淡出关闭。</summary>
public sealed partial class ToastWindow : Window
{
    private readonly DispatcherTimer _timer = new();
    private readonly AppWindow _appWindow;

    public ToastWindow(string title, string message)
    {
        InitializeComponent();
        TitleText.Text = title;
        MessageText.Text = message;

        _appWindow = GetAppWindowForCurrentWindow();
        _appWindow.Resize(new Windows.Graphics.SizeInt32(360, 104));
        // 屏幕右下角
        var display = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
        var area = display.WorkArea;
        int x = area.X + area.Width - 372;
        int y = area.Y + area.Height - 104 - 12;
        _appWindow.Move(new Windows.Graphics.PointInt32(x, y));

        _timer.Interval = TimeSpan.FromMilliseconds(3600);
        _timer.Tick += (_, _) => { _timer.Stop(); TryClose(); };
        _timer.Start();
    }

    private void TryClose()
    {
        try { Close(); } catch { }
    }

    private AppWindow GetAppWindowForCurrentWindow()
    {
        IntPtr hWnd = WindowNative.GetWindowHandle(this);
        WindowId id = Win32Interop.GetWindowIdFromWindow(hWnd);
        return AppWindow.GetFromWindowId(id);
    }
}
