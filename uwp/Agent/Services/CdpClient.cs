using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DouyinLiveAssistant.Services;

/// <summary>
/// Chrome DevTools Protocol 客户端（线程安全，请求 id 用 Interlocked 自增，绝不重复）。
/// 旧版 PowerShell 的致命 bug 就是函数内 $cid++ 只改局部副本导致 id 重复、响应错配——
/// C# 里用 Interlocked.Increment 保证全局唯一，从根上杜绝。
/// </summary>
public sealed class CdpClient : IDisposable
{
    private readonly ClientWebSocket _ws = new();
    private readonly byte[] _buf = new byte[4 * 1024 * 1024];
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private long _cid = 0;
    private int _port;

    public string? PageId { get; private set; }
    public int? MainCtx { get; set; }
    public bool IsDead { get; private set; }

    /// <summary>连接到调试端口上第一个 page 目标。</summary>
    public async Task ConnectAsync(int port, CancellationToken ct)
    {
        _port = port;
        string? wsUrl = null;
        string? pageId = null;
        for (int i = 0; i < 40; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                var json = await http.GetStringAsync($"http://127.0.0.1:{port}/json/list", ct);
                var arr = JsonNode.Parse(json)?.AsArray();
                var page = arr?.FirstOrDefault(n => n?["type"]?.GetValue<string>() == "page");
                if (page?["webSocketDebuggerUrl"] is not null)
                {
                    wsUrl = page["webSocketDebuggerUrl"]!.GetValue<string>();
                    pageId = page["id"]?.GetValue<string>();
                    break;
                }
            }
            catch { }
            await Task.Delay(500, ct);
        }
        if (wsUrl is null) throw new InvalidOperationException("浏览器调试端口连接失败");
        await _ws.ConnectAsync(new Uri(wsUrl), ct);
        PageId = pageId;
        IsDead = false;
    }

    /// <summary>重连（页面刷新/浏览器被关后）。返回是否成功。</summary>
    public async Task<bool> ReconnectAsync(CancellationToken ct)
    {
        for (int i = 0; i < 3; i++)
        {
            try
            {
                string? wsUrl = null;
                string? pageId = null;
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                var json = await http.GetStringAsync($"http://127.0.0.1:{_port}/json/list", ct);
                var arr = JsonNode.Parse(json)?.AsArray();
                var page = arr?.FirstOrDefault(n => n?["type"]?.GetValue<string>() == "page" &&
                                                     n?["webSocketDebuggerUrl"] is not null);
                if (page is not null)
                {
                    wsUrl = page["webSocketDebuggerUrl"]!.GetValue<string>();
                    pageId = page["id"]?.GetValue<string>();
                }
                if (wsUrl is null) { await Task.Delay(900, ct); continue; }

                _ws.Dispose();
                var fresh = new ClientWebSocket();
                await fresh.ConnectAsync(new Uri(wsUrl), ct);
                // 用反射替换 readonly 字段不优雅，改为内部可变字段
                _replacement = fresh;
                PageId = pageId;
                MainCtx = null;
                IsDead = false;
                return true;
            }
            catch { await Task.Delay(900, ct); }
        }
        return false;
    }

    private ClientWebSocket? _replacement;
    private ClientWebSocket Active => _replacement ?? _ws;

    private async Task SendRawAsync(JsonObject obj, CancellationToken ct)
    {
        var json = obj.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        var bytes = Encoding.UTF8.GetBytes(json);
        await _sendLock.WaitAsync(ct);
        try
        {
            await Active.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
        }
        catch
        {
            IsDead = true;
            throw;
        }
        finally { _sendLock.Release(); }
    }

    /// <summary>接收一条完整消息并解析，顺带捕获主框架上下文。</summary>
    private async Task<JsonNode?> RecvOneAsync(CancellationToken ct)
    {
        using var ms = new MemoryStream();
        WebSocketReceiveResult r;
        do
        {
            r = await Active.ReceiveAsync(new ArraySegment<byte>(_buf), ct);
            if (r.MessageType == WebSocketMessageType.Close) { IsDead = true; throw new InvalidOperationException("WebSocket 已关闭"); }
            ms.Write(_buf, 0, r.Count);
        } while (!r.EndOfMessage);

        var node = JsonNode.Parse(Encoding.UTF8.GetString(ms.ToArray()));
        if (node?["method"]?.GetValue<string>() == "Runtime.executionContextCreated")
        {
            var ctx = node["params"]?["context"];
            var frameId = ctx?["auxData"]?["frameId"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(frameId) && frameId == PageId && ctx?["id"] is not null)
            {
                MainCtx = ctx["id"]!.GetValue<int>();
            }
        }
        return node;
    }

    /// <summary>发送命令并等待对应 id 的响应（按 id 严格配对，最多跳过 500 条无关消息）。</summary>
    public async Task<JsonNode?> CallAsync(string method, JsonObject? param = null, CancellationToken ct = default)
    {
        long id = Interlocked.Increment(ref _cid);
        var cmd = new JsonObject { ["id"] = id, ["method"] = method };
        if (param is not null) cmd["params"] = param;
        await SendRawAsync(cmd, ct);

        for (int i = 0; i < 500; i++)
        {
            var msg = await RecvOneAsync(ct);
            if (msg?["id"]?.GetValue<long>() == id) return msg;
        }
        return null;
    }

    /// <summary>开启 Runtime 域（拿到主框架上下文）。</summary>
    public async Task EnableRuntimeAsync(CancellationToken ct)
    {
        await CallAsync("Runtime.enable", null, ct);
        await EvaluateAsync("'ok'", ct);
    }

    /// <summary>求值 JS 表达式，取 result.value；空值时退回默认上下文重试一次。</summary>
    public async Task<string?> EvaluateAsync(string expr, CancellationToken ct)
    {
        var param = new JsonObject { ["expression"] = expr, ["returnByValue"] = true };
        if (MainCtx.HasValue) param["contextId"] = MainCtx.Value;
        var res = await CallAsync("Runtime.evaluate", param, ct);
        var val = NodeToString(res?["result"]?["result"]?["value"]);
        if (val is null && MainCtx.HasValue)
        {
            // 上下文可能因页面跳转失效，退回默认上下文重试
            MainCtx = null;
            var p2 = new JsonObject { ["expression"] = expr, ["returnByValue"] = true };
            var res2 = await CallAsync("Runtime.evaluate", p2, ct);
            val = NodeToString(res2?["result"]?["result"]?["value"]);
        }
        return val;
    }

    /// <summary>导航到直播间。</summary>
    public async Task NavigateAsync(string url, CancellationToken ct)
    {
        await CallAsync("Page.navigate", new JsonObject { ["url"] = url }, ct);
    }

    /// <summary>把浏览器窗口拉回前台（后台保活）。</summary>
    public async Task BringToFrontAsync(CancellationToken ct)
    {
        await CallAsync("Page.bringToFront", null, ct);
    }

    /// <summary>把 JsonNode 的 value 转成原始字符串（字符串去掉引号但保留内容，数字/布尔转字面量）。</summary>
    private static string? NodeToString(JsonNode? v)
    {
        if (v is null) return null;
        if (v is JsonValue jv && jv.TryGetValue<string>(out var s)) return s;
        if (v is JsonValue jn && jn.TryGetValue<long>(out var n)) return n.ToString();
        if (v is JsonValue jb && jb.TryGetValue<bool>(out var b)) return b ? "true" : "false";
        return v.ToJsonString(); // JSON 数组/对象：返回原文（pollJs 的结果就是 JSON 数组字符串）
    }

    public void Dispose()
    {
        try { Active.Dispose(); } catch { }
        try { _ws.Dispose(); } catch { }
        _sendLock.Dispose();
    }
}
