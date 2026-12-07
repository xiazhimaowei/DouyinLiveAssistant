using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using DouyinLiveAssistant.Models;
using DouyinLiveAssistant.Services;
using WinRT.Interop;

namespace DouyinLiveAssistant;

public sealed partial class MainWindow : Window
{
    private readonly ConfigService _cfgSvc;
    private readonly CaptureEngine _engine;
    private AppConfig _cfg;
    private GuiState _state;
    private readonly DispatcherTimer _uiTimer = new();
    private readonly Queue<string> _logQueue = new();
    private readonly object _logLock = new();
    private readonly List<TextBox> _tplInputs = new();
    private readonly List<TextBlock> _tplFixed = new();

    private DispatcherTimer? _tplTimer;
    private int _tplTimerMins = 10;

    private string _lastAnchorTag = "";

    public MainWindow()
    {
        InitializeComponent();

        // Mica 材质（Windows 11 Fluent 标志性背景）
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();
        }

        var appDir = AppContext.BaseDirectory;
        _cfgSvc = new ConfigService(appDir);
        _cfg = _cfgSvc.LoadConfig();
        _state = _cfgSvc.LoadState();

        _engine = new CaptureEngine(_cfgSvc);
        _engine.Log += line => { lock (_logLock) _logQueue.Enqueue(line); };
        _engine.Status += s => StatusText.Text = s;
        _engine.Counts += (t, s) => CountText.Text = $"已捕获 {t} · 已发送 {s}";
        _engine.Anchor += (room, name) =>
        {
            var tag = room + "|" + name;
            if (tag != _lastAnchorTag)
            {
                _lastAnchorTag = tag;
                if (_cfgSvc.SetAnchor(_cfg, room, name)) RefreshRoomDropDown();
            }
        };

        SetupUI();
        RestoreState();

        _uiTimer.Interval = TimeSpan.FromMilliseconds(250);
        _uiTimer.Tick += UiTimer_Tick;
        _uiTimer.Start();

