using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using DouyinLiveAssistant.Models;

namespace DouyinLiveAssistant.Services;

/// <summary>
/// 采集引擎：一个专用浏览器 + CDP，每秒读弹幕 DOM 增量，解析事件，自动感谢。
/// 后台 Task 运行，通过事件把日志/状态/计数推给 UI；UI 通过 EnqueueTemplate 请求发送模板。
/// </summary>
public sealed class CaptureEngine : IDisposable
{
    private readonly ConfigService _cfgSvc;
    private CdpClient? _cdp;
    private Process? _browser;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    private const string FallbackGiftTpl = "感谢{昵称}送的{礼物}~";

    // 自动感谢开关
    public bool AutoWelcome { get; set; }
    public bool AutoLike { get; set; }
    public bool AutoGift { get; set; }
    public bool AutoFollow { get; set; }

    // 会话状态
    private AppConfig _cfg = new();
    private string _room = "";
    private string _outPath = "";
    private int _mins;
    private int _total, _sentTotal;
    private string _lastNick = "";
    private string _anchorName = "", _anchorRoom = "";
    private DateTime _anchorDeadline = DateTime.MinValue;
    private readonly Dictionary<string, DateTime> _eventSeen = new();
    private readonly Dictionary<string, DateTime> _capHist = new();
    private readonly List<DateTime> _sendTimes = new();
    private readonly List<DateTime> _welcomeTimes = new();
    private DateTime _lastGroupTs = DateTime.MinValue;
    private readonly Queue<string> _sendQueue = new();
    private readonly object _queueLock = new();
    private Dictionary<string, string> _nickAlias = new();

    public bool IsRunning { get; private set; }

    // ---- UI 回调 ----
    public event Action<string>? Log;          // 日志行（含时间戳，UI 直接显示）
    public event Action<string>? Status;       // 状态文字
    public event Action<int, int>? Counts;     // total, sent
    public event Action<string, string>? Anchor; // room, anchorName

    public CaptureEngine(ConfigService cfgSvc) { _cfgSvc = cfgSvc; }

    private void Emit(string line)
    {
        Log?.Invoke(line);
        try { File.AppendAllText(_outPath, line + Environment.NewLine); } catch { }
    }
    private static string Ts() => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

