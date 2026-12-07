using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using DouyinLiveAssistant.Models;
using DouyinLiveAssistant.Services;
using Windows.ApplicationModel;
using Windows.ApplicationModel.AppService;
using System.IO;

namespace DouyinLiveAssistant.Agent;

/// <summary>
/// FullTrust 后台进程：
///  - 负责启动浏览器、CDP 采集、自动感谢（复用 1.4.5 已验证的 C# 引擎逻辑）
///  - 通过 AppServiceConnection 连回 UWP 前端，双向转发消息
/// 数据目录沿用旧版 %LOCALAPPDATA%\DouyinLiveAssistant，老配置自动继承。
/// </summary>
internal static class Program
{
    private static AppServiceConnection? _bridge;
    private static ConfigService _cfgSvc = null!;
    private static CaptureEngine? _engine;
    private static AppConfig _cfg = new();
    private static readonly SemaphoreSlim _sendMsg = new(1, 1);

    private static string _curRoom = "";
    private static string _status = "就绪";
    private static int _total, _sent;
    private static bool _dryRun;   // 预演模式（前端隐藏开关，默认关闭）
    private static Mutex? _instMutex;   // 单实例互斥（持有到进程结束）

    private static void WriteCrashLog(string kind, Exception? ex)
    {
        try
        {
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{kind}] 运行中={_engine?.IsRunning.ToString() ?? "null"} 房间={_curRoom}\n" +
                       (ex?.ToString() ?? "(无异常对象)") + "\n\n";
            File.AppendAllText(Path.Combine(_cfgSvc.DataDir, "agent_error.log"), line);
        }
        catch { }
    }

    // ---------- AppService 断连处理 ----------
    // UI 挂起/恢复或系统内存压力会导致 AppService 连接闪断。
    // 引擎在跑时不能立即退出（否则捕获被无声杀死，浏览器残留、无结束日志），
    // 延迟 90 秒：期间 UI 恢复会重新发来请求（心跳/操作）→ 取消退出；
    // 超时仍无重连 → 优雅停止引擎（走 finally 清理浏览器）再退出。
    private static CancellationTokenSource? _closedCts;

    private static void OnServiceClosed()
    {
        if (_engine is not { IsRunning: true })
        {
            Environment.Exit(0);
            return;
        }
        try { File.AppendAllText(Path.Combine(_cfgSvc.DataDir, "agent_error.log"),
            $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [ServiceClosed] 连接断开但捕获运行中, 90 秒内等待前端重连...\n"); } catch { }

        _closedCts?.Cancel();
        _closedCts = new CancellationTokenSource();
        var token = _closedCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(90), token);
            }
            catch (OperationCanceledException) { return; }   // 重连成功，取消退出

            // 超时：优雅停止引擎（自动清理浏览器、写结束记录）再退出
            try { _engine?.Stop(); } catch { }
            await Task.Delay(3000);
            Environment.Exit(0);
        }, CancellationToken.None);
    }

    private static async Task<int> Main(string[] args)
    {
        // 崩溃留痕：任何未处理异常写入 数据目录\agent_error.log，便于排查"运行中静默停止"
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            WriteCrashLog("UnhandledException", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
            WriteCrashLog("UnobservedTaskException", e.Exception);

        // 单实例互斥：连接闪断时系统可能拉起新 Agent，而旧实例正在捕获（延迟退出中）。
        // 新实例等待旧实例退出后再接管，避免"新实例无引擎"导致前端误判捕获已停止。
        // 注意：Mutex 持有到进程结束（不释放），旧实例任何方式死亡都会留下 AbandonedMutex，
        // 新实例 WaitOne 抛 AbandonedMutexException 即视为"旧实例已退出, 可接管"。
        _instMutex = new Mutex(true, "DouyinAssistant_Agent_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool acquired = false;
            while (sw.Elapsed < TimeSpan.FromSeconds(120))
            {
                try { acquired = _instMutex.WaitOne(2000); }
                catch (AbandonedMutexException) { acquired = true; }
                if (acquired) break;
            }
            if (!acquired) return 0;   // 旧实例僵死不退，放弃本次启动
        }

        // Agent.exe 的安装目录（包内 Program Files 映射），数据目录回退用
        var appDir = AppContext.BaseDirectory;
        try
        {
            // MSIX 包内只读，直接用 %LOCALAPPDATA%（与旧版一致，老用户配置自动继承）
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _cfgSvc = new ConfigService(Path.Combine(local, "DouyinLiveAssistant"));
        }
        catch
        {
            _cfgSvc = new ConfigService(appDir);
        }

        _cfg = _cfgSvc.LoadConfig();

        try
        {
            await ConnectToFrontendAsync();
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync("AppService 连接失败: " + ex.Message);
        }

        // 前端若 40 秒内未连接 AppService（连接失败），Agent 保持空转等待也可退出；
        // 这里选择常驻等待——前端退出时 AppService 断开会触发 ServiceClosed 退出。
        await Task.Delay(Timeout.Infinite);
        return 0;
    }

    // ---------- AppService 桥接 ----------

    private static async Task ConnectToFrontendAsync()
    {
        var conn = new AppServiceConnection
        {
            AppServiceName = "DouyinAssistantService",
            PackageFamilyName = Package.Current.Id.FamilyName
        };
        var status = await conn.OpenAsync();
        if (status != AppServiceConnectionStatus.Success)
        {
            await Console.Error.WriteLineAsync("OpenAsync: " + status);
            return;
        }

        _bridge = conn;
        conn.RequestReceived += OnRequestAsync;
        conn.ServiceClosed += (_, _) => OnServiceClosed();

        // 启动即推当前状态
        _ = PushAsync(new JsonObject
        {
            ["op"] = "hello",
            ["dataDir"] = _cfgSvc.DataDir,
            ["running"] = false,
            ["status"] = _status
        });
    }

    private static async void OnRequestAsync(AppServiceConnection sender, AppServiceRequestReceivedEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            // 收到任何请求 = 前端已重连，取消"断连延迟退出"倒计时
            try { _closedCts?.Cancel(); _closedCts = null; } catch { }

            // 前端把整个指令 JSON 打包在 ValueSet 的 "json" 键里
            string rawJson = null;
            try { rawJson = args.Request.Message?["json"] as string; } catch { }

            JsonObject msg;
            try { msg = string.IsNullOrEmpty(rawJson) ? new JsonObject() : JsonNode.Parse(rawJson!).AsObject(); }
            catch { msg = new JsonObject(); }

            var op = GetS(msg, "op") ?? "";
            var result = new JsonObject();
            bool reply = true;

            switch (op)
            {
                case "ping":
                    result["op"] = "pong";
                    result["running"] = _engine?.IsRunning ?? false;
                    result["status"] = _status;
                    result["total"] = _total;
                    result["sent"] = _sent;
                    result["room"] = _curRoom;
                    break;

                case "getConfig":
                    result["op"] = "cfg";
                    result["cfg"] = JsonSerializer.Serialize(_cfg, AppConfig.JsonOpts);
                    result["state"] = JsonSerializer.Serialize(_cfgSvc.LoadState(), AppConfig.JsonOpts);
                    result["dataDir"] = _cfgSvc.DataDir;
                    break;

                case "saveConfig":
                    var saved = TryParseCfg(GetS(msg, "cfg"));
                    if (saved is not null)
                    {
                        // 换行丢失自愈：话术列表若从多条变成一条、且内容恰为旧列表的顺序拼接，则恢复旧多行列表
                        saved.Welcome = HealList(_cfg.Welcome, saved.Welcome);
                        saved.Like = HealList(_cfg.Like, saved.Like);
                        saved.Gift = HealList(_cfg.Gift, saved.Gift);
                        saved.Follow = HealList(_cfg.Follow, saved.Follow);
                        saved.FansClub = HealList(_cfg.FansClub, saved.FansClub);
                        saved.Share = HealList(_cfg.Share, saved.Share);
                        saved.Member = HealList(_cfg.Member, saved.Member);
                        // roomHistory 永远以 Agent 内存/磁盘为准，前端不负责这块
                        saved.RoomHistory = _cfg.RoomHistory;
                        _cfg = saved;
                        _cfg.FillDefaults();
                        _cfgSvc.SaveConfig(_cfg);
                        // 捕获运行中 → 热更新到引擎，立即生效
                        if (_engine is { IsRunning: true }) _engine.ApplyLiveCfg(_cfg);
                        // 诊断：记录收到的各类话术条数（定位换行合并问题）
                        _ = PushAsync(new JsonObject
                        {
                            ["op"] = "log",
                            ["line"] = $"[{DateTime.Now:HH:mm:ss}] [配置] 已保存: 欢迎{saved.Welcome.Count}条 点赞{saved.Like.Count}条 送礼{saved.Gift.Count}条 关注{saved.Follow.Count}条"
                        });
                        // 同时记为 RoomBox 所指直播间的专属快照（下次开始捕获自动套用）
                        var snapRoom = GetS(msg, "room") ?? "";
                        if (!string.IsNullOrWhiteSpace(snapRoom))
                        {
                            try { _cfgSvc.SaveRoomSnapshot(_cfg, snapRoom); } catch { }
                        }
                        result["op"] = "cfgSaved";
                        result["ok"] = true;
                    }
                    else
                    {
                        result["op"] = "cfgSaved";
                        result["ok"] = false;
                        result["err"] = "配置解析失败";
                    }
                    break;

                case "start":
                {
                    if (_engine?.IsRunning == true) { result["op"] = "started"; result["ok"] = false; result["err"] = "已在捕获中"; break; }
                    _curRoom = GetS(msg, "room") ?? "";
                    var mins = GetI(msg, "mins", 0);
                    var outPath = GetS(msg, "out");
                    var aw = GetB(msg, "aw", true);
                    var al = GetB(msg, "al", true);
                    var ag = GetB(msg, "ag", true);
                    var af = GetB(msg, "af", true);
                    _dryRun = GetB(msg, "dry", _dryRun);
                    var roomCfg = TryParseCfg(GetS(msg, "cfg")) ?? _cfg;
                    roomCfg.RoomHistory = _cfg.RoomHistory;

                    // 记历史 + 主播备注占位
                    _cfgSvc.AddRoom(roomCfg, _curRoom);

                    // 保存过专属配置的房间 → 套用；新房间/未保存 → 重置为默认话术
                    var snapName = _cfgSvc.ApplyRoomSnapshot(roomCfg, _curRoom);
                    bool usedDefault = false;
                    if (string.IsNullOrEmpty(snapName))
                    {
                        _cfgSvc.ResetToDefaults(roomCfg);
                        usedDefault = true;
                    }
                    _cfg = roomCfg;
                    result["cfg"] = JsonSerializer.Serialize(_cfg, AppConfig.JsonOpts);
                    result["snap"] = snapName;
                    result["isDefault"] = usedDefault;

                    if (string.IsNullOrWhiteSpace(outPath))
                    {
                        outPath = Path.Combine(_cfgSvc.DataDir,
                            $"douyin_chat_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
                    }

                    _engine = new CaptureEngine(_cfgSvc)
                    {
                        AutoWelcome = aw,
                        AutoLike = al,
                        AutoGift = ag,
                        AutoFollow = af,
                        DryRun = _dryRun
                    };
                    _engine.Log += line => _ = PushAsync(new JsonObject { ["op"] = "log", ["line"] = line });
                    _engine.Status += t =>
                    {
                        _status = t;
                        _ = PushAsync(new JsonObject { ["op"] = "status", ["text"] = t });
                    };
                    _engine.Counts += (t, s) =>
                    {
                        _total = t; _sent = s;
                        _ = PushAsync(new JsonObject { ["op"] = "counts", ["total"] = t, ["sent"] = s });
                    };
                    _engine.Anchor += (roomArg, anchorName, avatarPath) =>
                    {
                        _cfgSvc.SetAnchor(roomCfg, _curRoom, anchorName);
                        _ = PushAsync(new JsonObject { ["op"] = "anchor", ["name"] = anchorName, ["avatar"] = avatarPath ?? "" });
                    };
                    _engine.Ended += () =>
                    {
                        _status = "已停止";
                        _ = PushAsync(new JsonObject { ["op"] = "running", ["running"] = false });
                        try { _cfgSvc.SaveRoomSnapshot(_cfg, _curRoom); } catch { }
                    };

                    _engine.Start(_curRoom, outPath, mins, roomCfg, aw, al, ag, af);
                    _ = PushAsync(new JsonObject { ["op"] = "running", ["running"] = true });
                    result["op"] = "started";
                    result["ok"] = true;
                    result["out"] = outPath;
                    break;
                }

                case "stop":
                    _engine?.Stop();
                    // 停止时自动记忆该直播间的专属配置（下次开始捕获自动套用）
                    try { _cfgSvc.SaveRoomSnapshot(_cfg, _curRoom); } catch { }
                    result["op"] = "stopped";
                    result["ok"] = true;
                    break;

                case "send":
                    var text = GetS(msg, "text") ?? "";
                    if (_engine is { IsRunning: true }) _engine.EnqueueTemplate(text);
                    else result["err"] = "未在捕获中";
                    result["op"] = "sendAck";
                    break;

                case "setSwitches":
                    // 勾选即时生效，无需重新开始捕获
                    result["op"] = "switchesAck";
                    if (_engine is { IsRunning: true })
                    {
                        _engine.AutoWelcome = GetB(msg, "aw", _engine.AutoWelcome);
                        _engine.AutoLike = GetB(msg, "al", _engine.AutoLike);
                        _engine.AutoGift = GetB(msg, "ag", _engine.AutoGift);
                        _engine.AutoFollow = GetB(msg, "af", _engine.AutoFollow);
                        result["ok"] = true;
                    }
                    else result["ok"] = false;
                    break;

                case "setDryRun":
                    // 预演模式即时生效（说明页图标连点 5 次的隐藏开关）
                    _dryRun = GetB(msg, "dry", _dryRun);
                    if (_engine is not null) _engine.DryRun = _dryRun;
                    result["op"] = "dryRunAck";
                    result["ok"] = true;
                    result["dry"] = _dryRun;
                    break;

                case "saveRoomSnapshot":
                    var okSnap = _cfgSvc.SaveRoomSnapshot(_cfg, GetS(msg, "room") ?? "");
                    result["op"] = "snapSaved";
                    result["ok"] = okSnap;
                    break;

                case "saveState":
                    try
                    {
                        var stJson = GetS(msg, "state");
                        if (!string.IsNullOrEmpty(stJson))
                        {
                            var st = JsonSerializer.Deserialize<GuiState>(stJson, AppConfig.JsonOpts);
                            if (st is not null) _cfgSvc.SaveState(st);
                        }
                        result["op"] = "stateSaved";
                        result["ok"] = true;
                    }
                    catch { result["op"] = "stateSaved"; result["ok"] = false; }
                    break;

                case "resetConfig":
                {
                    var def = new AppConfig();
                    // roomHistory 保留当前值，只重置话术类字段
                    var snap = def.Snapshot();
                    foreach (var p in typeof(AppConfig).GetProperties())
                    {
                        if (p.Name == nameof(AppConfig.RoomHistory) || !p.CanWrite) continue;
                        try { p.SetValue(_cfg, p.GetValue(snap)); } catch { }
                    }
                    _cfg.FillDefaults();
                    result["op"] = "cfg";
                    result["cfg"] = JsonSerializer.Serialize(_cfg, AppConfig.JsonOpts);
                    break;
                }

                case "clearHistory":
                    _cfg.RoomHistory.Clear();
                    _cfgSvc.SaveConfig(_cfg);
                    result["op"] = "historyCleared";
                    result["ok"] = true;
                    break;

                case "deleteRoom":
                    var delOk = _cfgSvc.DeleteRoom(_cfg, GetS(msg, "room") ?? "");
                    result["op"] = "roomDeleted";
                    result["ok"] = delOk;
                    break;

                case "applyRoomSnapshot":
                    var name = _cfgSvc.ApplyRoomSnapshot(_cfg, GetS(msg, "room") ?? "");
                    result["op"] = "snapApplied";
                    result["name"] = name;
                    result["cfg"] = JsonSerializer.Serialize(_cfg, AppConfig.JsonOpts);
                    break;

                default:
                    reply = false;
                    break;
            }

            if (reply)
            {
                try { await args.Request.SendResponseAsync(ToVs(result)); } catch { }
            }
        }
        catch (Exception ex)
        {
            try
            {
                var err = new JsonObject { ["op"] = "error", ["err"] = ex.Message };
                await args.Request.SendResponseAsync(ToVs(err));
            }
            catch { }
        }
        finally
        {
            deferral.Complete();
        }
    }

    private static async Task PushAsync(JsonObject obj)
    {
        var bridge = _bridge;
        if (bridge is null) return;
        await _sendMsg.WaitAsync();
        try
        {
            await bridge.SendMessageAsync(ToVs(obj));
        }
        catch { }
        finally { _sendMsg.Release(); }
    }

    private static Windows.Foundation.Collections.ValueSet ToVs(JsonObject obj)
    {
        var vs = new Windows.Foundation.Collections.ValueSet();
        vs["json"] = obj.ToJsonString(AppConfig.JsonOpts);
        return vs;
    }

    /// <summary>换行丢失自愈：新列表为旧列表的顺序拼接时恢复旧列表，否则返回新列表。</summary>
    private static List<string> HealList(List<string> oldL, List<string> newL)
    {
        try
        {
            if (oldL.Count > 1 && newL.Count == 1 &&
                string.Equals(string.Concat(oldL), newL[0], StringComparison.Ordinal))
            {
                return new List<string>(oldL);
            }
        }
        catch { }
        return newL;
    }

    private static AppConfig? TryParseCfg(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var c = JsonSerializer.Deserialize<AppConfig>(json, AppConfig.JsonOpts);
            c?.FillDefaults();
            return c;
        }
        catch { return null; }
    }

    // ---------- 安全取值（System.Text.Json 的索引器在键缺失时会抛异常） ----------
    private static string? GetS(JsonObject? o, string k)
    {
        if (o is null || !o.ContainsKey(k)) return null;
        try { return o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null; }
        catch { return null; }
    }

    private static int GetI(JsonObject? o, string k, int def)
    {
        if (o is null || !o.ContainsKey(k)) return def;
        try
        {
            if (o[k] is JsonValue v)
            {
                if (v.TryGetValue<int>(out var i)) return i;
                if (v.TryGetValue<double>(out var d)) return (int)d;
                if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var n)) return n;
            }
            return def;
        }
        catch { return def; }
    }

    private static bool GetB(JsonObject? o, string k, bool def)
    {
        if (o is null || !o.ContainsKey(k)) return def;
        try { return o[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : def; }
        catch { return def; }
    }
}
