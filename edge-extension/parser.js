/* 抖音直播助手 - 事件解析器
 * 逐字移植自 WinUI 版 Services/EventParser.cs（源头为旧版 PowerShell 实测正则）。
 * 挂载到 window.__DYParser，供 content.js 调用。
 */
(function (global) {
  "use strict";

  // 零宽字符 + 不换行空格/全角空格 + 软连字符
  function clean(t) {
    if (t == null) return "";
    return String(t)
      .replace(/[\u200B-\u200F\u202A-\u202E\u2060\uFEFF\u00AD]/g, "")
      .replace(/[\u00A0\u3000]/g, " ")
      .trim();
  }

  const NOISY = /恭喜|成为在线观众|欢迎来到直播间|主播|抖音|直播间|推荐了直播/;
  function isNoisyNick(n) {
    if (!n || !n.trim()) return true;
    return NOISY.test(n);
  }

  // 取事件标记前的最后一个昵称
  function getLastNameBefore(t, markers) {
    for (const mk of markers) {
      const re = new RegExp("(?:^|\\s)([^\\s：:]{1,24})\\s*" + mk.replace(/[.*+?^${}()|[\]\\]/g, "\\$&"));
      const m = re.exec(t);
      if (m) return m[1];
    }
    return "";
  }

  // 解析礼物播报 -> { name, count, anchor }
  function getGiftInfo(body) {
    let g, anchor = "";
    let m = /送给(?:了)?\s*(.+)$/.exec(body);
    const mSend = /送出(?:了)?\s*(.+)$/.exec(body);
    if (m) {
      g = m[1].trim();
      const ma = /^(\S{1,24})\s+(.+)$/.exec(g);
      if (ma) { anchor = ma[1].trim(); g = ma[2].trim(); }
    } else if (mSend) {
      g = mSend[1].trim();
    } else {
      g = body;
    }

    // 切掉粘在礼物名后面的系统播报
    g = g.replace(/\s*[^\s]{1,24}\s*冠名(?:了)?.*$/, "");
    g = g.replace(/\s*恭喜.*$/, "");
    g = g.replace(/\s*成功点亮.*$/, "");
    g = g.replace(/\s*成为在线观众.*$/, "");
    g = g.replace(/\s*欢迎来到直播间.*$/, "");
    g = g.replace(/\s*为主播点赞.*$/, "");

    // 数量识别顺序（故意不认"999朵玫瑰"紧贴中文的数字）
    let count = 0;
    let mc = /[\s]*[x×X]\s*(\d{1,4})/.exec(g);
    if (mc) count = parseInt(mc[1], 10) || 0;
    if (count <= 0) { mc = /(\d{1,4})\s*个/.exec(g); if (mc) count = parseInt(mc[1], 10) || 0; }
    if (count <= 0) { mc = /^\s*(\d{1,4})\s+(?=\S)/.exec(g); if (mc) count = parseInt(mc[1], 10) || 0; }

    // 清数量前缀/后缀
    g = g.replace(/^\s*[x×X]\s*\d+\s*/, "");
    g = g.replace(/^\s*\d+\s*个\s*/, "");
    g = g.replace(/^\s*\d+\s*/, "");
    g = g.replace(/\s*[x×X]\s*\d+\s*$/, "");
    g = g.replace(/\s*\d+\s*个\s*$/, "");
    g = g.replace(/\s*\d+\s*$/, "");
    g = g.trim();
    if (!g) g = "礼物";
    return { name: g, count: count, anchor: anchor };
  }

  // 一行多条送礼切分
  function splitGiftRun(t) {
    const matches = [...t.matchAll(/送给|送出了?/g)];
    const cuts = [];
    for (const m of matches) {
      const p = m.index;
      if (p <= 0) continue;
      const before = t.slice(0, p);
      const mn = /([^\s]{1,24})$/.exec(before);
      if (!mn) continue;
      let st = p - mn[0].length;
      if (mn[0].length <= 2) {
        const me = /([0-9A-Za-z]{1,2})\s*$/.exec(before.slice(0, st));
        if (me) st = p - mn[0].length - (before.length - st - mn[0].length) + me.index;
      }
      if (st <= 0) continue;
      if (!/送给\s+(?:\S{1,24}\s+)?\d{1,4}\s*个/.test(t.slice(p))) continue;
      cuts.push(st);
    }
    if (!cuts.length) return [t];
    cuts.sort((a, b) => a - b);

    const head = t.slice(0, cuts[0]);
    if (head && !head.includes("：") && !head.includes(":") &&
        !/送给|送出了?|来了|为主播点赞|关注了主播|加入了粉丝团|推荐了?直播/.test(head)) {
      return [t];
    }

    const segs = [];
    if (head) segs.push(head.trim());
    for (let i = 0; i < cuts.length; i++) {
      const end = i < cuts.length - 1 ? cuts[i + 1] : t.length;
      const seg = t.slice(cuts[i], end).trim();
      if (seg) segs.push(seg);
    }
    return segs.length ? segs : [t];
  }

  // 按昵称冒号切分粘连聊天行
  function splitChatLine(t) {
    const giftSegs = splitGiftRun(t);
    if (giftSegs.length > 1) {
      const all = [];
      for (const g of giftSegs) all.push(...splitChatLine(g));
      return all;
    }

    const matches = [...t.matchAll(/(?:^|\s)([^\s：:]{1,24})[：:]/g)];
    if (!matches.length) return [t];

    const preTxt = t.slice(0, matches[0].index);
    const isBc = /欢迎|恭喜|抖音|主播|直播间|系统|提示|关注|点赞|礼物|粉丝团|加入了|推荐了|分享了|成为|在线观众|TOP/.test(preTxt) || preTxt.length > 16;

    const starts = [];
    if (isBc) {
      for (const m of matches) starts.push(m.index);
    } else {
      for (let i = 1; i < matches.length; i++) starts.push(matches[i].index);
    }
    if (!starts.length) return [t];

    const segs = [];
    for (let i = 0; i < starts.length; i++) {
      const end = i < starts.length - 1 ? starts[i + 1] : t.length;
      segs.push(t.slice(starts[i], end).trim());
    }

    // 空格昵称修复
    for (let k = 1; k < segs.length; k++) {
      const mc = /^([0-9A-Za-z]{1,2})\s*[：:]/.exec(segs[k]);
      if (!mc) continue;
      if (!/[：:]/.test(segs[k - 1])) continue;
      const mp = /\s([0-9A-Za-z]{1,2})$/.exec(segs[k - 1]);
      if (!mp) continue;
      segs[k - 1] = segs[k - 1].slice(0, mp.index).trimEnd();
      segs[k] = mp[1] + " " + segs[k];
    }

    // 拆事件尾
    const final = [];
    for (const seg of segs) {
      if (!seg) continue;
      const m2 = /\s([^\s：:]{1,24})\s*(来了|进入了直播间|为主播点赞了?|关注了主播|加入了粉丝团)\s*$/.exec(seg);
      if (m2 && m2.index > 0) {
        const pre = seg.slice(0, m2.index);
        if (/[：:]/.test(pre) && !/[：:]\s*$/.test(pre)) {
          final.push(pre.trim());
          final.push(seg.slice(m2.index).trim());
          continue;
        }
      }
      final.push(seg);
    }
    return final.length ? final : [t];
  }

  function stripCompliance(s) {
    s = s.replace(/\s*欢迎来到直播间[！!]\s*抖音严禁.*$/, "");
    s = s.replace(/\s*抖音严禁未成年人.*$/, "");
    return s;
  }

  // 解析一条文本为事件
  function parse(text) {
    const r = { kind: "", nick: "", gift: "", count: 0, anchor: "" };
    const t = clean(text);
    if (!t) return r;

    // 步骤 1: "昵称：内容"
    const mc = /^(.{1,24}?)\s*[：:]([\s\S]*)$/.exec(t);
    if (mc) {
      r.nick = mc[1].trim();
      const body = mc[2].trim();
      if (r.nick.includes(" ") && isNoisyNick(r.nick)) {
        const parts = r.nick.split(/\s+/);
        r.nick = parts[parts.length - 1];
      }
      if (/^(送给了?|送出了)/.test(body)) {
        r.kind = "gift";
        const gi = getGiftInfo(body);
        r.gift = gi.name; r.count = gi.count; r.anchor = gi.anchor;
      } else if (/^为主播点赞/.test(body)) {
        r.kind = "like";
      } else if (/^(关注了主播|加入了粉丝团)/.test(body)) {
        r.kind = "follow";
      }
      return r;
    }

    // 步骤 2: 粉丝团系统播报
    let mf = /(?:^|\s)恭喜\s*(.{1,24}?)\s*成为\s*.{0,12}?第\s*\d+\s*名\s*.{0,20}?成员/.exec(t);
    if (!mf) mf = /(?:^|\s)(?:欢迎)?\s*(.{1,24}?)\s*加入(?:了)?\s*.{0,20}?粉丝团/.exec(t);
    if (mf) {
      const nmf = mf[1].trim();
      if (nmf && !isNoisyNick(nmf)) { r.kind = "fansclub"; r.nick = nmf; return r; }
    }

    // 步骤 3: 会员系统播报
    let mm = /(?:^|\s)\s*(.{1,24}?)\s*开通(?:了)?\s*.{0,8}?会员/.exec(t);
    if (!mm) mm = /(?:^|\s)\s*(.{1,24}?)\s*成为\s*.{0,6}?会员支持榜/.exec(t);
    if (mm && !/送给|送出了|送给了|来了\s*$/.test(t)) {
      const nmm = mm[1].replace(/^恭喜\s*/, "").trim();
      if (nmm && !isNoisyNick(nmm)) { r.kind = "member"; r.nick = nmm; return r; }
    }

    // 步骤 4: 行首事件模式（按序）
    let me = null, kind = "";
    if ((me = /^(.{1,24}?)\s*来了\s*$/.exec(t))) kind = "welcome";
    else if ((me = /^(.{1,24}?)\s*进入了直播间/.exec(t))) kind = "welcome";
    else if ((me = /^(.{1,24}?)\s*送(给|出了?)/.exec(t))) kind = "gift";
    else if ((me = /^(.{1,24}?)\s*为主播点赞/.exec(t))) kind = "like";
    else if ((me = /^(.{1,24}?)\s*(关注了主播|加入了粉丝团)/.exec(t))) kind = "follow";
    else if ((me = /^(.{1,24}?)\s*推荐了?(?:直播(?:间)?|这个直播间)/.exec(t))) kind = "share";

    if (kind && me) {
      const nick = me[1].trim();
      if (nick && !isNoisyNick(nick)) {
        r.kind = kind; r.nick = nick;
        if (kind === "gift") {
          const gi = getGiftInfo(t);
          r.gift = gi.name; r.count = gi.count; r.anchor = gi.anchor;
        }
        return r;
      }
    }

    // 步骤 5: 兜底
    let nm = getLastNameBefore(t, ["送给", "送出了", "送出"]);
    if (nm && !isNoisyNick(nm)) {
      r.kind = "gift"; r.nick = nm;
      const gi = getGiftInfo(t);
      r.gift = gi.name; r.count = gi.count; r.anchor = gi.anchor;
      return r;
    }
    if (/^(恭喜|欢迎来到直播间)/.test(t)) {
      nm = getLastNameBefore(t, ["来了", "进入了直播间"]);
      if (nm && !isNoisyNick(nm)) { r.kind = "welcome"; r.nick = nm; return r; }
    }
    const nmS = getLastNameBefore(t, ["推荐了直播", "推荐了直播间", "推荐直播"]);
    if (nmS && !isNoisyNick(nmS)) { r.kind = "share"; r.nick = nmS; return r; }

    return r;
  }

  function looksLikeEvent(t) {
    return !t.includes("：") && !t.includes(":") &&
      /推荐了直播|加入了粉丝团|关注了主播|为主播点赞|送出了|送给|开通了?.{0,6}会员|会员支持榜|来了\s*$/.test(t);
  }

  global.__DYParser = {
    clean, isNoisyNick, getGiftInfo, splitGiftRun, splitChatLine,
    stripCompliance, parse, looksLikeEvent
  };
})(window);