    public void Start(string room, string outPath, int mins, AppConfig cfg,
                      bool autoWelcome, bool autoLike, bool autoGift, bool autoFollow)
    {
        if (IsRunning) return;
        _room = room.Trim();
        if (System.Text.RegularExpressions.Regex.IsMatch(_room, @"^\d+$"))
            _room = "https://live.douyin.com/" + _room;
        _outPath = outPath;
        _mins = mins;
        _cfg = cfg;
        AutoWelcome = autoWelcome; AutoLike = autoLike; AutoGift = autoGift; AutoFollow = autoFollow;
        _nickAlias = new Dictionary<string, string>(cfg.NickAlias);
        _total = 0; _sentTotal = 0; _lastNick = "";
        _anchorName = ""; _anchorRoom = ""; _anchorDeadline = DateTime.MinValue;
        _eventSeen.Clear(); _capHist.Clear(); _sendTimes.Clear(); _welcomeTimes.Clear();
        _lastGroupTs = DateTime.MinValue;
        lock (_queueLock) _sendQueue.Clear();

        try { File.WriteAllText(_outPath, ""); } catch { }

        _cts = new CancellationTokenSource();
        IsRunning = true;
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    public void Stop()
    {
        IsRunning = false;
        try { _cts?.Cancel(); } catch { }
    }

    public void EnqueueTemplate(string text)
    {
        lock (_queueLock) _sendQueue.Enqueue(text);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            Status?.Invoke("正在启动浏览器...");
            int port = new Random().Next(20000, 40000);
            _browser = LaunchBrowser(port);
            if (_browser is null) { Status?.Invoke("未找到 Chrome/Edge"); return; }

            _cdp = new CdpClient();
            await _cdp.ConnectAsync(port, ct);
            await _cdp.EnableRuntimeAsync(ct);
            await _cdp.NavigateAsync(_room, ct);
            Status?.Invoke("已进入直播间, 正在加载...");
            await Task.Delay(5000, ct);
            _cdp.MainCtx = null;
            await _cdp.EvaluateAsync("'ok'", ct);
            await _cdp.EvaluateAsync(JsScripts.ResetCaptureJs, ct);

            Emit($"[{Ts()}] 目标: {_room}");
            Emit($"[{Ts()}] 输出: {_outPath}");
            var on = new List<string>();
            if (AutoWelcome) on.Add("欢迎");
            if (AutoLike) on.Add("点赞");
            if (AutoGift) on.Add("送礼");
            if (AutoFollow) on.Add("关注/粉丝团/推荐/会员");
            Emit($"[{Ts()}] 自动感谢已开启: {string.Join("/", on)}");

            // 首屏读主播昵称
            await TryReadAnchorAsync(ct, true);
            Status?.Invoke("正在监听...");

            var started = DateTime.Now;
            int visCnt = 0, anchorCnt = 0;
            bool bgWarned = false;
            int dupMin = _cfg.DupMinutes < 0 ? 0 : _cfg.DupMinutes;
            int eventTtl = dupMin <= 0 ? 5 * 60 * 1000 : dupMin * 60 * 1000;
            var pollJs = JsScripts.BuildPollJs(eventTtl);

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // 主播昵称后台重试（5 分钟内每 15 轮）
                    if (!string.IsNullOrEmpty(_anchorName) && _anchorName != "")
                    {
                        // 已有则无需重试
                    }
                    else
                    {
                        anchorCnt++;
                        if (anchorCnt >= 15 && DateTime.Now < _anchorDeadline)
                        {
                            anchorCnt = 0;
                            await TryReadAnchorAsync(ct, false);
                        }
                    }

                    // 结束检测
                    var body = await _cdp.EvaluateAsync(JsScripts.BodyTextJs, ct);
                    if (!string.IsNullOrEmpty(body) && System.Text.RegularExpressions.Regex.IsMatch(body, "直播已?结束|该内容暂时无法|找不到"))
                    {
                        Status?.Invoke("直播间已结束或不存在");
                        Emit($"[{Ts()}] [提示] 直播间已结束或不存在");
                        break;
                    }

                    // 拉弹幕
                    var raw = await _cdp.EvaluateAsync(pollJs, ct);
                    if (!string.IsNullOrEmpty(raw) && raw.TrimStart().StartsWith("["))
                    {
                        var lines = JsonSerializer.Deserialize<List<string>>(raw);
                        if (lines is not null)
                        {
                            foreach (var line in lines)
                            {
                                if (ct.IsCancellationRequested) break;
                                ProcessLine(line, dupMin);
                            }
                        }
                    }

                    // 排空模板发送队列
                    while (true)
                    {
                        string? tpl;
                        lock (_queueLock)
                        {
                            if (_sendQueue.Count == 0) break;
                            tpl = _sendQueue.Dequeue();
                        }
                        if (tpl is null) continue;
                        bool allow = _cfg.LimitWelcomeOnly || CanSend();
                        if (!allow) { Emit($"[{Ts()}] [限流跳过] 模板: {tpl}"); continue; }
                        var r = await SendMessageAsync(tpl, ct);
                        if (r == "OK") { _sentTotal++; Emit($"[{Ts()}] [模板] → {tpl}"); }
                        else Emit($"[{Ts()}] [模板 未发出: {r}] → {tpl}");
                    }

                    Counts?.Invoke(_total, _sentTotal);

                    // 后台保活
                    visCnt++;
                    if (visCnt >= 10)
                    {
                        visCnt = 0;
                        var vis = await _cdp.EvaluateAsync(JsScripts.VisibilityJs, ct);
                        if (vis == "hidden")
                        {
                            bool ok = false;
                            try { await _cdp.BringToFrontAsync(ct); ok = true; } catch { }
                            if (!bgWarned)
                            {
                                Emit($"[{Ts()}] [后台保活] " + (ok ? "检测到页面在后台, 已自动拉回前台" : "页面在后台, 自动恢复失败 - 请手动点开浏览器窗口"));
                                bgWarned = true;
                            }
                        }
                        else bgWarned = false;
                    }

                    // 时长限制
                    if (_mins > 0 && (DateTime.Now - started).TotalMinutes >= _mins) break;

                    await Task.Delay(1000, ct);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) break;
                    if (_cdp?.IsDead == true)
                    {
                        Status?.Invoke("连接断开, 正在自动重连...");
                        bool ok = _cdp is not null && await _cdp.ReconnectAsync(ct);
                        if (ok)
                        {
                            await _cdp!.EnableRuntimeAsync(ct);
                            await _cdp.NavigateAsync(_room, ct);
                            await Task.Delay(4000, ct);
                            Status?.Invoke("已自动重连, 继续监听...");
                            Emit($"[{Ts()}] [重连] 调试连接已恢复, 继续采集");
                        }
                        else
                        {
                            Status?.Invoke("连接已断开: " + Trunc(ex.Message) + " (请停止后重新开始)");
                            await Task.Delay(2000, ct);
                        }
                    }
                    else
                    {
                        Status?.Invoke("读取异常: " + Trunc(ex.Message));
                        await Task.Delay(1000, ct);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Status?.Invoke("出错: " + Trunc(ex.Message));
        }
        finally
        {
            Status?.Invoke("已停止");
            try { _cdp?.Dispose(); } catch { }
            KillBrowserChildren();
            try { if (!_browser?.HasExited ?? false) _browser!.Kill(true); } catch { }
            IsRunning = false;
            Counts?.Invoke(_total, _sentTotal);
        }
    }

