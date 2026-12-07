using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Notifications;

namespace DouyinAssistant
{
    /// <summary>历史列表轻量展示项（本地构造，绑定用）。</summary>
    public sealed class HistoryItem
    {
        public string DisplayName { get; set; }
        public string Url { get; set; }
        public string Last { get; set; }
    }

    /// <summary>
    /// 主页面：单窗口内页面切换（控制台/配置/历史/日志/说明），除原生 toast 外无弹窗。
    /// 与 Agent（FullTrust 后台）通过 AppService 通信（Windows.Data.Json）。
    /// </summary>
    public sealed partial class MainPage : Page
    {
        private JsonObject _cfg;          // 完整配置（Agent 的 auto_reply_config.json）
        private JsonObject _state;        // 界面状态
        private ObservableCollection<HistoryItem> _history = new ObservableCollection<HistoryItem>();
        private bool _running;
        // Toast 相关：当前主播名/头像路径；捕获中开关变化检测
        private string _anchorName = "", _avatarPath = "";
        private string _startNote = "";   // 开始捕获通知里附带的配置来源说明（替代独立通知）
        private bool? _prevAw, _prevAl, _prevAg, _prevAf;
        // 日志：虚拟化列表 + 批量刷新（避免大 TextBox 整框重排导致卡顿/卡死）
        private readonly System.Collections.ObjectModel.ObservableCollection<string> _logItems =
            new System.Collections.ObjectModel.ObservableCollection<string>();
        private List<string> _logPending = new List<string>();
        private Windows.UI.Xaml.DispatcherTimer _logFlush;
        private ScrollViewer _logScroll;
        private bool _followLog = true;   // 用户滚到底部附近时自动跟随最新行
        private const int LogMaxItems = 1200;

        public MainPage()
        {
            InitializeComponent();
            HookImeEnter(CfgWelcome, CfgLike, CfgGift, CfgFollow, CfgFansClub, CfgShare, CfgMember, CfgAlias);
            HistoryList.ItemsSource = _history;
            LogList.ItemsSource = _logItems;
            LogList.Loaded += (_, __) =>
            {
                _logScroll = FindScroll(LogList);
                if (_logScroll != null)
                    _logScroll.ViewChanged += (s, e) =>
                    {
                        if (_logScroll.ScrollableHeight <= 0) _followLog = true;
                        else _followLog = _logScroll.VerticalOffset >= _logScroll.ScrollableHeight - 60;
                    };
            };
            _logFlush = new Windows.UI.Xaml.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _logFlush.Tick += (_, __) => FlushLog();
            _logFlush.Start();
            // 说明页版本号
            try
            {
                var v = Windows.ApplicationModel.Package.Current.Id.Version;
                VersionText.Text = "版本号 " + v.Major + "." + v.Minor + "." + v.Build;
            }
            catch { }
            // 开关变化即时生效（运行中也无需重启捕获）
            ChkWelcome.Checked += (_, __) => PushSwitches();
            ChkWelcome.Unchecked += (_, __) => PushSwitches();
            ChkLike.Checked += (_, __) => PushSwitches();
            ChkLike.Unchecked += (_, __) => PushSwitches();
            ChkGift.Checked += (_, __) => PushSwitches();
            ChkGift.Unchecked += (_, __) => PushSwitches();
            ChkFollow.Checked += (_, __) => PushSwitches();
            ChkFollow.Unchecked += (_, __) => PushSwitches();
            Loaded += async (_, __) =>
            {
                await WaitForAgentAsync();
                var resp = await App.Current.SendToAgentAsync(Mk("getConfig"));
                if (resp != null) LoadCfgFromAgent(resp);
                var pong = await App.Current.SendToAgentAsync(Mk("ping"));
                if (pong != null)
                {
                    _running = GetBool(pong, "running", false);
                    StateText.Text = GetStr(pong, "status", "就绪");
                    CountText.Text = "捕获 " + GetNum(pong, "total", 0) + " · 已发 " + GetNum(pong, "sent", 0);
                    SetRunningUI(_running, false);
                }
                else
                {
                    StateText.Text = "后台未就绪，稍后自动重试";
                }
            };
            App.Current.AgentConnected += () => _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, async () =>
            {
                StateText.Text = "已连接后台";
                // 后台进程可能崩溃重启过（引擎丢失），重连时同步真实运行状态
                await SyncStateFromAgentAsync("后台重连");
            });
            App.Current.AgentEvent += obj => _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () => OnAgentEvent(obj));

            // 捕获中心跳：每 60 秒向后台核对运行状态，兜住"后台崩溃/引擎静默退出但 UI 不知情"的情况
            _hbTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
            _hbTimer.Tick += async (_, __) => await HeartbeatAsync();
            _hbTimer.Start();

