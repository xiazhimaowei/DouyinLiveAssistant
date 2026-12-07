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
        TryMigrateLegacy();
    }

    /// <summary>
    /// 一次性迁移：新配置缺失时，从 1.4.5 旧版（含 MSIX LocalCache 虚拟化目录）继承
    /// auto_reply_config.json 和 gui_state.json，老用户话术/历史自动沿用。
    /// </summary>
    public void TryMigrateLegacy()
    {
        try
        {
            if (File.Exists(ConfigPath)) return;
            var candidates = new System.Collections.Generic.List<string>();
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            // 便携/非打包安装的旧目录
            candidates.Add(Path.Combine(local, "DouyinChatCapture", "auto_reply_config.json"));
            // MSIX 包 LocalCache 虚拟化目录（扫描本机所有 7290BAC6.* 包）
            var packs = Path.Combine(local, "Packages");
            if (Directory.Exists(packs))
            {
                foreach (var dir in Directory.GetDirectories(packs, "7290BAC6.*"))
                    candidates.Add(Path.Combine(dir, "LocalCache", "Local", "DouyinChatCapture", "auto_reply_config.json"));
            }
            string? best = null;
            var bestT = DateTime.MinValue;
            foreach (var c in candidates)
            {
                if (File.Exists(c) && File.GetLastWriteTimeUtc(c) > bestT) { bestT = File.GetLastWriteTimeUtc(c); best = c; }
            }
            if (best is null) return;
            File.Copy(best, ConfigPath);
            var oldState = Path.Combine(Path.GetDirectoryName(best)!, "gui_state.json");
            if (File.Exists(oldState) && !File.Exists(StatePath)) File.Copy(oldState, StatePath);
        }
        catch { }
    }

    private static string ResolveDataDir(string appDir)
    {
        // 首选 Documents\DouyinAssistant（用户可见、不受 MSIX AppData 虚拟化影响）
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrEmpty(docs))
        {
            try
            {
                var dir = Path.Combine(docs, "DouyinAssistant");
                Directory.CreateDirectory(dir);
                var probe = Path.Combine(dir, $".wtest_{Guid.NewGuid():N}.tmp");
                File.WriteAllText(probe, "x");
                File.Delete(probe);
                return dir;
            }
            catch { }
        }

        // 回退：程序目录（便携模式）
        try
        {
            var probe = Path.Combine(appDir, $".wtest_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return appDir; // 便携模式
        }
        catch { }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var fallback = Path.Combine(string.IsNullOrEmpty(localAppData) ? Path.GetTempPath() : localAppData, "DouyinLiveAssistant");
        try
        {
            Directory.CreateDirectory(fallback);
            return fallback;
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
            File.WriteAllText(ConfigPath, json);        }
        catch { }
    }

    public GuiState LoadState()
    {
        try
        {
            if (!File.Exists(StatePath)) return new GuiState();
            var s = JsonSerializer.Deserialize<GuiState>(File.ReadAllText(StatePath), AppConfig.JsonOpts) ?? new GuiState();
            // 旧版残留的输出路径(DouyinChatCapture/包内目录)一律清空, 回落到默认 Documents\DouyinAssistant
            if (!string.IsNullOrEmpty(s.Out) &&
                (s.Out.IndexOf("DouyinChatCapture", StringComparison.OrdinalIgnoreCase) >= 0
                 || s.Out.StartsWith(AppDir, StringComparison.OrdinalIgnoreCase)))
            {
                s.Out = "";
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

    /// <summary>删除指定直播间的历史（含专属配置快照）。返回是否删除了条目。</summary>
    public bool DeleteRoom(AppConfig cfg, string room)
    {
        var hit = GetHit(cfg, room);
        if (hit is null) return false;
        cfg.RoomHistory.Remove(hit);
        SaveConfig(cfg);
        return true;
    }

    /// <summary>把当前配置记成该房间的专属快照。房间不在历史时先加入历史。返回是否成功。</summary>
    public bool SaveRoomSnapshot(AppConfig cfg, string room)
    {
        if (string.IsNullOrWhiteSpace(room)) return false;
        var hit = GetHit(cfg, room);
        if (hit is null)
        {
            AddRoom(cfg, room);
            hit = GetHit(cfg, room);
            if (hit is null) return false;
        }
        hit.Cfg = cfg.Snapshot();
        SaveConfig(cfg);
        return true;
    }

    /// <summary>套用房间专属配置到 cfg（原地修改）。返回显示名（note→anchor→url），无专属配置返回空串。</summary>
    public string ApplyRoomSnapshot(AppConfig cfg, string room)
    {
        var hit = GetHit(cfg, room);
        if (hit?.Cfg is null) return "";
        CopySettings(hit.Cfg, cfg);
        SaveConfig(cfg);
        return hit.DisplayName;
    }

    /// <summary>重置为默认话术/参数（保留 RoomHistory）。</summary>
    public void ResetToDefaults(AppConfig cfg)
    {
        var def = new AppConfig();
        def.FillDefaults();
        CopySettings(def, cfg);
    }

    /// <summary>把 src 的话术/参数设置复制到 dst（不动 RoomHistory）。</summary>
    private static void CopySettings(AppConfig src, AppConfig dst)
    {
        dst.Welcome = new List<string>(src.Welcome);
        dst.Like = new List<string>(src.Like);
        dst.Gift = new List<string>(src.Gift);
        dst.Follow = new List<string>(src.Follow);
        dst.FansClub = new List<string>(src.FansClub);
        dst.Share = new List<string>(src.Share);
        dst.Member = new List<string>(src.Member);
        dst.Tpls = new List<string>(src.Tpls);
        dst.Tpl1 = src.Tpl1; dst.Tpl2 = src.Tpl2;
        dst.LimitWelcomeOnly = src.LimitWelcomeOnly;
        dst.FloodSeconds = src.FloodSeconds; dst.FloodMax = src.FloodMax; dst.FloodMsg = src.FloodMsg;
        dst.LimitMax = src.LimitMax; dst.LimitSeconds = src.LimitSeconds; dst.DupMinutes = src.DupMinutes;
        dst.EventDedupSeconds = src.EventDedupSeconds;
        dst.NickAlias = new Dictionary<string, string>(src.NickAlias);
        dst.FillDefaults();
    }
}