    private static string Trunc(string s, int n = 60) => s.Length <= n ? s : s[..n];

    // ---------- 主播昵称 ----------
    private async Task TryReadAnchorAsync(CancellationToken ct, bool first)
    {
        string? name = null;
        if (first)
        {
            for (int i = 0; i < 3; i++)
            {
                try { name = await _cdp!.EvaluateAsync(JsScripts.AnchorJs, ct); } catch { name = null; }
                if (!string.IsNullOrWhiteSpace(name)) break;
                if (i < 2) await Task.Delay(1500, ct);
            }
        }
        else
        {
            try { name = await _cdp!.EvaluateAsync(JsScripts.AnchorJs, ct); } catch { name = null; }
        }

        if (!string.IsNullOrWhiteSpace(name))
        {
            _anchorName = name.Trim();
            _anchorRoom = _room;
            _anchorDeadline = DateTime.MinValue;
            Anchor?.Invoke(_anchorRoom, _anchorName);
            Emit($"[{Ts()}] [主播] {_anchorName}");
        }
        else if (first)
        {
            _anchorDeadline = DateTime.Now.AddMinutes(5);
            string title = "";
            try { title = await _cdp!.EvaluateAsync(JsScripts.TitleJs, ct) ?? ""; } catch { }
            Emit($"[{Ts()}] [主播] 首屏未读到昵称, 稍后自动重试 (页面标题: {title})");
        }
    }

    // ---------- 弹幕行处理 ----------
    private void ProcessLine(string rawLine, int dupMin)
    {
        foreach (var seg0 in EventParser.SplitChatLine(rawLine))
        {
            var seg = EventParser.StripCompliance(seg0);
            if (string.IsNullOrWhiteSpace(seg)) continue;

            // PS 侧整批重放兜底（页面重渲染后 JS 端 hist 丢失时）
            // 单条进来时不做整批判定，只记录
            var hkey = "h|" + seg;
            _capHist[hkey] = DateTime.Now;

            _total++;
            Emit($"[{Ts()}] {seg}");
            HandleAutoReply(seg);
        }
        if (_capHist.Count > 3000)
        {
            var cutoff = DateTime.Now.AddMinutes(-30);
            foreach (var k in _capHist.Where(k => k.Value < cutoff).Select(k => k.Key).ToList()) _capHist.Remove(k);
        }
    }

