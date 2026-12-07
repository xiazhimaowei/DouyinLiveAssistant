using System.Text.RegularExpressions;
using DouyinLiveAssistant.Models;

namespace DouyinLiveAssistant.Services;

/// <summary>
/// 事件解析器：把一条弹幕文本解析成结构化事件。
/// 全部正则逐字移植自旧版 PowerShell，针对抖音 DOM 实测调过，勿随意改动。
/// </summary>
public static class EventParser
{
    // 零宽字符 + 不换行空格/全角空格
    private static readonly Regex ZeroWidth = new("[\u200B-\u200F\u202A-\u202E\u2060\uFEFF\u00AD]", RegexOptions.Compiled);
    private static readonly Regex SpaceNorm = new("[\u00A0\u3000]", RegexOptions.Compiled);
    private static readonly Regex NickColon = new(@"^(.{1,24}?)\s*[：:](.*)$", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex FansClub1 = new(@"(?:^|\s)恭喜\s*(.{1,24}?)\s*成为\s*.{0,12}?第\s*\d+\s*名\s*.{0,20}?成员", RegexOptions.Compiled);
    private static readonly Regex FansClub2 = new(@"(?:^|\s)(?:欢迎)?\s*(.{1,24}?)\s*加入(?:了)?\s*.{0,20}?粉丝团", RegexOptions.Compiled);
    private static readonly Regex Member1 = new(@"(?:^|\s)\s*(.{1,24}?)\s*开通(?:了)?\s*.{0,8}?会员", RegexOptions.Compiled);
    private static readonly Regex Member2 = new(@"(?:^|\s)\s*(.{1,24}?)\s*成为\s*.{0,6}?会员支持榜", RegexOptions.Compiled);
    private static readonly Regex NoisyMarkers = new("恭喜|成为在线观众|欢迎来到直播间|主播|抖音|直播间|推荐了直播", RegexOptions.Compiled);

    /// <summary>清洗零宽字符，归一空格。</summary>
    public static string Clean(string t)
    {
        if (string.IsNullOrEmpty(t)) return "";
        t = ZeroWidth.Replace(t, "");
        t = SpaceNorm.Replace(t, " ");
        return t.Trim();
    }

    /// <summary>昵称是不是系统播报噪音（不是真人昵称）。</summary>
    public static bool IsNoisyNick(string n)
    {
        if (string.IsNullOrWhiteSpace(n)) return true;
        return NoisyMarkers.IsMatch(n);
    }

    /// <summary>取事件标记前的最后一个昵称。</summary>
    public static string GetLastNameBefore(string t, params string[] markers)
    {
        foreach (var mk in markers)
        {
            var re = new Regex(@"(?:^|\s)([^\s：:]{1,24})\s*" + Regex.Escape(mk));
            var m = re.Match(t);
            if (m.Success) return m.Groups[1].Value;
        }
        return "";
    }

    /// <summary>解析礼物播报，返回 name/count/anchor。count=0 表示播报里没读到数量。</summary>
    public static (string name, int count, string anchor) GetGiftInfo(string body)
    {
        string g;
        string anchor = "";
        var mGive = Regex.Match(body, @"送给(?:了)?\s*(.+)$");
        var mSend = Regex.Match(body, @"送出(?:了)?\s*(.+)$");
        if (mGive.Success)
        {
            g = mGive.Groups[1].Value.Trim();
            // "送给 主播名 1个礼物": 第一段是收礼主播，剩下是礼物
            var mAnchor = Regex.Match(g, @"^(\S{1,24})\s+(.+)$");
            if (mAnchor.Success)
            {
                anchor = mAnchor.Groups[1].Value.Trim();
                g = mAnchor.Groups[2].Value.Trim();
            }
        }
        else if (mSend.Success)
        {
            g = mSend.Groups[1].Value.Trim();
        }
        else
        {
            g = body;
        }

        // 切掉粘在礼物名后面的系统播报
        g = Regex.Replace(g, @"\s*[^\s]{1,24}\s*冠名(?:了)?.*$", "");
        g = Regex.Replace(g, @"\s*恭喜.*$", "");
        g = Regex.Replace(g, @"\s*成功点亮.*$", "");
        g = Regex.Replace(g, @"\s*成为在线观众.*$", "");
        g = Regex.Replace(g, @"\s*欢迎来到直播间.*$", "");
        g = Regex.Replace(g, @"\s*为主播点赞.*$", "");

        // 数量识别顺序（故意不认"999朵玫瑰"紧贴中文的数字）
        int count = 0;
        var mc = Regex.Match(g, @"[\s]*[x×X]\s*(\d{1,4})");
        if (mc.Success) int.TryParse(mc.Groups[1].Value, out count);
        if (count <= 0)
        {
            mc = Regex.Match(g, @"(\d{1,4})\s*个");
            if (mc.Success) int.TryParse(mc.Groups[1].Value, out count);
        }
        if (count <= 0)
        {
            mc = Regex.Match(g, @"^\s*(\d{1,4})\s+(?=\S)");
            if (mc.Success) int.TryParse(mc.Groups[1].Value, out count);
        }

        // 清数量前缀/后缀
        g = Regex.Replace(g, @"^\s*[x×X]\s*\d+\s*", "");
        g = Regex.Replace(g, @"^\s*\d+\s*个\s*", "");
        g = Regex.Replace(g, @"^\s*\d+\s*", "");
        g = Regex.Replace(g, @"\s*[x×X]\s*\d+\s*$", "");
        g = Regex.Replace(g, @"\s*\d+\s*个\s*$", "");
        g = Regex.Replace(g, @"\s*\d+\s*$", "");
        g = g.Trim();
        if (string.IsNullOrEmpty(g)) g = "礼物";
        return (g, count, anchor);
    }

    public static string GetGiftName(string body) => GetGiftInfo(body).name;

    /// <summary>解析一条文本为事件。kind 为空表示普通聊天或未识别。</summary>
    public static ChatEvent Parse(string text)
    {
        var r = new ChatEvent();
        var t = Clean(text);
        if (string.IsNullOrEmpty(t)) return r;

        // 步骤 1: "昵称：内容" 模式（一定优先）
        var mColon = NickColon.Match(t);
        if (mColon.Success)
        {
            r.Nick = mColon.Groups[1].Value.Trim();
            var body = mColon.Groups[2].Value.Trim();
            // 粘连行：昵称含空格且是噪音时取最后一段
            if (r.Nick.Contains(' ') && IsNoisyNick(r.Nick))
            {
                var parts = Regex.Split(r.Nick, @"\s+");
                r.Nick = parts[^1];
            }
            if (Regex.IsMatch(body, @"^(送给了?|送出了)"))
            {
                r.Kind = "gift";
                var gi = GetGiftInfo(body);
                r.Gift = gi.name; r.Count = gi.count; r.Anchor = gi.anchor;
            }
            else if (Regex.IsMatch(body, @"^为主播点赞"))
            {
                r.Kind = "like";
            }
            else if (Regex.IsMatch(body, @"^(关注了主播|加入了粉丝团)"))
            {
                r.Kind = "follow";
            }
            // "分享了直播/推荐了直播" 在"昵称：内容"里只是聊天，不感谢
            return r;
        }

        // 步骤 2: 粉丝团系统播报
        var mf = FansClub1.Match(t);
        if (!mf.Success) mf = FansClub2.Match(t);
        if (mf.Success)
        {
            var nmf = mf.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(nmf) && !IsNoisyNick(nmf))
            {
                r.Kind = "fansclub"; r.Nick = nmf; return r;
            }
        }

        // 步骤 3: 会员系统播报
        var mm = Member1.Match(t);
        if (!mm.Success) mm = Member2.Match(t);
        if (mm.Success && !Regex.IsMatch(t, "送给|送出了|送给了|来了\\s*$"))
        {
            var nmm = Regex.Replace(mm.Groups[1].Value, @"^恭喜\s*", "").Trim();
            if (!string.IsNullOrEmpty(nmm) && !IsNoisyNick(nmm))
            {
                r.Kind = "member"; r.Nick = nmm; return r;
            }
        }

        // 步骤 4: 行首事件模式（按序）
        Match? me = null;
        string kind = "";
        if ((me = Regex.Match(t, @"^(.{1,24}?)\s*来了\s*$")).Success) kind = "welcome";
        else if ((me = Regex.Match(t, @"^(.{1,24}?)\s*进入了直播间")).Success) kind = "welcome";
        else if ((me = Regex.Match(t, @"^(.{1,24}?)\s*送(给|出了?)")).Success) kind = "gift";
        else if ((me = Regex.Match(t, @"^(.{1,24}?)\s*为主播点赞")).Success) kind = "like";
        else if ((me = Regex.Match(t, @"^(.{1,24}?)\s*(关注了主播|加入了粉丝团)")).Success) kind = "follow";
        else if ((me = Regex.Match(t, @"^(.{1,24}?)\s*推荐了?(?:直播(?:间)?|这个直播间)")).Success) kind = "share";

        if (!string.IsNullOrEmpty(kind) && me!.Success)
        {
            var nick = me.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(nick) && !IsNoisyNick(nick))
            {
                r.Kind = kind; r.Nick = nick;
                if (kind == "gift")
                {
                    var gi = GetGiftInfo(t);
                    r.Gift = gi.name; r.Count = gi.count; r.Anchor = gi.anchor;
                }
                return r;
            }
        }

