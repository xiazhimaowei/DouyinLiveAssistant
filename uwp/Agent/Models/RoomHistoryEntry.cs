using System.Text.Json.Serialization;

namespace DouyinLiveAssistant.Models;

/// <summary>一条直播间历史记录。</summary>
public sealed class RoomHistoryEntry
{
    [JsonPropertyName("url")]
    public string Url { get; set; } = "";

    [JsonPropertyName("note")]
    public string Note { get; set; } = "";

    [JsonPropertyName("anchor")]
    public string Anchor { get; set; } = "";

    [JsonPropertyName("last")]
    public string Last { get; set; } = "";

    [JsonPropertyName("count")]
    public int Count { get; set; }

    /// <summary>该直播间专属的话术配置快照（除 roomHistory 外的全部字段）。</summary>
    [JsonPropertyName("cfg")]
    public AppConfig? Cfg { get; set; }

    /// <summary>显示名：备注 → 主播昵称 → 链接。</summary>
    [JsonIgnore]
    public string DisplayName =>
        !string.IsNullOrWhiteSpace(Note) ? Note :
        !string.IsNullOrWhiteSpace(Anchor) ? Anchor : Url;
}

/// <summary>界面状态。</summary>
public sealed class GuiState
{
    [JsonPropertyName("room")] public string Room { get; set; } = "";
    [JsonPropertyName("out")] public string Out { get; set; } = "";
    [JsonPropertyName("mins")] public string Mins { get; set; } = "0";
    [JsonPropertyName("chkWelcome")] public bool ChkWelcome { get; set; } = true;
    [JsonPropertyName("chkLike")] public bool ChkLike { get; set; } = true;
    [JsonPropertyName("chkGift")] public bool ChkGift { get; set; } = true;
    [JsonPropertyName("chkFollow")] public bool ChkFollow { get; set; } = true;
    [JsonPropertyName("tplValues")] public List<string> TplValues { get; set; } = new();
    [JsonPropertyName("tplTimerMins")] public int TplTimerMins { get; set; } = 10;
}

/// <summary>聊天事件解析结果。</summary>
public sealed class ChatEvent
{
    public string Kind { get; set; } = "";   // welcome/like/gift/follow/fansclub/share/member
    public string Nick { get; set; } = "";
    public string Gift { get; set; } = "";
    public int Count { get; set; }           // 0 = 播报里没读到数量（不是 1）
    public string Anchor { get; set; } = ""; // 收礼主播
}