    // ---------- 自动感谢决策 ----------
    private void HandleAutoReply(string text)
    {
        var ev = EventParser.Parse(text);
        if (string.IsNullOrEmpty(ev.Kind))
        {
            // 未识别播报报警
            if (EventParser.LooksLikeEvent(text)) Emit($"[{Ts()}] [未识别] {text}");
            // 聊天行记最近昵称（供模板 {昵称}）
            var m = System.Text.RegularExpressions.Regex.Match(text, @"^(.{1,24}?)\s*[：:]");
            if (m.Success) _lastNick = m.Groups[1].Value.Replace(" ", "");
            return;
        }

        if (ev.Count < 0) ev.Count = 0;
        var nickRaw = ev.Nick.Replace(" ", "");
        var display = GetDisplayNick(nickRaw);
        var nickTag = display == nickRaw ? display : $"{display}({nickRaw})";

        bool enabled = ev.Kind switch
        {
            "welcome" => AutoWelcome,
            "like" => AutoLike,
            "gift" => AutoGift,
            "follow" or "fansclub" or "share" or "member" => AutoFollow,
            _ => false
        };
        if (!enabled) return;

        var nick = string.IsNullOrEmpty(display) ? "朋友" : display;

        // 事件级去重
        int dedupSec = ev.Kind is "welcome" or "like"
            ? Math.Max(0, _cfg.DupMinutes) * 60
            : _cfg.EventDedupSeconds;
        var eKey = $"{ev.Kind}|{nickRaw}|{ev.Gift}|{ev.Anchor}";
        var now = DateTime.Now;
        if (_eventSeen.TryGetValue(eKey, out var lastSeen) && dedupSec > 0)
        {
            var passed = (int)(now - lastSeen).TotalSeconds;
            if (passed < dedupSec)
            {
                string tag = "";
                if (!string.IsNullOrEmpty(ev.Gift)) tag = " · " + ev.Gift + (ev.Count > 1 ? $" x{ev.Count}" : "");
                if (!string.IsNullOrEmpty(ev.Anchor)) tag += " @" + ev.Anchor;
                Emit($"[{Ts()}] [重复跳过] {KindName(ev.Kind)} ← {nickTag}{tag} ({dedupSec}秒内已处理过, 距上次 {passed}秒)");
                return;
            }
        }
        _eventSeen[eKey] = now;
        if (_eventSeen.Count > 400)
        {
            foreach (var kv in _eventSeen.Where(k => (now - k.Value).TotalSeconds > Math.Max(dedupSec, 300)).Select(k => k.Key).ToList()) _eventSeen.Remove(kv);
        }

        // 入场合并
        if (_cfg.LimitWelcomeOnly && ev.Kind == "welcome")
        {
            int fsec = _cfg.FloodSeconds <= 0 ? 10 : _cfg.FloodSeconds;
            int fmax = _cfg.FloodMax <= 0 ? 4 : _cfg.FloodMax;
            _welcomeTimes.RemoveAll(t => (now - t).TotalSeconds > fsec);
            _welcomeTimes.Add(now);
            if (_welcomeTimes.Count > fmax)
            {
                if ((now - _lastGroupTs).TotalSeconds >= fsec)
                {
                    if (CanSend())
                    {
                        var msg = _cfg.FloodMsg.Replace("{时间}", now.ToString("HH:mm"));
                        _ = Task.Run(async () =>
                        {
                            var r = await SendMessageAsync(msg, CancellationToken.None);
                            if (r == "OK") { _sentTotal++; Emit($"[{Ts()}] [自动-入场群发] → {msg}"); }
                            else Emit($"[{Ts()}] [自动-入场群发 未发出: {r}] → {msg}");
                        });
                    }
                    else Emit($"[{Ts()}] [限流跳过] 入场群发");
                    _lastGroupTs = now;
                }
                else Emit($"[{Ts()}] [入场合并] {fsec}秒内入场已超{fmax}人, 跳过逐个感谢 ← {nickTag}");
                return;
            }
        }

        // 话术选择
        var picked = PickReply(ev.Kind, nick, ev.Gift, ev.Count, ev.Anchor, out bool fallback);
        if (picked is null)
        {
            var miss = new List<string>();
            if (string.IsNullOrEmpty(ev.Anchor)) miss.Add("收礼主播");
            if (ev.Count <= 0) miss.Add("礼物数量");
            string why = miss.Count > 0 ? "话术都要" + string.Join("和", miss) + ", 本次播报没读到, 未发送" : "该类事件的感谢语为空, 未发送";
            Emit($"[{Ts()}] [无话术] {KindName(ev.Kind)} ← {nickTag} ({why})");
            return;
        }

        // 限流
        if (!(_cfg.LimitWelcomeOnly && ev.Kind != "welcome"))
        {
            if (!CanSend()) { Emit($"[{Ts()}] [限流跳过] {KindName(ev.Kind)} ← {nickTag}"); return; }
        }

        var msg2 = picked!;
        var kindLabel = fallback ? KindName(ev.Kind) + " 保底" : KindName(ev.Kind);
        // 异步发送，不阻塞采集
        _ = Task.Run(async () =>
        {
            var r = await SendMessageAsync(msg2, CancellationToken.None);
            if (r == "OK") { _sentTotal++; Emit($"[{Ts()}] [自动-{kindLabel}] → {msg2}"); }
            else Emit($"[{Ts()}] [自动-{kindLabel} 未发出: {r}] → {msg2}");
        });
    }