        // 步骤 5: 兜底（前缀播报顶出 24 字窗口时）
        var nm = GetLastNameBefore(t, "送给", "送出了", "送出");
        if (!string.IsNullOrEmpty(nm) && !IsNoisyNick(nm))
        {
            r.Kind = "gift"; r.Nick = nm;
            var gi = GetGiftInfo(t);
            r.Gift = gi.name; r.Count = gi.count; r.Anchor = gi.anchor;
            return r;
        }
        if (Regex.IsMatch(t, @"^(恭喜|欢迎来到直播间)"))
        {
            nm = GetLastNameBefore(t, "来了", "进入了直播间");
            if (!string.IsNullOrEmpty(nm) && !IsNoisyNick(nm))
            {
                r.Kind = "welcome"; r.Nick = nm; return r;
            }
        }
        var nmS = GetLastNameBefore(t, "推荐了直播", "推荐了直播间", "推荐直播");
        if (!string.IsNullOrEmpty(nmS) && !IsNoisyNick(nmS))
        {
            r.Kind = "share"; r.Nick = nmS; return r;
        }

        return r;
    }

    /// <summary>一行多条送礼切分。返回切分后的段（通常 1 段=原行）。</summary>
    public static List<string> SplitGiftRun(string t)
    {
        var matches = Regex.Matches(t, "送给|送出了?");
        var cuts = new List<int>();
        foreach (Match m in matches)
        {
            int p = m.Index;
            if (p <= 0) continue;
            var before = t[..p];
            var mNick = Regex.Match(before, @"([^\s]{1,24})$");
            if (!mNick.Success) continue;
            int st = p - mNick.Length;
            // 昵称长度 <=2 时再往前并一段（"1 7"式昵称）
            if (mNick.Length <= 2)
            {
                var mExtra = Regex.Match(before[..st], @"([0-9A-Za-z]{1,2})\s*$");
                if (mExtra.Success) st = p - mNick.Length - (before.Length - st - mNick.Length) + mExtra.Index;
            }
            if (st <= 0) continue;
            // 必须匹配"送给 主播名 1个礼物"格式才切
            if (!Regex.IsMatch(t[p..], @"送给\s+(?:\S{1,24}\s+)?\d{1,4}\s*个")) continue;
            cuts.Add(st);
        }
        if (cuts.Count == 0) return new List<string> { t };
        cuts.Sort();

        // 头部是系统播报前缀时不切
        var head = t[..cuts[0]];
        if (!string.IsNullOrEmpty(head) && !head.Contains('：') && !head.Contains(':') &&
            !Regex.IsMatch(head, "送给|送出了?|来了|为主播点赞|关注了主播|加入了粉丝团|推荐了?直播"))
        {
            return new List<string> { t };
        }

        var segs = new List<string>();
        if (!string.IsNullOrEmpty(head)) segs.Add(head.Trim());
        for (int i = 0; i < cuts.Count; i++)
        {
            int end = i < cuts.Count - 1 ? cuts[i + 1] : t.Length;
            var seg = t[cuts[i]..end].Trim();
            if (!string.IsNullOrEmpty(seg)) segs.Add(seg);
        }
        return segs.Count > 0 ? segs : new List<string> { t };
    }

    /// <summary>按昵称冒号切分粘连聊天行，并拆事件尾。</summary>
    public static List<string> SplitChatLine(string t)
    {
        // 先切多条送礼
        var giftSegs = SplitGiftRun(t);
        if (giftSegs.Count > 1)
        {
            var all = new List<string>();
            foreach (var g in giftSegs) all.AddRange(SplitChatLine(g));
            return all;
        }

        var matches = Regex.Matches(t, @"(?<=^|\s)([^\s：:]{1,24})[：:]");
        if (matches.Count == 0) return new List<string> { t };

        var preTxt = t[..matches[0].Index];
        bool isBc = Regex.IsMatch(preTxt, "欢迎|恭喜|抖音|主播|直播间|系统|提示|关注|点赞|礼物|粉丝团|加入了|推荐了|分享了|成为|在线观众|TOP") || preTxt.Length > 16;

        var starts = new List<int>();
        if (isBc)
        {
            foreach (Match m in matches) starts.Add(m.Index);
        }
        else
        {
            for (int i = 1; i < matches.Count; i++) starts.Add(matches[i].Index);
        }
        if (starts.Count == 0) return new List<string> { t };

        var segs = new List<string>();
        for (int i = 0; i < starts.Count; i++)
        {
            int end = i < starts.Count - 1 ? starts[i + 1] : t.Length;
            segs.Add(t[starts[i]..end].Trim());
        }

        // 空格昵称修复: "猫尾：是的 1" + "7：在吃了呢" → "猫尾：是的" + "1 7：在吃了呢"
        for (int k = 1; k < segs.Count; k++)
        {
            var mc = Regex.Match(segs[k], @"^([0-9A-Za-z]{1,2})\s*[：:]");
            if (!mc.Success) continue;
            if (!Regex.IsMatch(segs[k - 1], "[：:]")) continue;
            var mp = Regex.Match(segs[k - 1], @"\s([0-9A-Za-z]{1,2})$");
            if (!mp.Success) continue;
            segs[k - 1] = segs[k - 1][..mp.Index].TrimEnd();
            segs[k] = mp.Groups[1].Value + " " + segs[k];
        }

        // 拆事件尾
        var final = new List<string>();
        foreach (var seg in segs)
        {
            if (string.IsNullOrEmpty(seg)) continue;
            var m2 = Regex.Match(seg, @"\s([^\s：:]{1,24})\s*(来了|进入了直播间|为主播点赞了?|关注了主播|加入了粉丝团)\s*$");
            if (m2.Success && m2.Index > 0)
            {
                var pre = seg[..m2.Index];
                if (Regex.IsMatch(pre, "[：:]") && !Regex.IsMatch(pre, @"[：:]\s*$"))
                {
                    final.Add(pre.Trim());
                    final.Add(seg[m2.Index..].Trim());
                    continue;
                }
            }
            final.Add(seg);
        }
        return final.Count > 0 ? final : new List<string> { t };
    }

    /// <summary>清合规提示语。</summary>
    public static string StripCompliance(string s)
    {
        s = Regex.Replace(s, @"\s*欢迎来到直播间[！!]\s*抖音严禁.*$", "");
        s = Regex.Replace(s, @"\s*抖音严禁未成年人.*$", "");
        return s;
    }

    /// <summary>是否是可识别但未感谢的事件播报（用于 [未识别] 日志）。</summary>
    public static bool LooksLikeEvent(string t) =>
        !t.Contains('：') && !t.Contains(':') &&
        Regex.IsMatch(t, "推荐了直播|加入了粉丝团|关注了主播|为主播点赞|送出了|送给|开通了?.{0,6}会员|会员支持榜|来了\\s*$");
}