            // 窗口恢复可见（从挂起/最小化恢复是 AppService 闪断的主要诱因）→ 立即复核后台真实状态
            Window.Current.VisibilityChanged += async (_, e) =>
            {
                if (e.Visible && _running)
                    await SyncStateFromAgentAsync("恢复可见");
            };
        }

        private DispatcherTimer? _hbTimer;
        private bool _hbBusy;
        private int _stopConfirmCount;   // 防抖：捕获中 ping 到"停止"需连续确认 2 次才校正（避开连接闪断窗口）
        private DateTime _stopConfirmLast = DateTime.MinValue;

        /// <summary>向后台 ping 并按真实状态校正 UI（running/状态文字/计数）。src 用于日志区分来源。</summary>
        private async Task SyncStateFromAgentAsync(string src, bool debounce = true)
        {
            try
            {
                var pong = await App.Current.SendToAgentAsync(Mk("ping"));
                if (pong == null)
                {
                    if (_running) AppendLog("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] [" + src + "] 后台无响应");
                    return;
                }
                bool runNow = GetBool(pong, "running", false);
                StateText.Text = GetStr(pong, "status", StateText.Text);
                CountText.Text = "捕获 " + GetNum(pong, "total", 0) + " · 已发 " + GetNum(pong, "sent", 0);
                if (runNow != _running)
                {
                    // 防抖：界面"捕获中"但后台报"停止"时，可能处于 AppService 闪断窗口
                    //（引擎仍在跑但连到了暂无引擎的实例）。连续 2 次（间隔 ≥5 秒）才真正校正；
                    // 界面"未捕获"但后台在跑的场景立即校正（多显示不会造成误停止）。
                    if (_running && !runNow && debounce)
                    {
                        _stopConfirmCount++;
                        if (_stopConfirmCount < 2 || (DateTime.Now - _stopConfirmLast).TotalSeconds < 5)
                        {
                            _stopConfirmLast = DateTime.Now;
                            AppendLog("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] [" + src + "] 后台短暂上报未运行, " +
                                      (_stopConfirmCount < 2 ? "5 秒后复核" : "复核中...") + " (若为连接闪断将自动恢复)");
                            RecheckAfterDelay(src);
                            return;
                        }
                    }
                    _stopConfirmCount = 0;
                    AppendLog("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] [" + src + "] 运行状态校正: " +
                              (_running ? "界面显示捕获中 → 实际已停止" : "实际已在捕获中"));
                    SetRunningUI(runNow, false);
                    if (!runNow && _tplTimer != null && _tplTimer.IsEnabled)
                        AppendLog("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] [提示] 捕获已停止, 定时发送将自动跳过");
                }
                else _stopConfirmCount = 0;
            }
            catch { }
        }

        /// <summary>延迟 5 秒后复核后台状态（防抖第二次确认，不套防抖）。</summary>
        private async void RecheckAfterDelay(string src)
        {
            await Task.Delay(5200);
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, async () =>
                await SyncStateFromAgentAsync(src + "·复核", false));
        }

        private async Task HeartbeatAsync()
        {
            if (_hbBusy) return;
            _hbBusy = true;
            try { await SyncStateFromAgentAsync("心跳"); }
            finally { _hbBusy = false; }
        }

        // ---------- JSON 辅助 ----------
        private static JsonObject Mk(string op)
        {
            var o = new JsonObject();
            o.SetNamedValue("op", JsonValue.CreateStringValue(op));
            return o;
        }
        private static string GetStr(JsonObject o, string k, string def)
        {
            if (o == null) return def;
            IJsonValue v;
            if (!o.TryGetValue(k, out v)) return def;
            return v.ValueType == JsonValueType.String ? v.GetString() : def;
        }
        private static double GetNum(JsonObject o, string k, double def)
        {
            if (o == null) return def;
            IJsonValue v;
            if (!o.TryGetValue(k, out v)) return def;
            return v.ValueType == JsonValueType.Number ? v.GetNumber() : def;
        }
        private static bool GetBool(JsonObject o, string k, bool def)
        {
            if (o == null) return def;
            IJsonValue v;
            if (!o.TryGetValue(k, out v)) return def;
            return v.ValueType == JsonValueType.Boolean ? v.GetBoolean() : def;
        }
        /// <summary>归一化换行：把 \r\n、\r 以及输入法可能插入的非标准换行字符（U+2028 行分隔 / U+2029 段落分隔 / U+000B / U+000C / U+0085）统一转为 \n。</summary>
        private static string NormalizeBreaks(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            var sb = new System.Text.StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\r')
                {
                    if (i + 1 < s.Length && s[i + 1] == '\n') i++; // \r\n 算一个换行
                    sb.Append('\n');
                }
                else if (c == '\u2028' || c == '\u2029' || c == '\u000B' || c == '\u000C' || c == '\u0085')
                    sb.Append('\n');
                else
                    sb.Append(c);
            }
            return sb.ToString();
        }

        private static JsonArray LinesToArray(string text)
        {
            var arr = new JsonArray();
            if (string.IsNullOrWhiteSpace(text)) return arr;
            var list = (System.Collections.Generic.IList<IJsonValue>)arr;
            foreach (var line in NormalizeBreaks(text).Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
                list.Add(JsonValue.CreateStringValue(line.Trim()));
            return arr;
        }
        private static string ArrayToLines(JsonObject o, string key)
        {
            try
            {
                var arr = o.GetNamedArray(key, new JsonArray());
                var sb = new System.Text.StringBuilder();
                foreach (var v in arr) sb.AppendLine(v.GetString());
                return sb.ToString().TrimEnd();
            }
            catch { return ""; }
        }

        private async Task WaitForAgentAsync()
        {
            for (int i = 0; i < 25; i++)
            {
                if (App.Current.AgentReady) return;
                await Task.Delay(400);
            }
        }

        // ---------- 页面切换（NavigationView 原生动线） ----------
        private void Nav_SelectionChanged(object sender, Windows.UI.Xaml.Controls.NavigationViewSelectionChangedEventArgs args)
        {
            AboutItem.IsSelected = false;   // 说明在 PaneFooter，不走 Nav 选中
            var item = args.SelectedItem as Windows.UI.Xaml.Controls.NavigationViewItem;
            if (item != null && item.Tag is string tag) ShowView(tag);
        }

        private void AboutItem_Tapped(object sender, Windows.UI.Xaml.Input.TappedRoutedEventArgs e)
        {
            foreach (var mi in Nav.MenuItems)
                if (mi is Windows.UI.Xaml.Controls.NavigationViewItem nvi) nvi.IsSelected = false;
            AboutItem.IsSelected = true;
            ShowView("about");
        }

        // ---------- 隐藏开发者选项：连续点击说明页 App 图标 5 次 ----------
        private int _logoClicks;
        private DateTime _lastLogoTap = DateTime.MinValue;

        private static bool GetDryRun()
        {
            try
            {
                var v = Windows.Storage.ApplicationData.Current.LocalSettings.Values["dryRun"];
                return v is bool b && b;
            }
            catch { return false; }
        }
        private static void StoreDryRun(bool on)
        {
            try { Windows.Storage.ApplicationData.Current.LocalSettings.Values["dryRun"] = on; } catch { }
        }

        private async void AboutLogo_Tapped(object sender, Windows.UI.Xaml.Input.TappedRoutedEventArgs e)
        {
            var now = DateTime.Now;
            // 两次点击间隔超过 2 秒视为重新计数
            if ((now - _lastLogoTap).TotalSeconds > 2) _logoClicks = 0;
            _lastLogoTap = now;
            _logoClicks++;
            if (_logoClicks < 5) return;
            _logoClicks = 0;
            await ShowDevOptionsAsync();
        }

        /// <summary>开发者选项弹窗：预演模式开关（默认关闭）。</summary>
        private async System.Threading.Tasks.Task ShowDevOptionsAsync()
        {
            var toggle = new ToggleSwitch
            {
                Header = "预演模式",
                OnContent = "开启",
                OffContent = "关闭",
                IsOn = GetDryRun()
            };
            var tip = new TextBlock
            {
                Text = "开启后：某类感谢语未勾选时，命中事件仍会在日志打印本次选中的句子，" +
                       "但不发送弹幕、不写入导出 txt，便于测试而不打扰主播。默认关闭。",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                Opacity = 0.75,
                Margin = new Thickness(0, 12, 0, 0)
            };
            var panel = new StackPanel();
            panel.Children.Add(toggle);
            panel.Children.Add(tip);

            var dlg = new ContentDialog
            {
                Title = "开发者选项",
                Content = panel,
                PrimaryButtonText = "保存",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

            bool on = toggle.IsOn;
            StoreDryRun(on);
            // 捕获中即时生效
            if (_running)
            {
                var cmd = Mk("setDryRun");
                cmd.SetNamedValue("dry", JsonValue.CreateBooleanValue(on));
                await App.Current.SendToAgentAsync(cmd);
            }
            AppendLog($"[{DateTime.Now:HH:mm:ss}] [设置] 预演模式已{(on ? "开启" : "关闭")}");
        }

        private string _currentView = "console";
        private string _lastSavedCfg = "";   // 上次保存（或加载）时的配置串，用于离开页面时脏检查

        private void ShowView(string tag)
        {
            // 离开话术配置页 → 自动保存（内容有变化才保存，保存后弹通知）
            if (_currentView == "config" && tag != "config") _ = AutoSaveCfgOnLeaveAsync();
            _currentView = tag;
            ViewConsole.Visibility = tag == "console" ? Visibility.Visible : Visibility.Collapsed;
            ViewConfig.Visibility = tag == "config" ? Visibility.Visible : Visibility.Collapsed;
            ViewHistory.Visibility = tag == "history" ? Visibility.Visible : Visibility.Collapsed;
            ViewAbout.Visibility = tag == "about" ? Visibility.Visible : Visibility.Collapsed;
            if (tag == "console") Nav.Header = "控制台";
            else if (tag == "config") Nav.Header = "话术配置";
            else if (tag == "history") Nav.Header = "历史记录";
            else Nav.Header = "说明";
            if (tag == "history") _ = RefreshHistoryFromAgentAsync();
        }

        /// <summary>离开话术配置页时自动保存：内容有变化才保存；保存成功弹系统通知（捕获中由后台热更新立即生效）。</summary>
        /// <summary>诊断：记录各话术输入框的界面行数（对比后台收到的条数，定位换行合并发生在哪一侧）。</summary>
        private void LogLineCounts()
        {
            int Ln(string s) { int n = 0; foreach (var x in NormalizeBreaks(s ?? "").Split('\n')) if (x.Trim().Length > 0) n++; return n; }
            // 报告文本中出现的换行类字符码点（确认输入法插入的是哪种）
            string Specials(string s)
            {
                var set = new System.Collections.Generic.List<int>();
                foreach (var c in (s ?? ""))
                {
                    if (c == '\r' || c == '\u2028' || c == '\u2029' || c == '\u000B' || c == '\u000C' || c == '\u0085')
                    { int v = c; if (!set.Contains(v)) set.Add(v); }
                }
                return set.Count > 0 ? " 换行符:" + string.Join(",", set) : "";
            }
            Toast($"界面行数: 欢迎{Ln(CfgWelcome.Text)} 点赞{Ln(CfgLike.Text)} 送礼{Ln(CfgGift.Text)} 关注{Ln(CfgFollow.Text)}{Specials(CfgWelcome.Text)}");
        }

        private async System.Threading.Tasks.Task AutoSaveCfgOnLeaveAsync()
        {
            try
            {
                ReadCfgUI();
                LogLineCounts();
                BuildTplRows();   // 模板改动同步到控制台模板行
                var json = _cfg.Stringify();
                if (json == _lastSavedCfg) return;   // 无变化，不打扰
                var cmd = Mk("saveConfig");
                cmd.SetNamedValue("cfg", JsonValue.CreateStringValue(json));
                var room = RoomBox.Text != null ? RoomBox.Text.Trim() : "";
                cmd.SetNamedValue("room", JsonValue.CreateStringValue(room));
                var resp = await App.Current.SendToAgentAsync(cmd);
                if (resp != null && GetBool(resp, "ok", false))
                {
                    _lastSavedCfg = json;
                    ShowToast("配置保存成功", new[] { RoomDisp + " 配置保存成功" + (_running ? "（已即时生效）" : "") }, false);
                }
                else
                {
                    Toast("配置保存失败（后台未连接）");
                }
            }
            catch { }
        }

        /// <summary>切到历史页：先从后台拉最新配置（主播备注/时间在捕获中会被后台更新），再渲染列表。</summary>
        private async System.Threading.Tasks.Task RefreshHistoryFromAgentAsync()
        {
            var resp = await App.Current.SendToAgentAsync(Mk("getConfig"));
            if (resp != null)
            {
                var cfgJson = GetStr(resp, "cfg", "");
                if (!string.IsNullOrEmpty(cfgJson))
                {
                    try { _cfg = JsonObject.Parse(cfgJson); } catch { }
                }
            }
            RefreshHistory();
        }

        // ---------- Agent 事件 ----------
        private void OnAgentEvent(JsonObject obj)
        {
            var op = GetStr(obj, "op", "");
            switch (op)
            {
                case "log":
                    AppendLog(GetStr(obj, "line", ""));
                    break;
                case "status":
                    StateText.Text = GetStr(obj, "text", "");
                    break;
                case "counts":
                    CountText.Text = "捕获 " + (int)GetNum(obj, "total", 0) + " · 已发 " + (int)GetNum(obj, "sent", 0);
                    break;
                case "anchor":
                    _anchorName = GetStr(obj, "name", "");
                    _avatarPath = GetStr(obj, "avatar", "");
                    AnchorText.Text = "主播：" + (string.IsNullOrEmpty(_anchorName) ? "—" : _anchorName);
                    break;
                case "running":
                {
                    bool runNow = GetBool(obj, "running", false);
                    bool changed = runNow != _running;   // 状态真实变化才通知，防重复推送
                    SetRunningUI(runNow, false);
                    if (changed)
                    {
                        if (runNow) ShowStartToast(); else ShowStopToast();
                    }
                    break;
                }
                case "hello":
                    DataDirText.Text = GetStr(obj, "dataDir", "");
                    break;
            }
        }

        private void AppendLog(string line)
        {
            _logPending.Add(line);
            // 积压过多时立即刷一次，避免 UI 更新滞后太久
            if (_logPending.Count >= 30) FlushLog();
        }

        private void FlushLog()
        {
            if (_logPending.Count == 0) return;
            var batch = _logPending;
            _logPending = new List<string>();
            foreach (var l in batch)
            {
                _logItems.Add(l);
            }
            // 攒批裁剪：超过上限 300 行才一次性删掉多余部分（KeepLastItemInView 保证删头不跳视口）
            if (_logItems.Count > LogMaxItems + 300)
            {
                int remove = _logItems.Count - LogMaxItems;
                for (int i = 0; i < remove; i++) _logItems.RemoveAt(0);
            }
            // 钉底：不用 ScrollIntoView（会触发容器重生成导致整块日志闪白），改为布局完成后无动画 ChangeView
            if (_followLog && _logScroll != null)
            {
                _ = LogList.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Low, () =>
                {
                    try
                    {
                        if (_followLog && _logScroll.ScrollableHeight > 0)
                            _logScroll.ChangeView(null, _logScroll.ScrollableHeight, null, true);
                    }
                    catch { }
                });
            }
        }

        private static ScrollViewer FindScroll(DependencyObject root)
        {
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                var c = VisualTreeHelper.GetChild(root, i);
                if (c is ScrollViewer) return (ScrollViewer)c;
                var inner = FindScroll(c);
                if (inner != null) return inner;
            }
            return null;
        }

        // ---------- 卡片收起/展开（连接直播间 / 自动感谢） ----------
        private void ConnHeader_Tapped(object sender, Windows.UI.Xaml.Input.TappedRoutedEventArgs e)
            => ToggleCard(ConnBody, ConnChevron, "connCollapsed");
        private void AwHeader_Tapped(object sender, Windows.UI.Xaml.Input.TappedRoutedEventArgs e)
            => ToggleCard(AwBody, AwChevron, "awCollapsed");

        private void ToggleCard(StackPanel body, FontIcon chevron, string stateKey)
        {
            bool show = body.Visibility == Visibility.Collapsed;
            body.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            chevron.Glyph = show ? "\uE70E" : "\uE70D";   // 展开=上箭头, 收起=下箭头
            if (_state != null)
            {
                _state.SetNamedValue(stateKey, JsonValue.CreateBooleanValue(!show));
                var cmd = Mk("saveState");
                cmd.SetNamedValue("state", JsonValue.CreateStringValue(_state.Stringify()));
                _ = App.Current.SendToAgentAsync(cmd);
            }
        }

        private void ApplyCardCollapsed(string stateKey, StackPanel body, FontIcon chevron)
        {
            if (_state == null) return;
            if (GetBool(_state, stateKey, false))
            {
                body.Visibility = Visibility.Collapsed;
                chevron.Glyph = "\uE70D";
            }
        }

        // ---------- 拖拽分隔条：调节 左配置 / 右日志 比例 ----------
        private void Splitter_Delta(object sender, Windows.UI.Xaml.Input.ManipulationDeltaRoutedEventArgs e)
        {
            var cols = ViewConsole.ColumnDefinitions;
            double w = cols[0].ActualWidth + e.Delta.Translation.X;
            double max = ViewConsole.ActualWidth - 10 - 340;   // 保留日志最小 340
            w = Math.Max(320, Math.Min(w, max));
            cols[0].Width = new GridLength(w, GridUnitType.Pixel);
        }

        private void Splitter_Enter(object sender, Windows.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            try { Window.Current.CoreWindow.PointerCursor = new Windows.UI.Core.CoreCursor(Windows.UI.Core.CoreCursorType.SizeWestEast, 1); } catch { }
        }

        private void Splitter_Leave(object sender, Windows.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            try { Window.Current.CoreWindow.PointerCursor = new Windows.UI.Core.CoreCursor(Windows.UI.Core.CoreCursorType.Arrow, 1); } catch { }
        }

        // ---------- 左侧配置面板整体收起/展开（向左收起, 日志占满） ----------
        private double _leftWidth = 430;

        private void TogglePane_Click(object sender, RoutedEventArgs e)
        {
            bool collapse = LeftPanel.Visibility == Visibility.Visible;
            var cols = ViewConsole.ColumnDefinitions;
            if (collapse)
            {
                if (cols[0].ActualWidth > 10) _leftWidth = cols[0].ActualWidth;
                ApplyPaneCollapsed(true);
                _autoCollapsed = false;
            }
            else
            {
                _autoCollapsed = false;
                ExpandPane();
            }
            if (_state != null)
            {
                _state.SetNamedValue("paneCollapsed", JsonValue.CreateBooleanValue(collapse));
                var cmd = Mk("saveState");
                cmd.SetNamedValue("state", JsonValue.CreateStringValue(_state.Stringify()));
                _ = App.Current.SendToAgentAsync(cmd);
            }
        }

        private void ApplyPaneCollapsed(bool collapsed)
        {
            if (!collapsed) return;
            LeftPanel.Visibility = Visibility.Collapsed;
            SplitterHost.Visibility = Visibility.Collapsed;
            ViewConsole.ColumnDefinitions[0].MinWidth = 0;
            ViewConsole.ColumnDefinitions[0].Width = new GridLength(0);
            PaneToggleIcon.Glyph = "\uE76C";
        }

        private void ExpandPane()
        {
            var cols = ViewConsole.ColumnDefinitions;
            LeftPanel.Visibility = Visibility.Visible;
            SplitterHost.Visibility = Visibility.Visible;
            cols[0].MinWidth = 320;
            cols[0].Width = new GridLength(_leftWidth, GridUnitType.Pixel);
            PaneToggleIcon.Glyph = "\uE76B";
        }

        // ---------- 窗口自适应：窄窗口防止内容被裁剪 ----------
        private bool _autoCollapsed;   // 因窗口过窄而自动收起（区别于用户手动收起）
        private double _lastSize;
        private Windows.UI.Xaml.DispatcherTimer _resizeDebounce;

        private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // 拖动窗口时连续触发：防抖 250ms，稳定后才切换布局，避免导航栏闪烁展开
            _lastSize = e.NewSize.Width;
            if (_resizeDebounce == null)
            {
                _resizeDebounce = new Windows.UI.Xaml.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
                _resizeDebounce.Tick += (_, __) => { _resizeDebounce.Stop(); ApplyAdaptiveLayout(); };
            }
            _resizeDebounce.Stop();
            _resizeDebounce.Start();
        }

        private void ApplyAdaptiveLayout()
        {
            double w = _lastSize;
            // 窄窗口：导航栏改为浮层模式，展开时不挤压内容区（切换时保持 pane 开合状态，避免闪开）
            try
            {
                bool wantMinimal = w < 850;
                bool isMinimal = Nav.PaneDisplayMode == NavigationViewPaneDisplayMode.LeftMinimal;
                if (wantMinimal != isMinimal)
                {
                    bool paneOpen = Nav.IsPaneOpen;
                    Nav.PaneDisplayMode = wantMinimal
                        ? NavigationViewPaneDisplayMode.LeftMinimal
                        : NavigationViewPaneDisplayMode.Left;
                    Nav.IsPaneOpen = paneOpen;
                }
            }
            catch { }

            // 控制台左右两列最小宽度合计约 670，可用宽度不足时自动收起左面板让日志占满
            bool enough = w >= 720;
            if (!enough && !_autoCollapsed && LeftPanel.Visibility == Visibility.Visible)
            {
                if (ViewConsole.ColumnDefinitions[0].ActualWidth > 10)
                    _leftWidth = ViewConsole.ColumnDefinitions[0].ActualWidth;
                _autoCollapsed = true;
                ApplyPaneCollapsed(true);
            }
            else if (enough && _autoCollapsed)
            {
                _autoCollapsed = false;
                ExpandPane();
            }
        }

        // ---------- 日志操作 ----------
        private void ClearLog_Click(object sender, RoutedEventArgs e)
        {
            _logPending.Clear();
            _logItems.Clear();
            _followLog = true;
        }

        private async void CopyLog_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(string.Join("\n", _logItems));
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                Toast("日志已复制");
            }
            catch { Toast("复制失败"); }
        }

        private void SetRunningUI(bool running, bool showToast)
        {
            _running = running;
            StartBtn.IsEnabled = !running;
            StopBtn.IsEnabled = running;
        }

        // ---------- 控制台 ----------
        private async void StartBtn_Click(object sender, RoutedEventArgs e)
        {
            var room = RoomBox.Text != null ? RoomBox.Text.Trim() : "";
            if (string.IsNullOrEmpty(room)) { AppendLog("[" + DateTime.Now.ToString("HH:mm:ss") + "] 请先输入直播间链接或房间号"); return; }
            int mins;
            int.TryParse(MinBox.Text != null ? MinBox.Text.Trim() : "", out mins);

            var cmd = Mk("start");
            cmd.SetNamedValue("room", JsonValue.CreateStringValue(room));
            cmd.SetNamedValue("mins", JsonValue.CreateNumberValue(mins));
            cmd.SetNamedValue("out", JsonValue.CreateStringValue(OutBox.Text != null ? OutBox.Text.Trim() : ""));
            cmd.SetNamedValue("aw", JsonValue.CreateBooleanValue(ChkWelcome.IsChecked == true));
            cmd.SetNamedValue("al", JsonValue.CreateBooleanValue(ChkLike.IsChecked == true));
            cmd.SetNamedValue("ag", JsonValue.CreateBooleanValue(ChkGift.IsChecked == true));
            cmd.SetNamedValue("af", JsonValue.CreateBooleanValue(ChkFollow.IsChecked == true));
            cmd.SetNamedValue("dry", JsonValue.CreateBooleanValue(GetDryRun()));
            cmd.SetNamedValue("cfg", JsonValue.CreateStringValue(_cfg != null ? _cfg.Stringify() : "{}"));

            var resp = await App.Current.SendToAgentAsync(cmd);
            if (resp == null) { AppendLog("[" + DateTime.Now.ToString("HH:mm:ss") + "] 后台未连接，请稍候重试"); return; }
            if (!GetBool(resp, "ok", false))
            {
                AppendLog("[" + DateTime.Now.ToString("HH:mm:ss") + "] 启动失败: " + GetStr(resp, "err", "未知原因"));
                return;
            }
            SaveState();
            StateText.Text = "正在启动浏览器...";
            // 新一轮捕获：重置主播/头像/开关基线（开始通知由后台 running 推送触发）
            _anchorName = ""; _avatarPath = "";
            _prevAw = ChkWelcome.IsChecked == true;
            _prevAl = ChkLike.IsChecked == true;
            _prevAg = ChkGift.IsChecked == true;
            _prevAf = ChkFollow.IsChecked == true;
            // 后台已按房间套用专属配置或重置默认：刷新话术配置界面
            var effCfg = GetStr(resp, "cfg", "");
            if (!string.IsNullOrEmpty(effCfg))
            {
                try { _cfg = JsonObject.Parse(effCfg); FillCfgUI(); } catch { }
            }
            // 配置来源说明并入"开始捕获"通知（不再单独弹通知）
            _startNote = "";
            var snapName = GetStr(resp, "snap", "");
            if (GetBool(resp, "isDefault", false))
                _startNote = "新直播间，已使用默认话术";
            else if (!string.IsNullOrEmpty(snapName))
                _startNote = "已套用「" + snapName + "」的专属配置";
            _logPending.Clear();
            _logItems.Clear();
            _followLog = true;
            RoomHint.Text = "目标: " + room + (resp.ContainsKey("out") ? "  ·  输出: " + GetStr(resp, "out", "") : "");
        }

        private async void StopBtn_Click(object sender, RoutedEventArgs e)
        {
            await App.Current.SendToAgentAsync(Mk("stop"));
            SetRunningUI(false, false);
            // 停止通知由后台 Ended 推送统一触发，这里不重复弹
        }

        // 把当前四个开关状态推给后台（setSwitches, 运行中即时生效）
        private async void PushSwitches()
        {
            if (App.Current.AgentReady == false && !_running) return;   // 未连接且未运行时无需推
            bool aw = ChkWelcome.IsChecked == true;
            bool al = ChkLike.IsChecked == true;
            bool ag = ChkGift.IsChecked == true;
            bool af = ChkFollow.IsChecked == true;
            // 捕获中开关变化 → 仅记录日志，不弹系统通知（避免打扰）
            if (_running && _prevAw != null)
            {
                string ts = DateTime.Now.ToString("HH:mm:ss");
                if (_prevAw != aw) AppendLog("[" + ts + "] [开关] 欢迎 → " + (aw ? "开启" : "关闭"));
                if (_prevAl != al) AppendLog("[" + ts + "] [开关] 点赞 → " + (al ? "开启" : "关闭"));
                if (_prevAg != ag) AppendLog("[" + ts + "] [开关] 送礼 → " + (ag ? "开启" : "关闭"));
                if (_prevAf != af) AppendLog("[" + ts + "] [开关] 推荐 → " + (af ? "开启" : "关闭"));
            }
            _prevAw = aw; _prevAl = al; _prevAg = ag; _prevAf = af;
            var cmd = Mk("setSwitches");
            cmd.SetNamedValue("aw", JsonValue.CreateBooleanValue(aw));
            cmd.SetNamedValue("al", JsonValue.CreateBooleanValue(al));
            cmd.SetNamedValue("ag", JsonValue.CreateBooleanValue(ag));
            cmd.SetNamedValue("af", JsonValue.CreateBooleanValue(af));
            await App.Current.SendToAgentAsync(cmd);
        }

        // ---------- 控制台模板行（与 1.4.5 一致：{} 拆空缺 + 发送N + 模板1定时） ----------
        private readonly List<List<TextBox>> _tplFields = new List<List<TextBox>>();
        private readonly List<string> _tplTemplates = new List<string>();
        private DispatcherTimer? _tplTimer;
        private int _tplTimerMins = 10;
        private DateTime _tplNextAt = DateTime.MinValue;
        private readonly Random _rnd = new Random();

        private void BuildTplRows()
        {
            if (_cfg == null) _cfg = new JsonObject();

            // 保留当前已填写的空缺值（重建后不丢输入）
            var curVals = new List<string>();
            foreach (var fields in _tplFields)
            {
                var sb2 = new System.Text.StringBuilder();
                for (int f = 0; f < fields.Count; f++)
                {
                    if (f > 0) sb2.Append('\t');
                    sb2.Append(fields[f].Text ?? "");
                }
                curVals.Add(sb2.ToString());
            }

            TplHost.Children.Clear();
            _tplFields.Clear();
            _tplTemplates.Clear();

            // 模板以配置页的 模板1/模板2（tpl1/tpl2）为唯一数据源，旧 tpls 数组仅作兜底
            List<string> tpls = new List<string>();
            var t1 = GetStr(_cfg, "tpl1", "");
            var t2 = GetStr(_cfg, "tpl2", "");
            if (!string.IsNullOrWhiteSpace(t1)) tpls.Add(t1);
            if (!string.IsNullOrWhiteSpace(t2)) tpls.Add(t2);
            if (tpls.Count == 0)
            {
                try
                {
                    foreach (var v in _cfg.GetNamedArray("tpls", new JsonArray()))
                    {
                        string s = ""; try { s = v.GetString(); } catch { }
                        if (!string.IsNullOrWhiteSpace(s)) tpls.Add(s);
                    }
                }
                catch { }
            }
            if (tpls.Count == 0) tpls.Add("感谢{}的{}");

            // 读取保存过的空缺填写值
            List<string> saved = new List<string>();
            try
            {
                if (_state != null && _state.ContainsKey("tplValues"))
                    foreach (var v in _state.GetNamedArray("tplValues", new JsonArray()))
                    { string s = ""; try { s = v.GetString(); } catch { } saved.Add(s); }
            }
            catch { }

            for (int i = 0; i < tpls.Count; i++)
            {
                var fields = BuildTplRow(i, tpls[i]);
                _tplFields.Add(fields);
                _tplTemplates.Add(tpls[i]);
                // 还原填写值：优先当前界面输入，其次上次保存的值
                string rowVal = i < curVals.Count ? curVals[i] : null;
                if (string.IsNullOrWhiteSpace(rowVal) && i < saved.Count) rowVal = saved[i];
                if (!string.IsNullOrEmpty(rowVal))
                {
                    var parts = rowVal.Split('\t');
                    for (int f = 0; f < fields.Count && f < parts.Length; f++) fields[f].Text = parts[f];
                }
            }

            // 定时发送独立成行（发送模板1, 随机浮动）
            TplHost.Children.Add(BuildTimerRow());
        }

        private List<TextBox> BuildTplRow(int idx, string tpl)
        {
            var grid = new Grid { VerticalAlignment = VerticalAlignment.Center };
            var fields = new List<TextBox>();
            int col = 0;

            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
            var lbl = new TextBlock { Text = "模板" + (idx + 1) + ":", VerticalAlignment = VerticalAlignment.Center, FontSize = 13, Margin = new Thickness(0, 0, 4, 0) };
            Grid.SetColumn(lbl, col++); grid.Children.Add(lbl);

            var segs = tpl.Split(new[] { "{}" }, StringSplitOptions.None);
            // 固定文字与输入框平分行宽：文字自动换行、输入框最小宽度, 保证整行不被截断
            for (int i = 0; i < segs.Length; i++)
            {
                if (i > 0)
                {
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 52 });
                    var tb = new TextBox { Height = 30, FontSize = 12.5, Margin = new Thickness(3, 0, 3, 0), MinWidth = 0 };
                    ToolTipService.SetToolTip(tb, "空缺" + i + ": 发送时填入");
                    Grid.SetColumn(tb, col++); grid.Children.Add(tb);
                    fields.Add(tb);
                }
                if (!string.IsNullOrWhiteSpace(segs[i]))
                {
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 40 });
                    var tx = new TextBlock { Text = segs[i], VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(3, 0, 3, 0), TextWrapping = TextWrapping.Wrap, TextAlignment = Windows.UI.Xaml.TextAlignment.Center, Opacity = 0.85 };
                    ToolTipService.SetToolTip(tx, segs[i]);
                    Grid.SetColumn(tx, col++); grid.Children.Add(tx);
                }
            }

            // 发送按钮
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
            var btn = new Button { Content = "发送" + (idx + 1), FontSize = 12, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(4, 0, 0, 0) };
            int rowIdx = idx;
            btn.Click += (_, __) => SendTplFilled(rowIdx);
            Grid.SetColumn(btn, col++); grid.Children.Add(btn);

            TplHost.Children.Add(grid);
            return fields;
        }

        // 定时发送行：定时发送模板1 + 分钟数（随机浮动 ±10%, 最少 ±60 秒）
        private TextBox? _tplMinBox;
        private bool _tplTimerEnabled;   // 勾选状态记忆：模板行重建(切页返回/套厅快照)时恢复勾选, 计时器本身不重建

        private Grid BuildTimerRow()
        {
            var grid = new Grid { Margin = new Thickness(0, 2, 0, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var chk = new CheckBox { Content = "定时发送模板1", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, MinWidth = 0, Padding = new Thickness(4, 0, 4, 0) };
            ToolTipService.SetToolTip(chk, "勾选后每隔指定分钟数自动发送一次模板1, 每次时间前后随机浮动(需先开始捕获)");
            Grid.SetColumn(chk, 0); grid.Children.Add(chk);

            var lblEvery = new TextBlock { Text = "每", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 2, 0) };
            Grid.SetColumn(lblEvery, 1); grid.Children.Add(lblEvery);

            var minBox = new TextBox { Width = 44, Height = 28, FontSize = 12, Text = _tplTimerMins.ToString(), Margin = new Thickness(0, 0, 2, 0) };
            Grid.SetColumn(minBox, 2); grid.Children.Add(minBox);
            _tplMinBox = minBox;

            var lblMin = new TextBlock { Text = "分钟", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0), Opacity = 0.85 };
            Grid.SetColumn(lblMin, 3); grid.Children.Add(lblMin);

            // 恢复记忆的勾选状态：必须在挂接事件前设置, 避免触发 Checked 重复启动计时器(会重设下次发送时间)
            if (_tplTimerEnabled && _tplTimer is { IsEnabled: true }) chk.IsChecked = true;

            chk.Checked += (_, __) => StartTplTimer(minBox.Text, chk);
            chk.Unchecked += (_, __) => StopTplTimer();

            return grid;
        }

        private string FillTplText(int idx)
        {
            var tpl = _tplTemplates[idx];
            var fields = _tplFields[idx];
            var segs = tpl.Split(new[] { "{}" }, StringSplitOptions.None);
            var sb = new System.Text.StringBuilder(segs[0]);
            for (int i = 1; i < segs.Length; i++)
            {
                sb.Append(i <= fields.Count ? (fields[i - 1].Text ?? "").Trim() : "");
                sb.Append(segs[i]);
            }
            return sb.ToString().Trim();
        }

        private async void SendTplFilled(int idx)
        {
            var text = FillTplText(idx);
            if (string.IsNullOrEmpty(text)) { Toast("模板内容为空"); return; }
            var cmd = Mk("send");
            cmd.SetNamedValue("text", JsonValue.CreateStringValue(text));
            var resp = await App.Current.SendToAgentAsync(cmd);
            var ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            var err = resp != null ? GetStr(resp, "err", "") : "后台未连接";
            if (string.IsNullOrEmpty(err)) AppendLog("[" + ts + "] [模板] 已请求发送: " + text);
            else AppendLog("[" + ts + "] [模板 发送失败: " + err + "] → " + text);
        }

        // ---------- 模板1 定时发送（前台计时, 随机浮动 ±10%, 最少 ±60 秒） ----------
        private void StartTplTimer(string minsText, CheckBox chk)
        {
            int mv;
            if (!int.TryParse((minsText ?? "").Trim(), out mv) || mv < 1 || mv > 1440)
            {
                chk.IsChecked = false;
                Toast("定时分钟数请填 1~1440 之间的整数");
                return;
            }
            _tplTimerMins = mv;
            _tplTimerEnabled = true;
            _tplNextAt = DateTime.Now.AddSeconds(NextTplDelaySeconds(mv));
            AppendLog("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] [定时] 已开启模板1定时发送: 基准每 " + mv + " 分钟, 首次 " + _tplNextAt.ToString("HH:mm:ss"));
            if (_tplTimer == null)
            {
                _tplTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _tplTimer.Tick += TplTimer_Tick;
            }
            _tplTimer.Start();
        }

        private void StopTplTimer()
        {
            _tplTimer?.Stop();
            _tplTimerEnabled = false;
            AppendLog("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] [定时] 已关闭模板1定时发送");
        }

        private int NextTplDelaySeconds(int mins)
        {
            int baseSec = mins * 60;
            int span = Math.Max(60, baseSec / 10);   // 浮动幅度: 间隔的 10%, 最少 60 秒
            return baseSec + _rnd.Next(-span, span + 1);
        }

        private async void TplTimer_Tick(object sender, object e)
        {
            if (DateTime.Now < _tplNextAt) return;
            // 发完立刻抽下一次的浮动并重设间隔
            _tplNextAt = DateTime.Now.AddSeconds(NextTplDelaySeconds(_tplTimerMins));
            if (!_running)
            {
                AppendLog("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] [定时] 捕获未运行, 本次跳过(先点[开始捕获])");
                return;
            }
            var text = FillTplText(0);
            if (string.IsNullOrEmpty(text)) return;
            var cmd = Mk("send");
            cmd.SetNamedValue("text", JsonValue.CreateStringValue(text));
            var resp = await App.Current.SendToAgentAsync(cmd);
            var ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            var err = resp != null ? GetStr(resp, "err", "") : "后台未连接";
            if (string.IsNullOrEmpty(err))
            {
                AppendLog("[" + ts + "] [定时] 已请求发送模板1, 下次 " + _tplNextAt.ToString("HH:mm:ss"));
            }
            else
            {
                // 捕获实际已停止（推送丢失等导致 _running 未同步）：打失败日志并自愈复位
                AppendLog("[" + ts + "] [定时 发送失败: " + err + "] 已自动停止定时发送, 请重新开始捕获后再开启");
                SetRunningUI(false, false);
                StopTplTimer();
                StateText.Text = "已停止";
            }
        }

        // ---------- 配置 ----------
        private void LoadCfgFromAgent(JsonObject resp)
        {
            try
            {
                var cfgJson = GetStr(resp, "cfg", "");
                _cfg = string.IsNullOrEmpty(cfgJson) ? new JsonObject() : JsonObject.Parse(cfgJson);
                var stJson = GetStr(resp, "state", "");
                _state = string.IsNullOrEmpty(stJson) ? new JsonObject() : JsonObject.Parse(stJson);
                DataDirText.Text = GetStr(resp, "dataDir", DataDirText.Text);
            }
            catch { _cfg = new JsonObject(); }
            FillCfgUI();
            FillStateUI();
        }

        private void FillCfgUI()
        {
            CfgWelcome.Text = ArrayToLines(_cfg, "welcome");
            CfgLike.Text = ArrayToLines(_cfg, "like");
            CfgGift.Text = ArrayToLines(_cfg, "gift");
            CfgFollow.Text = ArrayToLines(_cfg, "follow");
            CfgFansClub.Text = ArrayToLines(_cfg, "fansclub");
            CfgShare.Text = ArrayToLines(_cfg, "share");
            CfgMember.Text = ArrayToLines(_cfg, "member");
            CfgTpl1.Text = GetStr(_cfg, "tpl1", "");
            CfgTpl2.Text = GetStr(_cfg, "tpl2", "");
            CfgLimitWelcomeOnly.IsOn = GetBool(_cfg, "limitWelcomeOnly", true);
            CfgFloodSeconds.Text = ((int)GetNum(_cfg, "floodSeconds", 10)).ToString();
            CfgFloodMax.Text = ((int)GetNum(_cfg, "floodMax", 4)).ToString();
            CfgFloodMsg.Text = GetStr(_cfg, "floodMsg", "感谢各位新来的老师");
            CfgLimitMax.Text = ((int)GetNum(_cfg, "limitMax", 5)).ToString();
            CfgLimitSeconds.Text = ((int)GetNum(_cfg, "limitSeconds", 10)).ToString();
            CfgDupMinutes.Text = ((int)GetNum(_cfg, "dupMinutes", 5)).ToString();
            CfgEventDedup.Text = ((int)GetNum(_cfg, "eventDedupSeconds", 120)).ToString();
            var sb = new System.Text.StringBuilder();
            try
            {
                var alias = _cfg.GetNamedObject("nickAlias", new JsonObject());
                foreach (var kv in alias)
                    sb.AppendLine(kv.Key + "=" + (kv.Value != null ? kv.Value.GetString() : ""));
            }
            catch { }
            CfgAlias.Text = sb.ToString().TrimEnd();
            _lastSavedCfg = _cfg.Stringify();   // 界面与配置同步后的基线（离开页面脏检查用）
            BuildTplRows();   // 控制台模板行随配置刷新（切换主播/套用厅快照后同步更新）
        }

        private void ReadCfgUI()
        {
            if (_cfg == null) _cfg = new JsonObject();
            void SetLines(string key, string text) => _cfg.SetNamedValue(key, LinesToArray(text));
            SetLines("welcome", CfgWelcome.Text);
            SetLines("like", CfgLike.Text);
            SetLines("gift", CfgGift.Text);
            SetLines("follow", CfgFollow.Text);
            SetLines("fansclub", CfgFansClub.Text);
            SetLines("share", CfgShare.Text);
            SetLines("member", CfgMember.Text);
            _cfg.SetNamedValue("tpl1", JsonValue.CreateStringValue(CfgTpl1.Text != null ? CfgTpl1.Text.Trim() : ""));
            _cfg.SetNamedValue("tpl2", JsonValue.CreateStringValue(CfgTpl2.Text != null ? CfgTpl2.Text.Trim() : ""));
            // 同步旧 tpls 数组 = [模板1, 模板2]（历史字段，保持一致避免残留脏数据）
            var tplArr = new JsonArray();
            var tl = (System.Collections.Generic.IList<IJsonValue>)tplArr;
            if (!string.IsNullOrWhiteSpace(CfgTpl1.Text)) tl.Add(JsonValue.CreateStringValue(CfgTpl1.Text.Trim()));
            if (!string.IsNullOrWhiteSpace(CfgTpl2.Text)) tl.Add(JsonValue.CreateStringValue(CfgTpl2.Text.Trim()));
            _cfg.SetNamedValue("tpls", tplArr);
            _cfg.SetNamedValue("limitWelcomeOnly", JsonValue.CreateBooleanValue(CfgLimitWelcomeOnly.IsOn));
            _cfg.SetNamedValue("floodSeconds", JsonValue.CreateNumberValue(ParseInt(CfgFloodSeconds.Text, 10)));
            _cfg.SetNamedValue("floodMax", JsonValue.CreateNumberValue(ParseInt(CfgFloodMax.Text, 4)));
            _cfg.SetNamedValue("floodMsg", JsonValue.CreateStringValue(CfgFloodMsg.Text != null ? CfgFloodMsg.Text.Trim() : "感谢各位新来的老师"));
            _cfg.SetNamedValue("limitMax", JsonValue.CreateNumberValue(ParseInt(CfgLimitMax.Text, 5)));
            _cfg.SetNamedValue("limitSeconds", JsonValue.CreateNumberValue(ParseInt(CfgLimitSeconds.Text, 10)));
            _cfg.SetNamedValue("dupMinutes", JsonValue.CreateNumberValue(ParseInt(CfgDupMinutes.Text, 5)));
            _cfg.SetNamedValue("eventDedupSeconds", JsonValue.CreateNumberValue(ParseInt(CfgEventDedup.Text, 120)));
            var alias = new JsonObject();
            foreach (var raw in NormalizeBreaks(CfgAlias.Text ?? "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var i = raw.IndexOf('=');
                if (i > 0 && i < raw.Length - 1)
                    alias.SetNamedValue(raw.Substring(0, i).Trim(), JsonValue.CreateStringValue(raw.Substring(i + 1).Trim()));
            }
            _cfg.SetNamedValue("nickAlias", alias);
        }

        private static int ParseInt(string s, int def)
        {
            int n;
            return int.TryParse(s != null ? s.Trim() : "", out n) ? n : def;
        }

        // ---------- 中文输入法回车换行修复 ----------
        // UWP TextBox 在输入法组合过程中按 Enter 只确认候选词，不会插入换行，
        // 导致多行话术被静默拼接成一行（界面看到的"多行"只是自动折行）。
        // 处理：KeyDown Enter 后延迟 150ms 检查，若换行符数量没有增加，手动在光标处补一个。
        private void HookImeEnter(params TextBox[] boxes)
        {
            foreach (var tb in boxes)
                if (tb != null) tb.KeyDown += MultiLineBox_KeyDown;
        }

        private void MultiLineBox_KeyDown(object sender, Windows.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            var tb = sender as TextBox;
            if (tb == null || !tb.AcceptsReturn) return;
            int before = CountNewlines(tb.Text);
            int caret = tb.SelectionStart;
            var op = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, async () =>
            {
                try
                {
                    await System.Threading.Tasks.Task.Delay(150);
                    if (CountNewlines(tb.Text) > before) return;   // 正常插入了换行，不处理
                    int pos = Math.Min(Math.Max(caret, 0), tb.Text.Length);
                    tb.Text = tb.Text.Insert(pos, "\r\n");
                    tb.SelectionStart = pos + 2;
                }
                catch { }
            });
        }

        private static int CountNewlines(string s)
        {
            int n = 0;
            if (s != null) foreach (var c in s) if (c == '\n') n++;
            return n;
        }

        private async void SaveCfg_Click(object sender, RoutedEventArgs e)
        {
            ReadCfgUI();
            LogLineCounts();
            BuildTplRows();   // 模板改动同步到控制台模板行
            var json = _cfg.Stringify();
            var cmd = Mk("saveConfig");
            cmd.SetNamedValue("cfg", JsonValue.CreateStringValue(json));
            // 关联到当前输入的直播间，作为该厅专属配置（下次捕获自动套用）
            var room = RoomBox.Text != null ? RoomBox.Text.Trim() : "";
            cmd.SetNamedValue("room", JsonValue.CreateStringValue(room));
            var resp = await App.Current.SendToAgentAsync(cmd);
            if (GetBool(resp, "ok", false))
            {
                _lastSavedCfg = json;
                ShowToast("配置保存成功", new[] { RoomDisp + " 配置保存成功" + (_running ? "（已即时生效）" : "") }, false);
            }
            else
                Toast("配置保存失败（后台未连接，请稍候重试）");
        }

        private async void ResetCfg_Click(object sender, RoutedEventArgs e)
        {
            // 从 Agent 要一份默认配置（配置文件缺失时 Agent 会生成默认）
            var resp = await App.Current.SendToAgentAsync(Mk("resetConfig"));
            if (resp != null)
            {
                var cfgJson = GetStr(resp, "cfg", "");
                if (!string.IsNullOrEmpty(cfgJson))
                {
                    try { _cfg = JsonObject.Parse(cfgJson); } catch { }
                }
            }
            else
            {
                _cfg = new JsonObject(); // 兜底：界面清空
            }
            FillCfgUI();
            Toast("已恢复默认话术（点保存生效）");
        }

        private async void OpenDataDir_Click(object sender, RoutedEventArgs e)
        {
            var dir = DataDirText.Text;
            if (!string.IsNullOrEmpty(dir))
            {
                try { await Windows.System.Launcher.LaunchFolderPathAsync(dir); } catch { }
            }
        }

        private void FillStateUI()
        {
            if (_state == null) return;
            var room = GetStr(_state, "room", "");
            if (!string.IsNullOrEmpty(room)) RoomBox.Text = room;
            var outPath = GetStr(_state, "out", "");
            if (!string.IsNullOrEmpty(outPath)) OutBox.Text = outPath;
            // 开关：仅当状态文件确实存过该键才应用，避免历史 false 覆盖默认勾选
            if (_state.ContainsKey("chkWelcome")) ChkWelcome.IsChecked = GetBool(_state, "chkWelcome", true);
            if (_state.ContainsKey("chkLike")) ChkLike.IsChecked = GetBool(_state, "chkLike", true);
            if (_state.ContainsKey("chkGift")) ChkGift.IsChecked = GetBool(_state, "chkGift", true);
            if (_state.ContainsKey("chkFollow")) ChkFollow.IsChecked = GetBool(_state, "chkFollow", true);
            if (_state.ContainsKey("tplTimerMins"))
            {
                var m = (int)GetNum(_state, "tplTimerMins", 10);
                if (m >= 1 && m <= 1440) _tplTimerMins = m;
            }
            ApplyCardCollapsed("connCollapsed", ConnBody, ConnChevron);
            ApplyCardCollapsed("awCollapsed", AwBody, AwChevron);
            // 窄窗口已自动收起时不再用存档状态展开（避免内容溢出）
            if (!_autoCollapsed) ApplyPaneCollapsed(GetBool(_state, "paneCollapsed", false));
        }

        private void SaveState()
        {
            if (_state == null) _state = new JsonObject();
            _state.SetNamedValue("room", JsonValue.CreateStringValue(RoomBox.Text != null ? RoomBox.Text.Trim() : ""));
            _state.SetNamedValue("out", JsonValue.CreateStringValue(OutBox.Text != null ? OutBox.Text.Trim() : ""));
            _state.SetNamedValue("mins", JsonValue.CreateStringValue(ParseInt(MinBox.Text, 0).ToString()));
            _state.SetNamedValue("chkWelcome", JsonValue.CreateBooleanValue(ChkWelcome.IsChecked == true));
            _state.SetNamedValue("chkLike", JsonValue.CreateBooleanValue(ChkLike.IsChecked == true));
            _state.SetNamedValue("chkGift", JsonValue.CreateBooleanValue(ChkGift.IsChecked == true));
            _state.SetNamedValue("chkFollow", JsonValue.CreateBooleanValue(ChkFollow.IsChecked == true));
            // 模板空缺填写值（每行一格, \t 分隔）与定时分钟数
            var tplVals = new JsonArray();
            var arrList = (System.Collections.Generic.IList<IJsonValue>)tplVals;
            for (int i = 0; i < _tplFields.Count; i++)
            {
                var sb = new System.Text.StringBuilder();
                for (int f = 0; f < _tplFields[i].Count; f++)
                {
                    if (f > 0) sb.Append('\t');
                    sb.Append(_tplFields[i][f].Text ?? "");
                }
                arrList.Add(JsonValue.CreateStringValue(sb.ToString()));
            }
            _state.SetNamedValue("tplValues", tplVals);
            _state.SetNamedValue("tplTimerMins", JsonValue.CreateNumberValue(_tplTimerMins));
            var cmd = Mk("saveState");
            cmd.SetNamedValue("state", JsonValue.CreateStringValue(_state.Stringify()));
            _ = App.Current.SendToAgentAsync(cmd);
        }

        // ---------- 历史 ----------
        private void RefreshHistory()
        {
            _history.Clear();
            try
            {
                var arr = _cfg.GetNamedArray("roomHistory", new JsonArray());
                foreach (var v in arr)
                {
                    var o = v.GetObject();
                    var item = new HistoryItem
                    {
                        Url = GetStr(o, "url", ""),
                        Last = GetStr(o, "last", ""),
                        DisplayName = GetStr(o, "note", "")
                    };
                    if (string.IsNullOrEmpty(item.DisplayName)) item.DisplayName = GetStr(o, "anchor", "");
                    if (string.IsNullOrEmpty(item.DisplayName)) item.DisplayName = item.Url;
                    _history.Add(item);
                }
            }
            catch { }
        }

        private DateTime _lastDeleteAt = DateTime.MinValue;

        private async void DeleteHistory_Click(object sender, RoutedEventArgs e)
        {
            var url = (sender as FrameworkElement)?.Tag as string;
            if (string.IsNullOrEmpty(url)) return;
            _lastDeleteAt = DateTime.Now;   // 防止触发整行 ItemClick 跳转
            var cmd = Mk("deleteRoom");
            cmd.SetNamedValue("room", JsonValue.CreateStringValue(url));
            var resp = await App.Current.SendToAgentAsync(cmd);
            if (resp == null || !GetBool(resp, "ok", false)) { Toast("删除失败，请重试"); return; }
            // 从后台拉最新配置再刷新（本地 _cfg 缓存不含删除结果）
            var cfgResp = await App.Current.SendToAgentAsync(Mk("getConfig"));
            if (cfgResp != null) LoadCfgFromAgent(cfgResp);
            RefreshHistory();
            Toast("已删除该条历史");
        }

        private async void HistoryList_ItemClick(object sender, ItemClickEventArgs e)
        {
            if ((DateTime.Now - _lastDeleteAt).TotalMilliseconds < 400) return;   // 刚点了删除按钮
            var h = e.ClickedItem as HistoryItem;
            if (h == null) return;
            RoomBox.Text = h.Url;
            Nav.SelectedItem = Nav.MenuItems[0];   // 触发 SelectionChanged → ShowView("console")
            var cmd = Mk("applyRoomSnapshot");
            cmd.SetNamedValue("room", JsonValue.CreateStringValue(h.Url));
            var resp = await App.Current.SendToAgentAsync(cmd);
            if (resp != null)
            {
                var cfgJson = GetStr(resp, "cfg", "");
                if (!string.IsNullOrEmpty(cfgJson))
                {
                    try { _cfg = JsonObject.Parse(cfgJson); FillCfgUI(); } catch { }
                }
                var name = GetStr(resp, "name", "");
                if (!string.IsNullOrEmpty(name)) Toast("已套用「" + name + "」的专属配置");
            }
        }

        private async void ClearHistory_Click(object sender, RoutedEventArgs e)
        {
            await App.Current.SendToAgentAsync(Mk("clearHistory"));
            var resp = await App.Current.SendToAgentAsync(Mk("getConfig"));
            if (resp != null) LoadCfgFromAgent(resp);
            RefreshHistory();
            Toast("历史已清空");
        }

        // ---------- Toast（原生通知，无弹窗） ----------
        private string RoomDisp
        {
            get
            {
                if (!string.IsNullOrEmpty(_anchorName)) return _anchorName;
                var r = RoomBox.Text != null ? RoomBox.Text.Trim() : "";
                return string.IsNullOrEmpty(r) ? "直播间" : r;
            }
        }

        private void ShowStartToast()
        {
            // 多行正文（合并开关摘要 + 配置来源），只弹这 1 条开始通知
            int on = 0;
            if (ChkWelcome.IsChecked == true) on++;
            if (ChkLike.IsChecked == true) on++;
            if (ChkGift.IsChecked == true) on++;
            if (ChkFollow.IsChecked == true) on++;
            var lines = new List<string> { "感谢功能已开启 " + on + " 项（欢迎/点赞/送礼/推荐）" };
            if (!string.IsNullOrEmpty(_startNote)) lines.Add(_startNote);
            ShowToast("开始捕获 — " + RoomDisp, lines.ToArray(), false);
        }

        private void ShowStopToast()
        {
            ShowToast("停止捕获 — " + RoomDisp, new[] { "本次捕获已结束" }, true);
        }

        // 3 秒内相同内容去重（防重复推送导致的通知轰炸）
        private string _lastToastSig = "";
        private DateTime _lastToastAt = DateTime.MinValue;

        /// <summary>标题 + 多行正文 + 可选主播头像。ToastGeneric 模板支持任意行数；头像走 ms-appdata。</summary>
        private void ShowToast(string title, string[] lines, bool withAvatar)
        {
            try
            {
                // 去重：3 秒内同标题同内容直接跳过
                string sig = title + "|" + string.Join("\n", lines);
                if (sig == _lastToastSig && (DateTime.Now - _lastToastAt).TotalSeconds < 3) return;
                _lastToastSig = sig;
                _lastToastAt = DateTime.Now;

                // 左侧固定显示应用图标（用户设定：不再使用主播头像）
                string avatarSrc = "ms-appx:///Assets/Square150x150Logo.png";

                // 手工构建 ToastGeneric XML（旧版 ToastText04 模板最多 2 行正文，多余行会被丢弃）
                string esc(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
                var sb = new System.Text.StringBuilder();
                sb.Append("<toast activationType=\"foreground\"><visual><binding template=\"ToastGeneric\">");
                sb.Append("<text>").Append(esc(title)).Append("</text>");
                foreach (var l in lines)
                {
                    if (string.IsNullOrWhiteSpace(l)) continue;
                    sb.Append("<text>").Append(esc(l)).Append("</text>");
                }
                // 头像（appLogoOverride）：圆形裁剪，永远显示（无头像时用应用图标）
                sb.Append("<image placement=\"appLogoOverride\" src=\"").Append(avatarSrc)
                  .Append("\" crop=\"circle\" hint-crop=\"circle\"/>");
                sb.Append("</binding></visual></toast>");

                var xml = new Windows.Data.Xml.Dom.XmlDocument();
                xml.LoadXml(sb.ToString());
                ToastNotificationManager.CreateToastNotifier().Show(new ToastNotification(xml));
            }
            catch { }
        }

        // 操作类反馈（保存/复制/删除/校验提示等）一律只写界面日志，不弹系统通知，避免打扰
        private void Toast(string msg)
        {
            AppendLog("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + msg);
        }
    }
}