    private bool CanSend()
    {
        if (_cfg.LimitMax <= 0 || _cfg.LimitSeconds <= 0) return true;
        var now = DateTime.Now;
        _sendTimes.RemoveAll(t => (now - t).TotalSeconds > _cfg.LimitSeconds);
        if (_sendTimes.Count >= _cfg.LimitMax) return false;
        _sendTimes.Add(now);
        return true;
    }

    private string GetDisplayNick(string n)
    {
        if (string.IsNullOrEmpty(n)) return n;
        if (_nickAlias.TryGetValue(n, out var v) && !string.IsNullOrWhiteSpace(v)) return v;
        return n;
    }

    private static string KindName(string kind) => kind switch
    {
        "fansclub" => "粉丝团",
        "share" => "推荐",
        "member" => "会员",
        _ => kind
    };

    /// <summary>挑话术。返回 null 表示无可用话术。fallback=true 表示用了内置保底。</summary>
    private string? PickReply(string kind, string nick, string giftName, int count, string anchor, out bool fallback)
    {
        fallback = false;
        var list = new List<string>(_cfg.GetReplies(kind).Where(s => !string.IsNullOrWhiteSpace(s)));
        if (kind == "fansclub" && list.Count == 0) list = new() { "感谢{昵称}加入粉丝团" };
        if (kind == "share" && list.Count == 0) list = new() { "感谢{昵称}的推荐" };
        if (kind == "member" && list.Count == 0) list = new() { "感谢{昵称}开通月度会员" };
        if (list.Count == 0 && kind != "gift") return null;
        if (list.Count == 0) { fallback = true; list = new() { FallbackGiftTpl }; }

        // 过滤缺信息的话术
        if (string.IsNullOrEmpty(anchor))
            list = list.Where(s => !System.Text.RegularExpressions.Regex.IsMatch(s, @"\{(?:主播|主播名|收礼主播)\}")).ToList();
        if (count <= 0)
            list = list.Where(s => !System.Text.RegularExpressions.Regex.IsMatch(s, @"\{(?:数量|个数)\}")).ToList();

        if (list.Count == 0)
        {
            if (kind == "gift") { fallback = true; list = new() { FallbackGiftTpl }; }
            else return null;
        }

        var tpl = list[new Random().Next(list.Count)];
        tpl = System.Text.RegularExpressions.Regex.Replace(tpl, @"\s*\{昵称\}\s*", nick);
        tpl = System.Text.RegularExpressions.Regex.Replace(tpl, @"\s*\{(?:礼物|礼品)\}\s*", string.IsNullOrEmpty(giftName) ? "礼物" : giftName);
        if (count > 0) tpl = System.Text.RegularExpressions.Regex.Replace(tpl, @"\s*\{(?:数量|个数)\}\s*", count.ToString());
        if (!string.IsNullOrEmpty(anchor)) tpl = System.Text.RegularExpressions.Regex.Replace(tpl, @"\s*\{(?:主播|主播名|收礼主播)\}\s*", anchor);
        return tpl.Trim();
    }

