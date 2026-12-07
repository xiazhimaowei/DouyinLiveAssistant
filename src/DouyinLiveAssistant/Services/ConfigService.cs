using System.Text.Json;
using DouyinLiveAssistant.Models;

namespace DouyinLiveAssistant.Services;

/// <summary>
/// 配置文件/状态文件读写、直播间历史、每厅配置快照。
/// 数据目录策略：优先程序目录（便携）；不可写时回退 %LOCALAPPDATA%\DouyinLiveAssistant。
/// </summary>
public sealed class ConfigService
{
    public string AppDir { get; }
    public string DataDir { get; }
    public string ConfigPath => Path.Combine(DataDir, "auto_reply_config.json");
    public string StatePath => Path.Combine(DataDir, "gui_state.json");

    private const int HistoryMax = 30;

    public ConfigService(string appDir)
    {
        AppDir = appDir;
        DataDir = ResolveDataDir(appDir);
        Directory.CreateDirectory(DataDir);
    }

    private static string ResolveDataDir(string appDir)
    {
        // 探针：程序目录是否可写
        try
        {
            var probe = Path.Combine(appDir, $".wtest_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return appDir; // 便携模式
        }
        catch { }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dir = Path.Combine(string.IsNullOrEmpty(local) ? Path.GetTempPath() : local, "DouyinLiveAssistant");
        try
        {
            Directory.CreateDirectory(dir);
            return dir;
        }
        catch
        {
            return appDir;
        }
    }

    public AppConfig LoadConfig()
    {
        try
        {
            if (!File.Exists(ConfigPath))
            {
                // 首次运行：从程序目录播种一份默认配置
                var seed = Path.Combine(AppDir, "auto_reply_config.json");
                if (File.Exists(seed))
                {
                    var s = File.ReadAllText(seed);
                    var c = JsonSerializer.Deserialize<AppConfig>(s, AppConfig.JsonOpts) ?? new AppConfig();
                    c.FillDefaults();
                    SaveConfig(c);
                    return c;
                }
                var def = new AppConfig();
                SaveConfig(def);
                return def;
            }
            var json = File.ReadAllText(ConfigPath);
            var cfg = JsonSerializer.Deserialize<AppConfig>(json, AppConfig.JsonOpts) ?? new AppConfig();
            cfg.FillDefaults();
            return cfg;
        }
        catch
        {
            var def = new AppConfig();
            return def;
        }
    }

    public void SaveConfig(AppConfig cfg)
    {
        try
        {
            var json = JsonSerializer.Serialize(cfg, AppConfig.JsonOpts);
            File.WriteAllText(ConfigPath, json);
        }
        catch { }
    }

    public GuiState LoadState()
    {
        try
        {
            if (!File.Exists(StatePath)) return new GuiState();
            var s = JsonSerializer.Deserialize<GuiState>(File.ReadAllText(StatePath), AppConfig.JsonOpts) ?? new GuiState();
            // MSIX 只读路径重定向
            if (!string.IsNullOrEmpty(s.Out) && s.Out.StartsWith(AppDir, StringComparison.OrdinalIgnoreCase))
            {
                s.Out = Path.Combine(DataDir, Path.GetFileName(s.Out));
            }
            return s;
        }
        catch { return new GuiState(); }
    }

    public void SaveState(GuiState st)
    {
        try
        {
            File.WriteAllText(StatePath, JsonSerializer.Serialize(st, AppConfig.JsonOpts));
        }
        catch { }
    }

    // ---------- 直播间历史 ----------

    public static string NormRoom(string room)
    {
        var u = (room ?? "").Trim();
        if (System.Text.RegularExpressions.Regex.IsMatch(u, @"^\d+$")) u = "https://live.douyin.com/" + u;
        return u.TrimEnd('/').ToLowerInvariant();
    }

    /// <summary>加历史。已存在则 count+1、更新时间、移到最前。返回命中的条目（新建返回 null）。</summary>
    public RoomHistoryEntry? AddRoom(AppConfig cfg, string room)
    {
        if (string.IsNullOrWhiteSpace(room)) return null;
        var u = room.Trim();
        if (System.Text.RegularExpressions.Regex.IsMatch(u, @"^\d+$")) u = "https://live.douyin.com/" + u;
        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        var norm = NormRoom(u);
        var hit = cfg.RoomHistory.FirstOrDefault(e => NormRoom(e.Url) == norm);
        if (hit is not null)
        {
            hit.Count++;
            hit.Last = now;
            if (string.IsNullOrWhiteSpace(hit.Note) && !string.IsNullOrWhiteSpace(hit.Anchor)) hit.Note = hit.Anchor;
            cfg.RoomHistory.Remove(hit);
            cfg.RoomHistory.Insert(0, hit);
            SaveConfig(cfg);
            return hit;
        }
        cfg.RoomHistory.Insert(0, new RoomHistoryEntry { Url = u, Note = "", Anchor = "", Last = now, Count = 1, Cfg = null });
        if (cfg.RoomHistory.Count > HistoryMax) cfg.RoomHistory.RemoveRange(HistoryMax, cfg.RoomHistory.Count - HistoryMax);
        SaveConfig(cfg);
        return null;
    }

    /// <summary>设置主播昵称到历史。返回是否有变化。</summary>
    public bool SetAnchor(AppConfig cfg, string room, string anchor)
    {
        if (string.IsNullOrWhiteSpace(room) || string.IsNullOrWhiteSpace(anchor)) return false;
        var u = room.Trim();
        if (System.Text.RegularExpressions.Regex.IsMatch(u, @"^\d+$")) u = "https://live.douyin.com/" + u;
        var norm = NormRoom(u);
        var hit = cfg.RoomHistory.FirstOrDefault(e => NormRoom(e.Url) == norm);
        var now = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        if (hit is null)
        {
            cfg.RoomHistory.Insert(0, new RoomHistoryEntry { Url = u, Note = anchor, Anchor = anchor, Last = now, Count = 1, Cfg = null });
            if (cfg.RoomHistory.Count > HistoryMax) cfg.RoomHistory.RemoveRange(HistoryMax, cfg.RoomHistory.Count - HistoryMax);
            SaveConfig(cfg);
            return true;
        }
        bool changed = false;
        if (hit.Anchor != anchor) { hit.Anchor = anchor; changed = true; }
        if (string.IsNullOrWhiteSpace(hit.Note)) { hit.Note = anchor; changed = true; }
        if (changed) SaveConfig(cfg);
        return changed;
    }

    public RoomHistoryEntry? GetHit(AppConfig cfg, string room)
    {
        var norm = NormRoom(room);
        return cfg.RoomHistory.FirstOrDefault(e => NormRoom(e.Url) == norm);
    }

    /// <summary>把当前配置记成该房间的专属快照。返回是否成功（没进过历史的房间不记）。</summary>
    public bool SaveRoomSnapshot(AppConfig cfg, string room)
    {
        var hit = GetHit(cfg, room);
        if (hit is null) return false;
        hit.Cfg = cfg.Snapshot();
        SaveConfig(cfg);
        return true;
    }

    /// <summary>套用房间专属配置到 cfg（原地修改）。返回显示名（note→anchor→url），无专属配置返回空串。</summary>
    public string ApplyRoomSnapshot(AppConfig cfg, string room)
    {
        var hit = GetHit(cfg, room);
        if (hit?.Cfg is null) return "";
        var snap = hit.Cfg;
        // 逐字段覆盖，roomHistory 保留当前内存里的
        cfg.Welcome = new List<string>(snap.Welcome);
        cfg.Like = new List<string>(snap.Like);
        cfg.Gift = new List<string>(snap.Gift);
        cfg.Follow = new List<string>(snap.Follow);
        cfg.FansClub = new List<string>(snap.FansClub);
        cfg.Share = new List<string>(snap.Share);
        cfg.Member = new List<string>(snap.Member);
        cfg.Tpls = new List<string>(snap.Tpls);
        cfg.Tpl1 = snap.Tpl1; cfg.Tpl2 = snap.Tpl2;
        cfg.LimitWelcomeOnly = snap.LimitWelcomeOnly;
        cfg.FloodSeconds = snap.FloodSeconds; cfg.FloodMax = snap.FloodMax; cfg.FloodMsg = snap.FloodMsg;
        cfg.LimitMax = snap.LimitMax; cfg.LimitSeconds = snap.LimitSeconds; cfg.DupMinutes = snap.DupMinutes;
        cfg.EventDedupSeconds = snap.EventDedupSeconds;
        cfg.NickAlias = new Dictionary<string, string>(snap.NickAlias);
        cfg.FillDefaults();
        SaveConfig(cfg);
        return hit.DisplayName;
    }
}