        Closed += MainWindow_Closed;
    }

    private void SetupUI()
    {
        StartBtn.Click += StartBtn_Click;
        StopBtn.Click += (_, _) => _engine.Stop();
        ConfigBtn.Click += (_, _) => OpenConfigWindow();
        HistoryBtn.Click += (_, _) => OpenHistoryWindow();
        BrowseBtn.Click += (_, _) => BrowseOutput();

        RoomBox.DropDownOpened += (_, _) => RefreshRoomDropDown();
        RoomBox.DropDownClosed += (_, _) =>
        {
            if (RoomBox.SelectedItem is RoomHistoryEntry hit)
            {
                RoomBox.SelectedItem = null;
                RoomBox.Text = hit.Url;
                TryApplyRoomCfg(hit.Url, true);
            }
        };
        // 手动输入/粘贴后自动套用记忆配置（失焦或回车提交时触发）
        RoomBox.LostFocus += (_, _) => TryApplyRoomCfg(RoomBox.Text, false);
        RoomBox.TextSubmitted += (_, _) => TryApplyRoomCfg(RoomBox.Text, false);

        ChkWelcome.Toggled += (_, _) => { };
        ChkLike.Toggled += (_, _) => { };
        ChkGift.Toggled += (_, _) => { };
        ChkFollow.Toggled += (_, _) => { };

        RefreshTplRows();
        RefreshRoomDropDown();
    }

    private void RestoreState()
    {
        _tplTimerMins = _state.TplTimerMins is >= 1 and <= 1440 ? _state.TplTimerMins : 10;
        RoomBox.Text = _state.Room;
        OutBox.Text = _state.Out;
        MinBox.Text = string.IsNullOrEmpty(_state.Mins) ? "0" : _state.Mins;
        ChkWelcome.IsOn = _state.ChkWelcome;
        ChkLike.IsOn = _state.ChkLike;
        ChkGift.IsOn = _state.ChkGift;
        ChkFollow.IsOn = _state.ChkFollow;

        // 恢复模板填写值
        int vi = 0;
        foreach (var tb in _tplInputs)
        {
            if (vi < _state.TplValues.Count) tb.Text = _state.TplValues[vi];
            vi++;
        }
        AppendLog("已恢复上次退出时的配置。");
        AppendLog("就绪。粘贴直播间链接后点击 [开始捕获]。");
    }

    private string CollectState()
    {
        var st = new GuiState
        {
            Room = RoomBox.Text,
            Out = OutBox.Text,
            Mins = MinBox.Text,
            ChkWelcome = ChkWelcome.IsOn,
            ChkLike = ChkLike.IsOn,
            ChkGift = ChkGift.IsOn,
            ChkFollow = ChkFollow.IsOn,
            TplTimerMins = _tplTimerMins,
            TplValues = _tplInputs.Select(t => t.Text).ToList()
        };
        return "";
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        _uiTimer.Stop();
        _tplTimer?.Stop();
        var st = new GuiState
        {
            Room = RoomBox.Text, Out = OutBox.Text, Mins = MinBox.Text,
            ChkWelcome = ChkWelcome.IsOn, ChkLike = ChkLike.IsOn,
            ChkGift = ChkGift.IsOn, ChkFollow = ChkFollow.IsOn,
            TplTimerMins = _tplTimerMins,
            TplValues = _tplInputs.Select(t => t.Text).ToList()
        };
        _cfgSvc.SaveState(st);
        _engine.Stop();
    }

    private void StartBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_engine.IsRunning) return;
        var room = RoomBox.Text.Trim();
        if (string.IsNullOrEmpty(room)) { StatusText.Text = "请先填写直播间链接或房间号"; return; }

        _cfgSvc.AddRoom(_cfg, room);
        _cfgSvc.SaveRoomSnapshot(_cfg, room);
        _lastAnchorTag = "";

        var outPath = OutBox.Text.Trim();
        if (string.IsNullOrEmpty(outPath))
        {
            outPath = Path.Combine(_cfgSvc.DataDir, $"douyin_chat_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
            OutBox.Text = outPath;
        }
        if (!Path.IsPathRooted(outPath))
        {
            outPath = Path.GetFullPath(outPath);
            OutBox.Text = outPath;
        }
        int.TryParse(MinBox.Text, out int mins);

        _engine.Start(room, outPath, mins, _cfg,
            ChkWelcome.IsOn, ChkLike.IsOn, ChkGift.IsOn, ChkFollow.IsOn);

        StartBtn.IsEnabled = false;
        StopBtn.IsEnabled = true;
        StatusDot.Fill = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Green);
    }

    private void BrowseOutput()
    {
        // WinUI 3 无内置 SaveFileDialog，用文本方式让用户填写；这里给个默认路径
        var def = Path.Combine(_cfgSvc.DataDir, $"douyin_chat_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
        if (string.IsNullOrEmpty(OutBox.Text)) OutBox.Text = def;
        AppendLog("日志路径可直接编辑; 留空则自动保存到数据目录: " + _cfgSvc.DataDir);
    }

    private void UiTimer_Tick(object? sender, object e)
    {
        // 排空日志队列
        var batch = new List<string>();
        lock (_logLock) { while (_logQueue.Count > 0) batch.Add(_logQueue.Dequeue()); }
        if (batch.Count > 0)
        {
            foreach (var line in batch) AppendLog(line);
            ScrollLogToEnd();
        }

        if (!_engine.IsRunning && !StartBtn.IsEnabled)
        {
            StartBtn.IsEnabled = true;
            StopBtn.IsEnabled = false;
            StatusDot.Fill = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Gray);
        }
    }

    private void AppendLog(string line)
    {
        if (LogBox.Text == "就绪。粘贴直播间链接后点击 [开始捕获]。") LogBox.Text = "";
        LogBox.Text += $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}{Environment.NewLine}";
    }

    private void ScrollLogToEnd()
    {
        try
        {
            var sv = FindDescendant<ScrollViewer>(LogBox);
            sv?.ChangeView(null, sv.ScrollableHeight, null, false);
        }
        catch { }
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match) return match;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            var result = FindDescendant<T>(child);
            if (result is not null) return result;
        }
        return null;
    }

    private void RefreshRoomDropDown()
    {
        var keep = RoomBox.Text;
        RoomBox.ItemsSource = null;
        RoomBox.ItemsSource = _cfg.RoomHistory.ToList();
        RoomBox.Text = keep;
    }

    private string _lastRoomCfgLoaded = "";
    private void TryApplyRoomCfg(string roomText, bool force)
    {
        var norm = ConfigService.NormRoom(roomText);
        if (string.IsNullOrEmpty(norm)) return;
        if (!force && norm == _lastRoomCfgLoaded) return;
        var name = _cfgSvc.ApplyRoomSnapshot(_cfg, roomText);
        if (!string.IsNullOrEmpty(name))
        {
            _lastRoomCfgLoaded = norm;
            ShowToast("已套用该直播间的感谢语配置", $"当前话术已换成「{name}」上次使用的配置");
            AppendLog($"[配置] 已自动套用「{name}」的专属感谢语配置");
            RefreshTplRows();
        }
    }

    private void ShowToast(string title, string msg)
    {
        try
        {
            var toast = new ToastWindow(title, msg);
            toast.Activate();
        }
        catch { }
    }

    // ---------- 模板行 ----------
    private void RefreshTplRows()
    {
        TplHost.Children.Clear();
        _tplInputs.Clear();
        _tplFixed.Clear();
        for (int i = 0; i < _cfg.Tpls.Count; i++)
        {
            var tpl = _cfg.Tpls[i];
            var parts = tpl.Split("{}");
            var row = new Grid { ColumnSpacing = 6, Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            for (int p = 0; p < parts.Length; p++)
            {
                if (p > 0)
                {
                    var input = new TextBox { PlaceholderText = "填写", MinWidth = 80, FontSize = 13 };
                    Grid.SetColumn(input, row.ColumnDefinitions.Count);
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.Children.Add(input);
                    _tplInputs.Add(input);
                }
                if (!string.IsNullOrEmpty(parts[p]))
                {
                    var fixedText = new TextBlock { Text = parts[p], FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                                                    TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 240 };
                    Grid.SetColumn(fixedText, row.ColumnDefinitions.Count);
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.Children.Add(fixedText);
                    _tplFixed.Add(fixedText);
                }
            }
            var sendBtn = new Button { Content = $"发送 {i + 1}", FontSize = 12 };
            int idx = i;
            sendBtn.Click += (_, _) => SendTemplate(idx);
            Grid.SetColumn(sendBtn, row.ColumnDefinitions.Count);
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(sendBtn);
            TplHost.Children.Add(row);
        }
    }

    private void SendTemplate(int idx)
    {
        if (!_engine.IsRunning) { AppendLog("[模板] 请先开始捕获, 再发送模板"); return; }
        if (idx < 0 || idx >= _cfg.Tpls.Count) return;
        var parts = _cfg.Tpls[idx].Split("{}");
        int fi = 0;
        var sb = new System.Text.StringBuilder();
        for (int p = 0; p < parts.Length; p++)
        {
            sb.Append(parts[p]);
            if (p > 0 && fi < _tplInputs.Count)
            {
                var v = _tplInputs[fi++].Text.Trim();
                if (!string.IsNullOrEmpty(v)) sb.Append(v);
            }
        }
        var msg = sb.ToString().Trim();
        msg = System.Text.RegularExpressions.Regex.Replace(msg, @"\s*\{昵称\}\s*", string.IsNullOrEmpty(_lastNick) ? "朋友" : _lastNick);
        msg = msg.Replace("{时间}", DateTime.Now.ToString("HH:mm")).Replace("{房间}", RoomBox.Text);
        if (string.IsNullOrEmpty(msg)) return;
        _engine.EnqueueTemplate(msg);
        AppendLog($"[模板] 已请求发送: {msg}");
    }

    // 用于模板 {昵称}
    private string _lastNick = "";

    private void OpenConfigWindow()
    {
        var win = new ConfigWindow(_cfg, _cfgSvc);
        win.ConfigSaved += (cfg) =>
        {
            _cfg = cfg;
            _cfgSvc.SaveRoomSnapshot(_cfg, RoomBox.Text);
            RefreshTplRows();
            AppendLog("[配置] 配置已保存");
        };
        win.Activate();
    }

    private void OpenHistoryWindow()
    {
        var win = new HistoryWindow(_cfg, _cfgSvc);
        win.PickRoom += (url) =>
        {
            RoomBox.Text = url;
            TryApplyRoomCfg(url, true);
        };
        win.Activate();
    }
}