    // ---------- 发送 ----------
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private async Task<string> SendMessageAsync(string text, CancellationToken ct)
    {
        await _sendGate.WaitAsync(ct);
        try
        {
            if (_cdp is null || _cdp.IsDead) return "NO_RESP";
            var focus = await _cdp.EvaluateAsync(JsScripts.FocusJs, ct);
            if (string.IsNullOrEmpty(focus)) return "NO_RESP";
            if (focus != "FOCUSED") return focus;

            await _cdp.CallAsync("Input.insertText", new JsonObject { ["text"] = text }, ct);
            await Task.Delay(250, ct);
            await _cdp.CallAsync("Input.dispatchKeyEvent", new JsonObject
            {
                ["type"] = "rawKeyDown", ["key"] = "Enter", ["code"] = "Enter",
                ["windowsVirtualKeyCode"] = 13, ["nativeVirtualKeyCode"] = 13,
                ["text"] = "\r", ["unmodifiedText"] = "\r"
            }, ct);
            await _cdp.CallAsync("Input.dispatchKeyEvent", new JsonObject
            {
                ["type"] = "keyUp", ["key"] = "Enter", ["code"] = "Enter",
                ["windowsVirtualKeyCode"] = 13, ["nativeVirtualKeyCode"] = 13
            }, ct);
            await Task.Delay(350, ct);
            var left = await _cdp.EvaluateAsync(JsScripts.ReadJs, ct);
            return string.IsNullOrEmpty(left) ? "OK" : "BLOCKED";
        }
        catch (OperationCanceledException) { return "NO_RESP"; }
        catch (Exception ex) { return "ERR:" + Trunc(ex.Message, 40); }
        finally { _sendGate.Release(); }
    }

    // ---------- 浏览器 ----------
    private Process? LaunchBrowser(int port)
    {
        string[] candidates =
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "Application", "chrome.exe"),
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
        };
        var exe = candidates.FirstOrDefault(File.Exists);
        if (exe is null) return null;

        KillBrowserChildren();
        var profile = Path.Combine(Path.GetTempPath(), "dy_chat_gui_ps");
        var args = $"--remote-debugging-port={port} --disable-blink-features=AutomationControlled " +
                   "--no-first-run --window-size=1380,900 --window-position=60,60 " +
                   "--disable-background-timer-throttling --disable-backgrounding-occluded-windows " +
                   "--disable-renderer-backgrounding --disable-features=IntensiveWakeUpThrottling " +
                   $"--user-data-dir=\"{profile}\" about:blank";
        return Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false });
    }

    private static void KillBrowserChildren()
    {
        // 用 taskkill 按命令行关键字清理上次残留的专用浏览器，避免引入 System.Management 依赖
        try
        {
            var psi = new ProcessStartInfo("taskkill", "/F /T /FI \"COMMANDLINE eq *dy_chat_gui_ps*\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
        }
        catch { }
    }

    public void Dispose()
    {
        Stop();
        try { _cdp?.Dispose(); } catch { }
        try { _sendGate.Dispose(); } catch { }
        try { _cts?.Dispose(); } catch { }
    }
}
