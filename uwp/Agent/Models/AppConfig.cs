using System.Text.Json;
using System.Text.Json.Serialization;

namespace DouyinLiveAssistant.Models;

/// <summary>
/// 完整配置模型，一一对应旧版 auto_reply_config.json。
/// 每个直播间可在 RoomHistoryEntry.Cfg 中保存自己的一份快照。
/// </summary>
public sealed class AppConfig
{
    [JsonPropertyName("welcome")]
    public List<string> Welcome { get; set; } = new()
    {
        "欢迎{昵称}来到直播间~", "欢迎新朋友{昵称}~", "{昵称}来啦,欢迎欢迎~", "直播间欢迎你,{昵称}~"
    };

    [JsonPropertyName("like")]
    public List<string> Like { get; set; } = new()
    {
        "感谢{昵称}的点赞~", "谢谢{昵称}点赞支持~", "{昵称}的点赞收到啦,感谢支持~"
    };

    [JsonPropertyName("gift")]
    public List<string> Gift { get; set; } = new()
    {
        "感谢{昵称}送的{礼物}~",
        "感谢{昵称}送的{数量}个{礼物}~",
        "感谢{昵称}给{主播}送的{数量}个{礼物}~",
        "谢谢{昵称}的{数量}个{礼物},{主播}收到啦~",
        "感谢{昵称}送出的{礼物},比心~"
    };

    [JsonPropertyName("follow")]
    public List<string> Follow { get; set; } = new()
    {
        "感谢{昵称}的关注~", "谢谢{昵称}关注,期待常来~", "感谢{昵称}加入粉丝团,爱你哟~"
    };

    [JsonPropertyName("fansclub")]
    public List<string> FansClub { get; set; } = new() { "感谢{昵称}加入粉丝团" };

    [JsonPropertyName("share")]
    public List<string> Share { get; set; } = new() { "感谢{昵称}的推荐" };

    [JsonPropertyName("member")]
    public List<string> Member { get; set; } = new() { "感谢{昵称}开通月度会员" };

    [JsonPropertyName("tpls")]
    public List<string> Tpls { get; set; } = new()
    {
        "欢迎来到{}的直播间,现在正在演唱的是{}", "感谢{}送出的{}"
    };

    [JsonPropertyName("tpl1")]
    public string Tpl1 { get; set; } = "欢迎来到{}的直播间,现在正在演唱的是{}";

    [JsonPropertyName("tpl2")]
    public string Tpl2 { get; set; } = "感谢{}送出的{}";

    [JsonPropertyName("limitWelcomeOnly")]
    public bool LimitWelcomeOnly { get; set; } = true;

    [JsonPropertyName("floodSeconds")]
    public int FloodSeconds { get; set; } = 10;

    [JsonPropertyName("floodMax")]
    public int FloodMax { get; set; } = 4;

    [JsonPropertyName("floodMsg")]
    public string FloodMsg { get; set; } = "感谢各位新来的老师";

    [JsonPropertyName("limitMax")]
    public int LimitMax { get; set; } = 5;

    [JsonPropertyName("limitSeconds")]
    public int LimitSeconds { get; set; } = 10;

    [JsonPropertyName("dupMinutes")]
    public int DupMinutes { get; set; } = 5;

    [JsonPropertyName("eventDedupSeconds")]
    public int EventDedupSeconds { get; set; } = 120;

    [JsonPropertyName("nickAlias")]
    public Dictionary<string, string> NickAlias { get; set; } = new();

    [JsonPropertyName("roomHistory")]
    public List<RoomHistoryEntry> RoomHistory { get; set; } = new();

    /// <summary>取某类事件的话术列表（kind: welcome/like/gift/follow/fansclub/share/member）。</summary>
    public List<string> GetReplies(string kind) => kind switch
    {
        "welcome" => Welcome,
        "like" => Like,
        "gift" => Gift,
        "follow" => Follow,
        "fansclub" => FansClub,
        "share" => Share,
        "member" => Member,
        _ => new List<string>()
    };

    /// <summary>用默认值补齐缺失字段（兼容旧配置）。</summary>
    public void FillDefaults()
    {
        var d = new AppConfig();
        if (Welcome is null || Welcome.Count == 0) Welcome = d.Welcome;
        if (Like is null || Like.Count == 0) Like = d.Like;
        if (Gift is null || Gift.Count == 0) Gift = d.Gift;
        if (Follow is null || Follow.Count == 0) Follow = d.Follow;
        if (FansClub is null || FansClub.Count == 0) FansClub = d.FansClub;
        if (Share is null || Share.Count == 0) Share = d.Share;
        if (Member is null || Member.Count == 0) Member = d.Member;
        if (Tpls is null || Tpls.Count == 0) Tpls = d.Tpls;
        if (string.IsNullOrWhiteSpace(Tpl1)) Tpl1 = d.Tpl1;
        if (string.IsNullOrWhiteSpace(Tpl2)) Tpl2 = d.Tpl2;
        if (string.IsNullOrWhiteSpace(FloodMsg)) FloodMsg = d.FloodMsg;
        if (FloodSeconds <= 0) FloodSeconds = 10;
        if (FloodMax <= 0) FloodMax = 4;
        if (EventDedupSeconds <= 0) EventDedupSeconds = 120;
        if (DupMinutes < 0) DupMinutes = 0;
        NickAlias ??= new Dictionary<string, string>();
        RoomHistory ??= new List<RoomHistoryEntry>();
    }

    /// <summary>生成一份房间专属配置快照（不含 roomHistory）。</summary>
    public AppConfig Snapshot()
    {
        var snap = new AppConfig
        {
            Welcome = new List<string>(Welcome),
            Like = new List<string>(Like),
            Gift = new List<string>(Gift),
            Follow = new List<string>(Follow),
            FansClub = new List<string>(FansClub),
            Share = new List<string>(Share),
            Member = new List<string>(Member),
            Tpls = new List<string>(Tpls),
            Tpl1 = Tpl1, Tpl2 = Tpl2,
            LimitWelcomeOnly = LimitWelcomeOnly,
            FloodSeconds = FloodSeconds, FloodMax = FloodMax, FloodMsg = FloodMsg,
            LimitMax = LimitMax, LimitSeconds = LimitSeconds, DupMinutes = DupMinutes,
            EventDedupSeconds = EventDedupSeconds,
            NickAlias = new Dictionary<string, string>(NickAlias)
        };
        return snap;
    }

    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}
