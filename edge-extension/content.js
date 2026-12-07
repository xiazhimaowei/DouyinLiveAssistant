/* 抖音直播助手 - 内容脚本（核心引擎）
 * 注入抖音直播间页面，运行在 isolated world，可读写 DOM。
 * 完整移植自 WinUI 版 CaptureEngine + JsScripts，发送改为直接操作输入框。
 */
(function () {
  "use strict";
  if (window.__DY_ASSISTANT_LOADED__) return;
  window.__DY_ASSISTANT_LOADED__ = true;

  const P = window.__DYParser;
  if (!P) { console.error("[抖音直播助手] parser.js 未加载"); return; }

  const FALLBACK_GIFT_TPL = "感谢{昵称}送的{礼物}~";
  const REPLAY_TTL = 1800000;
  const CHAT_TTL = 60000;
  const FLAP_TTL = 8000;

  // ---------- 会话状态 ----------
  const S = {
    running: false,
    cfg: null,
    total: 0,
    sent: 0,
    anchorName: "",
    startedAt: 0,
    minutes: 0,
    lastNick: ""
  };
  const eventSeen = Object.create(null);
  const capHist = Object.create(null);
  const capLast = Object.create(null);
  const sendTimes = [];
  const welcomeTimes = [];
  let lastGroupTs = 0;
  let tplQueue = [];
  let sendGate = false;      // 串行发送锁
  let visCnt = 0;
  let loopTimer = null;
  let nickAlias = {};

  const ts = () => {
    const d = new Date();
    const p = (n) => String(n).padStart(2, "0");
    return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())} ${p(d.getHours())}:${p(d.getMinutes())}:${p(d.getSeconds())}`;
  };
  const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

  // ---------- 日志 ----------
  async function emit(line) {
    console.log("[抖音直播助手]", line);
    try {
      const { logs = [] } = await chrome.storage.local.get("logs");
      logs.push(line);
      const trimmed = logs.length > 500 ? logs.slice(logs.length - 500) : logs;
      await chrome.storage.local.set({ logs: trimmed });
    } catch (e) {}
    try { chrome.runtime.sendMessage({ __dy: "log", line }); } catch (e) {}
  }

  async function setRuntime(patch) {
    try {
      const { runtime = {} } = await chrome.storage.local.get("runtime");
      await chrome.storage.local.set({ runtime: { ...runtime, ...patch } });
    } catch (e) {}
  }

  async function setStatus(text) {
    await setRuntime({ status: text, total: S.total, sent: S.sent, running: S.running });
  }

  // ---------- 配置 ----------
  const CFG_DEFAULTS = {
    autoWelcome: true, autoLike: true, autoGift: true, autoFollow: true,
    limitWelcomeOnly: true, floodSeconds: 10, floodMax: 4, floodMsg: "感谢各位新来的老师",
    limitMax: 5, limitSeconds: 10, dupMinutes: 5, eventDedupSeconds: 120
  };
  async function loadCfg() {
    const { cfg } = await chrome.storage.local.get("cfg");
    S.cfg = { ...CFG_DEFAULTS, ...(cfg || {}) };
    nickAlias = S.cfg.nickAlias || {};
  }

  // ---------- 主播昵称读取（AnchorJs 移植）----------
  function readAnchor() {
    const BAD = /^(抖音|抖音直播|抖音火山版|直播间|正在直播|直播中|首页|全部|推荐|关注|商城)$/;
    function cleanV(v) {
      if (typeof v !== "string") return "";
      v = v.replace(/[\s\u00a0\u3000]+/g, " ").trim();
      if (!v || v.length > 40) return "";
      if (BAD.test(v)) return "";
      return v;
    }
    function fromTitle(t) {
      t = (t || "").replace(/[\s\u00a0\u3000]+/g, " ").trim();
      if (!t) return "";
      t = t.replace(/\s*[-_–—|｜]\s*抖音[\s\S]*$/, "").trim();
      t = t.replace(/\s*[-_–—|｜]\s*$/, "").trim();
      t = t.replace(/^(?:[【\[][^】\]]{0,14}[】\]]\s*)+/, "").trim();
      t = t.replace(/(的抖音直播间|的直播间|的抖音直播|的直播|正在直播|直播中|直播间)\s*$/, "").trim();
      return cleanV(t);
    }
    function deepFind(o, depth) {
      if (!o || typeof o !== "object" || depth > 7) return "";
      if (!Array.isArray(o)) {
        const keys = ["anchorInfo", "anchor_info", "anchor", "owner", "roomOwner", "room_owner"];
        for (const k of keys) {
          const v = o[k];
          if (v && typeof v === "object" && typeof v.nickname === "string") {
            const r = cleanV(v.nickname);
            if (r) return r;
          }
        }
      }
      let n = 0;
      for (const k in o) {
        if (!Object.prototype.hasOwnProperty.call(o, k)) continue;
        if (++n > 800) break;
        const rr = deepFind(o[k], depth + 1);
        if (rr) return rr;
      }
      return "";
    }
    try {
      const els = document.querySelectorAll("script[data-config]");
      for (let i = 0; i < els.length && i < 12; i++) {
        let raw = els[i].getAttribute("data-config");
        if (!raw) continue;
        try {
          if (/%7B|%22/.test(raw)) raw = decodeURIComponent(raw);
          const r = deepFind(JSON.parse(raw), 0);
          if (r) return r;
        } catch (e) {}
      }
      const rd = document.getElementById("RENDER_DATA");
      if (rd && rd.textContent) {
        try {
          let raw2 = rd.textContent;
          if (/%7B|%22/.test(raw2)) raw2 = decodeURIComponent(raw2);
          const r2 = deepFind(JSON.parse(raw2), 0);
          if (r2) return r2;
        } catch (e) {}
      }
      const jels = document.querySelectorAll('script[type="application/json"]');
      for (let j = 0; j < jels.length && j < 12; j++) {
        const txt = jels[j].textContent;
        if (!txt || txt.length > 500000) continue;
        try { const r3 = deepFind(JSON.parse(txt), 0); if (r3) return r3; } catch (e) {}
      }
      const r4 = fromTitle(document.title);
      if (r4) return r4;
      const og = document.querySelector('meta[property="og:title"]');
      if (og && og.getAttribute("content")) {
        const r5 = fromTitle(og.getAttribute("content"));
        if (r5) return r5;
      }
      const sels = ['[data-e2e="live-room-anchor-info"] [data-e2e="anchor-name"]',
        '[data-e2e="anchor-name"]', '[data-e2e="live-room-anchor-info"]',
        '[class*="anchorName"]', '[class*="anchor-name"]'];
      for (const sel of sels) {
        const nodes = document.querySelectorAll(sel);
        for (let q = 0; q < nodes.length && q < 6; q++) {
          const el = nodes[q];
          try { if (el.getBoundingClientRect().top > 600) continue; } catch (e) {}
          const first = (el.innerText || el.textContent || "").split(/\r?\n/)[0];
          const r6 = cleanV(first);
          if (r6) return r6;
        }
      }
    } catch (e) {}
    return "";
  }

  // ---------- 弹幕增量捕获（BuildPollJs 移植）----------
  function poll() {
    if (!window.__capBuf) window.__capBuf = [];
    if (!window.__capLast) window.__capLast = {};
    if (!window.__capHist) window.__capHist = {};
    const g = window;
    const SEL = '[class*="chatroom___item"], [data-e2e="chat-message-item"]';
    const b = document.querySelector('[class*="dy-account-close"]');
    if (b) { try { b.click(); } catch (e) {} }
    const EVENT_TTL = 5 * 60 * 1000;

    function norm(t) { return ("" + (t || "")).replace(/\s+/g, " ").trim(); }
    function isEvent(s) { return /(送出了|送给|为主播点赞|关注了主播|加入了粉丝团|开通了?.{0,6}会员|会员支持榜|成为在线观众|来了$)/.test(s); }
    function txtOf(el) {
      try {
        const raw = el.innerText || "", parts = raw.split(/\r?\n/), out = [];
        for (const p0 of parts) {
          const p = p0.replace(/[ \t\u00a0\u3000]+/g, " ").trim();
          if (p) out.push(p);
        }
        return out.join("\n");
      } catch (e) { return ""; }
    }
    function splitOneLine(t) {
      const re = /(?:^|\s)([^\s：:]{1,24})[：:]/g;
      const idxs = [];
      let m;
      while ((m = re.exec(t)) !== null) idxs.push(m.index + m[0].length - 1 - m[1].length);
      if (!idxs.length) return [t];
      const pre = idxs[0] > 0 ? t.slice(0, idxs[0]).trim() : "";
      const isBc = /欢迎|恭喜|抖音|主播|直播间|系统|提示|关注|点赞|礼物|粉丝团|加入了|推荐了|分享了|成为|在线观众|TOP/.test(pre) || pre.length > 16;
      const starts = [0];
      if (pre && isBc) { for (const i of idxs) starts.push(i); }
      else { for (let k = 1; k < idxs.length; k++) starts.push(idxs[k]); }
      const segs = [];
      for (let i = 0; i < starts.length; i++) {
        const en = i < starts.length - 1 ? starts[i + 1] : t.length;
        segs.push(t.slice(starts[i], en).trim());
      }
      for (let k = 1; k < segs.length; k++) {
        const mc = /^([0-9A-Za-z]{1,2})\s*[：:]/.exec(segs[k]);
        if (!mc) continue;
        if (!/[：:]/.test(segs[k - 1])) continue;
        const mp = /\s([0-9A-Za-z]{1,2})$/.exec(segs[k - 1]);
        if (!mp) continue;
        segs[k - 1] = segs[k - 1].slice(0, mp.index).replace(/\s+$/, "");
        segs[k] = mp[1] + " " + segs[k];
      }
      return segs;
    }
    function splitSegs(t) {
      const lines = ("" + (t || "")).split("\n"), out = [];
      for (const ln0 of lines) {
        const ln = ln0.trim();
        if (!ln) continue;
        for (const s of splitOneLine(ln)) if (s) out.push(s);
      }
      return out.length ? out : [t];
    }

    const nodes = [];
    const list = document.querySelectorAll(SEL);
    for (const el of list) {
      const t0 = txtOf(el);
      if (t0) nodes.push({ el, t: t0 });
    }
    function isWrapper(a) {
      if (!a.el || typeof a.el.contains !== "function") return false;
      for (const o of nodes) {
        if (o.el === a.el) continue;
        if (o.t.length >= a.t.length * 0.5) continue;
        try { if (a.el.contains(o.el)) return true; } catch (e) {}
      }
      return false;
    }
    const cand = [], batchSeen = Object.create(null);
    function addCand(s0) {
      let s = "" + (s0 || "");
      if (s.indexOf("\n") >= 0) {
        for (const l of s.split("\n")) if (l.trim()) addCand(l);
        return;
      }
      s = norm(s);
      if (!s || s.length > 300) return;
      const evs = s.match(/送给|送出了|来了|为主播点赞|关注了主播|加入了粉丝团/g);
      if (s.indexOf("：") < 0 && s.indexOf(":") < 0 && evs && evs.length > 1) return;
      if (batchSeen[s]) return;
      batchSeen[s] = 1;
      cand.push(s);
    }
    for (const nd of nodes) {
      if (isWrapper(nd)) continue;
      const prev = nd.el.__capText || "";
      if (prev === nd.t) continue;
      nd.el.__capText = nd.t;
      let segs = [];
      if (!prev) segs = splitSegs(nd.t);
      else if (nd.t.indexOf(prev) === 0) segs = splitSegs(nd.t.slice(prev.length));
      else {
        for (const s0 of splitSegs(nd.t)) {
          if (!s0) continue;
          if (prev.indexOf(s0) >= 0) continue;
          segs.push(s0);
        }
      }
      for (const s of segs) addCand(s);
    }
    const now = Date.now();
    let stale = 0;
    for (const s of cand) { const h0 = g.__capHist[s]; if (h0 && now - h0 < REPLAY_TTL) stale++; }
    if (cand.length >= 2 && stale >= 2) {
      const kept = [];
      for (const s of cand) {
        const hh = g.__capHist[s];
        if (hh && now - hh < REPLAY_TTL) g.__capHist[s] = now;
        else kept.push(s);
      }
      cand.length = 0;
      for (const s of kept) cand.push(s);
    }
    for (const s of cand) {
      const win = isEvent(s) ? EVENT_TTL : CHAT_TTL;
      const h = g.__capHist[s];
      if (h && now - h < win) { g.__capHist[s] = now; continue; }
      const lz = g.__capLast[s];
      if (lz && now - lz < FLAP_TTL) { g.__capHist[s] = now; continue; }
      g.__capLast[s] = now;
      g.__capHist[s] = now;
      g.__capBuf.push(s);
      if (g.__capBuf.length > 800) g.__capBuf.splice(0, g.__capBuf.length - 800);
    }
    const lim = now - REPLAY_TTL, keep = Object.create(null);
    for (const k in g.__capHist) if (g.__capHist[k] >= lim) keep[k] = g.__capHist[k];
    if (Object.keys(keep).length > 5000) {
      const lim2 = now - 180000, keep2 = Object.create(null);
      for (const k in keep) if (keep[k] >= lim2) keep2[k] = keep[k];
      g.__capHist = keep2;
    } else g.__capHist = keep;
    for (const k in g.__capLast) if (now - g.__capLast[k] > 120000) delete g.__capLast[k];
    const out = g.__capBuf.splice(0, g.__capBuf.length);
    return out;
  }

  // ---------- 发送（直接操作输入框，比 CDP 更可靠）----------
  function focusInput() {
    const docs = [document];
    const frs = document.querySelectorAll("iframe");
    for (const fr of frs) { try { if (fr.contentDocument) docs.push(fr.contentDocument); } catch (e) {} }
    for (const d of docs) {
      const el = d.querySelector('[data-e2e="chat-input"]') ||
        d.querySelector("textarea[placeholder]") ||
        d.querySelector('[contenteditable="true"]');
      if (el) {
        const ph = el.getAttribute("placeholder") || el.getAttribute("data-placeholder") || "";
        if (/登录|扫码|login/.test(ph)) return "NEED_LOGIN";
        try { el.focus(); } catch (e) {}
        window.__dyInput = el;
        return "FOCUSED";
      }
    }
    return "NO_INPUT";
  }

  function readInput() {
    const el = window.__dyInput;
    if (!el) return "";
    const v = el.isContentEditable ? (el.innerText || el.textContent || "") : (el.value !== undefined ? el.value : "");
    return v.replace(/[\u200b\u200c\u200d\ufeff]/g, "").trim();
  }

  // 获取输入框所在 document 的 window（可能是 iframe）
  function inputView() {
    const el = window.__dyInput;
    return (el && el.ownerDocument && el.ownerDocument.defaultView) || window;
  }

  // 全选并清空输入框（用 execCommand 产生可信事件，正确通知框架）
  function clearInput(el) {
    el.focus();
    try {
      const view = inputView();
      const sel = view.getSelection();
      const range = el.ownerDocument.createRange();
      range.selectNodeContents(el);
      sel.removeAllRanges();
      sel.addRange(range);
      el.ownerDocument.execCommand("delete", false);
    } catch (e) {
      if (el.isContentEditable) el.textContent = "";
      else el.value = "";
    }
  }

  // 用 execCommand insertText 输入：产生 isTrusted=true 的 input 事件，React/Vue 受控组件能正确同步
  function insertText(el, text) {
    el.focus();
    try {
      const view = inputView();
      const sel = view.getSelection();
      const range = el.ownerDocument.createRange();
      range.selectNodeContents(el);
      sel.removeAllRanges();
      sel.addRange(range);
    } catch (e) {}
    let ok = false;
    try { ok = el.ownerDocument.execCommand("insertText", false, text); } catch (e) {}
    if (!ok) {
      // 兜底：直接赋值 + InputEvent（兼容性稍差）
      if (el.isContentEditable) el.textContent = text;
      else {
        const proto = el.tagName === "TEXTAREA" ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
        const setter = Object.getOwnPropertyDescriptor(proto, "value") && Object.getOwnPropertyDescriptor(proto, "value").set;
        if (setter) setter.call(el, text); else el.value = text;
      }
      try { el.dispatchEvent(new InputEvent("input", { bubbles: true, composed: true, data: text })); }
      catch (e) { el.dispatchEvent(new Event("input", { bubbles: true, composed: true })); }
    }
  }

  // 查找真实的"发送"按钮（抖音 DOM 结构可能变化，用多重选择器兜底）
  function findSendButton() {
    const docs = [document];
    for (const fr of document.querySelectorAll("iframe")) {
      try { if (fr.contentDocument) docs.push(fr.contentDocument); } catch (e) {}
    }
    const sels = [
      '[data-e2e="chat-input-send-button"]',
      '[data-e2e*="send"]',
      'button[aria-label*="发送"]',
      'button[title*="发送"]',
      '[class*="sendBtn"]',
      '[class*="send-btn"]'
    ];
    for (const d of docs) {
      for (const s of sels) {
        try {
          const el = d.querySelector(s);
          if (el && typeof el.click === "function") return el;
        } catch (e) {}
      }
      // 按钮文案兜底
      try {
        const btns = d.querySelectorAll("button");
        for (const b of btns) {
          const t = (b.innerText || b.textContent || "").trim();
          if (/^(发送|send)$/i.test(t)) return b;
        }
      } catch (e) {}
    }
    return null;
  }

  function pressEnter(el) {
    const opts = { key: "Enter", code: "Enter", keyCode: 13, which: 13, bubbles: true, composed: true, cancelable: true };
    try {
      const view = inputView();
      el.dispatchEvent(new view.KeyboardEvent("keydown", opts));
      el.dispatchEvent(new view.KeyboardEvent("keypress", opts));
      el.dispatchEvent(new view.KeyboardEvent("keyup", opts));
    } catch (e) {
      try {
        el.dispatchEvent(new KeyboardEvent("keydown", opts));
        el.dispatchEvent(new KeyboardEvent("keyup", opts));
      } catch (e2) {}
    }
  }

  // 通过后台 CDP 发送（isTrusted=true 的真实输入，抖音前端必然响应）
  // 旧方案：content script 派发的合成键盘事件 isTrusted=false，被抖音忽略 → BLOCKED
  function cdpSend(text) {
    return new Promise((resolve) => {
      let settled = false;
      const done = (v) => { if (!settled) { settled = true; resolve(v); } };
      try {
        chrome.runtime.sendMessage({ __dyCmd: "cdpSend", text }, (r) => {
          done(r && r.result ? r.result : "NO_RESP");
        });
      } catch (e) {
        done("MSG_ERR:" + String(e.message || e).slice(0, 30));
      }
      // 超时兜底：CDP 链路卡住时不能永久占用发送锁
      setTimeout(() => done("TIMEOUT"), 5000);
    });
  }

  async function sendMessage(text) {
    if (sendGate) return "BUSY";
    sendGate = true;
    try {
      let r = await cdpSend(text);
      // CDP 链路不可用（如调试器附加失败）时，回退到页面内操作
      if (r === "ATTACH_FAIL" || r === "NO_TAB" || r === "NO_RESP" || r === "MSG_ERR" || r === "TIMEOUT") {
        r = await sendMessageFallback(text);
      }
      if (r === "BLOCKED") {
        await emit(`[${ts()}] [发送诊断] CDP 已输入但发送被拦截; 请确认直播间输入框可正常手动发消息`);
      }
      return r;
    } catch (e) {
      return "ERR:" + String(e.message || e).slice(0, 40);
    } finally {
      sendGate = false;
    }
  }

  // 回退方案：页面内直接操作（execCommand 可信输入 + 点击发送按钮）
  async function sendMessageFallback(text) {
    try {
      const focus = focusInput();
      if (focus !== "FOCUSED") return focus;
      const el = window.__dyInput;
      clearInput(el);
      insertText(el, text);
      await sleep(150);
      const got = readInput().replace(/\s+/g, "");
      const want = text.replace(/\s+/g, "");
      if (got !== want) { clearInput(el); insertText(el, text); await sleep(150); }
      const btn = findSendButton();
      if (btn) {
        try { btn.click(); } catch (e) {}
        await sleep(350);
        if (!readInput()) return "OK";
      }
      pressEnter(el);
      await sleep(400);
      return readInput() ? "BLOCKED" : "OK";
    } catch (e) {
      return "ERR:" + String(e.message || e).slice(0, 40);
    }
  }

  // ---------- Toast（页面内浮层，非弹窗）----------
  function toast(msg, type) {
    let box = document.getElementById("__dy_toast_box");
    if (!box) {
      box = document.createElement("div");
      box.id = "__dy_toast_box";
      box.style.cssText = "position:fixed;right:20px;bottom:20px;z-index:2147483647;display:flex;flex-direction:column;gap:10px;pointer-events:none;font-family:'Segoe UI Variable','Segoe UI',system-ui,sans-serif;";
      (document.body || document.documentElement).appendChild(box);
    }
    const card = document.createElement("div");
    const color = type === "error" ? "#c42b1c" : type === "warn" ? "#9d5d00" : "#0f6cbd";
    card.style.cssText = `min-width:220px;max-width:360px;padding:12px 16px;background:rgba(248,248,248,0.96);color:#1a1a1a;border-left:4px solid ${color};border-radius:8px;box-shadow:0 6px 20px rgba(0,0,0,0.22);font-size:13px;line-height:1.5;backdrop-filter:blur(8px);pointer-events:auto;`;
    card.textContent = msg;
    box.appendChild(card);
    setTimeout(() => {
      card.style.transition = "opacity .35s, transform .35s";
      card.style.opacity = "0";
      card.style.transform = "translateY(8px)";
      setTimeout(() => card.remove(), 380);
    }, 3200);
  }

  // ---------- 话术选择（PickReply 移植）----------
  function pickReply(kind, nick, giftName, count, anchor) {
    const cfg = S.cfg;
    let list = [];
    const replies = cfg[kind];
    if (Array.isArray(replies)) list = replies.filter((s) => s && String(s).trim());
    if (kind === "fansclub" && !list.length) list = ["感谢{昵称}加入粉丝团"];
    if (kind === "share" && !list.length) list = ["感谢{昵称}的推荐"];
    if (kind === "member" && !list.length) list = ["感谢{昵称}开通月度会员"];
    if (!list.length && kind !== "gift") return null;
    let fallback = false;
    if (!list.length) { fallback = true; list = [FALLBACK_GIFT_TPL]; }

    if (!anchor) list = list.filter((s) => !/\{(?:主播|主播名|收礼主播)\}/.test(s));
    if (count <= 0) list = list.filter((s) => !/\{(?:数量|个数)\}/.test(s));
    if (!list.length) {
      if (kind === "gift") { fallback = true; list = [FALLBACK_GIFT_TPL]; }
      else return null;
    }

    let tpl = list[Math.floor(Math.random() * list.length)];
    tpl = tpl.replace(/\s*\{昵称\}\s*/g, nick);
    tpl = tpl.replace(/\s*\{(?:礼物|礼品)\}\s*/g, giftName || "礼物");
    if (count > 0) tpl = tpl.replace(/\s*\{(?:数量|个数)\}\s*/g, String(count));
    if (anchor) tpl = tpl.replace(/\s*\{(?:主播|主播名|收礼主播)\}\s*/g, anchor);
    return { text: tpl.trim(), fallback };
  }

  function kindName(kind) {
    return ({ fansclub: "粉丝团", share: "推荐", member: "会员" })[kind] || kind;
  }
  function getDisplayNick(n) {
    if (!n) return n;
    const v = nickAlias[n];
    return (v && String(v).trim()) ? v : n;
  }
  function canSend() {
    const cfg = S.cfg;
    if (!cfg.limitMax || !cfg.limitSeconds) return true;
    const now = Date.now();
    while (sendTimes.length && now - sendTimes[0] > cfg.limitSeconds * 1000) sendTimes.shift();
    if (sendTimes.length >= cfg.limitMax) return false;
    sendTimes.push(now);
    return true;
  }

  // 串行发送队列（避免多条并发抢输入框）
  const outQueue = [];
  let pumping = false;
  async function pumpQueue() {
    if (pumping) return;
    pumping = true;
    while (outQueue.length) {
      const item = outQueue.shift();
      if (!item) continue;
      const r = await sendMessage(item.text);
      if (r === "OK") {
        S.sent++;
        await emit(`[${ts()}] [自动-${item.label}] → ${item.text}`);
      } else {
        await emit(`[${ts()}] [自动-${item.label} 未发出: ${r}] → ${item.text}`);
      }
      await setStatus("正在监听...");
    }
    pumping = false;
  }
  function enqueueSend(text, label) {
    outQueue.push({ text, label });
    pumpQueue();
  }

  // ---------- 自动感谢决策（HandleAutoReply 移植）----------
  async function handleAutoReply(text) {
    const cfg = S.cfg;
    const ev = P.parse(text);
    if (!ev.kind) {
      if (P.looksLikeEvent(text)) await emit(`[${ts()}] [未识别] ${text}`);
      const m = /^(.{1,24}?)\s*[：:]/.exec(text);
      if (m) S.lastNick = m[1].replace(/ /g, "");
      return;
    }
    if (ev.count < 0) ev.count = 0;
    const nickRaw = (ev.nick || "").replace(/ /g, "");
    const display = getDisplayNick(nickRaw);
    const nickTag = display === nickRaw ? display : `${display}(${nickRaw})`;

    const enabled = ({ welcome: cfg.autoWelcome, like: cfg.autoLike, gift: cfg.autoGift,
      follow: cfg.autoFollow, fansclub: cfg.autoFollow, share: cfg.autoFollow, member: cfg.autoFollow })[ev.kind];
    if (!enabled) return;

    const nick = display || "朋友";

    // 事件级去重
    const dedupSec = (ev.kind === "welcome" || ev.kind === "like")
      ? Math.max(0, cfg.dupMinutes || 0) * 60
      : (cfg.eventDedupSeconds || 120);
    const eKey = `${ev.kind}|${nickRaw}|${ev.gift}|${ev.anchor}`;
    const now = Date.now();
    if (eventSeen[eKey] && dedupSec > 0) {
      const passed = Math.floor((now - eventSeen[eKey]) / 1000);
      if (passed < dedupSec) {
        let tag = "";
        if (ev.gift) tag = " · " + ev.gift + (ev.count > 1 ? ` x${ev.count}` : "");
        if (ev.anchor) tag += " @" + ev.anchor;
        await emit(`[${ts()}] [重复跳过] ${kindName(ev.kind)} ← ${nickTag}${tag} (${dedupSec}秒内已处理过, 距上次 ${passed}秒)`);
        return;
      }
    }
    eventSeen[eKey] = now;
    if (Object.keys(eventSeen).length > 400) {
      for (const k of Object.keys(eventSeen)) if (now - eventSeen[k] > Math.max(dedupSec, 300) * 1000) delete eventSeen[k];
    }

    // 入场合并
    if (cfg.limitWelcomeOnly && ev.kind === "welcome") {
      const fsec = cfg.floodSeconds > 0 ? cfg.floodSeconds : 10;
      const fmax = cfg.floodMax > 0 ? cfg.floodMax : 4;
      while (welcomeTimes.length && now - welcomeTimes[0] > fsec * 1000) welcomeTimes.shift();
      welcomeTimes.push(now);
      if (welcomeTimes.length > fmax) {
        if (now - lastGroupTs >= fsec * 1000) {
          if (canSend()) {
            const msg = (cfg.floodMsg || "感谢各位新来的老师").replace(/\{时间\}/g, new Date().toTimeString().slice(0, 5));
            enqueueSend(msg, "入场群发");
          } else await emit(`[${ts()}] [限流跳过] 入场群发`);
          lastGroupTs = now;
        } else await emit(`[${ts()}] [入场合并] ${fsec}秒内入场已超${fmax}人, 跳过逐个感谢 ← ${nickTag}`);
        return;
      }
    }

    const picked = pickReply(ev.kind, nick, ev.gift, ev.count, ev.anchor);
    if (!picked) {
      const miss = [];
      if (!ev.anchor) miss.push("收礼主播");
      if (ev.count <= 0) miss.push("礼物数量");
      const why = miss.length ? "话术都要" + miss.join("和") + ", 本次播报没读到, 未发送" : "该类事件的感谢语为空, 未发送";
      await emit(`[${ts()}] [无话术] ${kindName(ev.kind)} ← ${nickTag} (${why})`);
      return;
    }

    if (!(cfg.limitWelcomeOnly && ev.kind !== "welcome")) {
      if (!canSend()) { await emit(`[${ts()}] [限流跳过] ${kindName(ev.kind)} ← ${nickTag}`); return; }
    }

    const label = picked.fallback ? kindName(ev.kind) + " 保底" : kindName(ev.kind);
    enqueueSend(picked.text, label);
  }

  // ---------- 行处理 ----------
  async function processLine(rawLine) {
    for (const seg0 of P.splitChatLine(rawLine)) {
      const seg = P.stripCompliance(seg0);
      if (!seg.trim()) continue;
      S.total++;
      await emit(`[${ts()}] ${seg}`);
      await handleAutoReply(seg);
    }
  }

  // ---------- 主循环 ----------
  async function tick() {
    if (!S.running) return;
    try {
      // 时长限制
      if (S.minutes > 0 && Date.now() - S.startedAt >= S.minutes * 60000) {
        await stopEngine("已到达设定时长");
        return;
      }
      // 结束检测
      const body = (document.body ? document.body.innerText : "").slice(0, 3000);
      if (/直播已?结束|该内容暂时无法|找不到/.test(body)) {
        await stopEngine("直播间已结束或不存在");
        return;
      }
      // 拉弹幕
      const lines = poll();
      for (const line of lines) {
        if (!S.running) break;
        await processLine(line);
      }
      await setStatus(`正在监听... (捕获 ${S.total} / 已感谢 ${S.sent})`);
    } catch (e) {
      // 单轮异常不影响循环
    }
  }

  async function startEngine(opts) {
    if (S.running) return;
    await loadCfg();
    S.total = 0; S.sent = 0; S.lastNick = "";
    S.minutes = opts && opts.minutes > 0 ? opts.minutes : 0;
    S.startedAt = Date.now();
    S.anchorName = "";
    for (const k of Object.keys(eventSeen)) delete eventSeen[k];
    for (const k of Object.keys(capHist)) delete capHist[k];
    for (const k of Object.keys(capLast)) delete capLast[k];
    sendTimes.length = 0; welcomeTimes.length = 0; lastGroupTs = 0;
    outQueue.length = 0; tplQueue = [];
    window.__capBuf = []; window.__capLast = {}; window.__capHist = {};

    S.running = true;
    // toast 只走广播链路（→ background → __toast storage → panel 显示），避免重复
    try { chrome.runtime.sendMessage({ __dy: "toast", msg: "已开始捕获弹幕", type: "ok" }); } catch (e) {}
    await emit(`[${ts()}] ===== 开始捕获 =====`);
    await emit(`[${ts()}] 目标: ${location.href}`);
    const on = [];
    if (S.cfg.autoWelcome) on.push("欢迎");
    if (S.cfg.autoLike) on.push("点赞");
    if (S.cfg.autoGift) on.push("送礼");
    if (S.cfg.autoFollow) on.push("关注/粉丝团/推荐/会员");
    await emit(`[${ts()}] 自动感谢已开启: ${on.join("/") || "无"}`);

    // 主播昵称（首屏 + 重试）
    S.anchorName = readAnchor() || "";
    if (!S.anchorName) {
      for (let i = 0; i < 3; i++) {
        await sleep(1500);
        S.anchorName = readAnchor() || "";
        if (S.anchorName) break;
      }
    }
    if (S.anchorName) {
      await emit(`[${ts()}] [主播] ${S.anchorName}`);
      await setRuntime({ anchor: S.anchorName, url: location.href });
    } else {
      await emit(`[${ts()}] [主播] 未读到昵称 (页面标题: ${document.title})`);
    }

    if (loopTimer) clearInterval(loopTimer);
    loopTimer = setInterval(tick, 1000);
    await setStatus("正在监听...");
  }

  async function stopEngine(reason) {
    if (!S.running && !loopTimer) return;
    S.running = false;
    if (loopTimer) { clearInterval(loopTimer); loopTimer = null; }
    await emit(`[${ts()}] ===== 已停止${reason ? " (" + reason + ")" : ""} ===== 捕获${S.total} / 感谢${S.sent}`);
    await setRuntime({ running: false });
    await setStatus(reason || "已停止");
    try { chrome.runtime.sendMessage({ __dy: "toast", msg: "已停止捕获", type: "warn" }); } catch (e) {}
  }

  // ---------- 手动模板发送 ----------
  function enqueueTemplate(text) {
    if (!text) return;
    enqueueSend(text, "模板");
  }

  // ---------- 消息监听（来自 panel / background）----------
  chrome.runtime.onMessage.addListener((msg, sender, reply) => {
    if (!msg || !msg.__dyCmd) return;
    switch (msg.__dyCmd) {
      case "ping":
        reply({ ok: true, running: S.running, url: location.href });
        break;
      case "start":
        startEngine({ minutes: msg.minutes }).then(() => reply({ ok: true }));
        return true;
      case "stop":
        stopEngine("手动停止").then(() => reply({ ok: true }));
        return true;
      case "template":
        enqueueTemplate(msg.text);
        reply({ ok: true });
        break;
      case "anchor":
        reply({ anchor: S.anchorName || readAnchor() });
        break;
      default:
        break;
    }
  });

  // 保活 service worker，稳定 CDP 连接（避免反复 attach 导致"正在调试"横幅闪烁）
  setInterval(() => {
    try { chrome.runtime.sendMessage({ __dyKeepAlive: true }, () => {}); } catch (e) {}
  }, 20000);

  // ---------- 存储变化：配置热更新 ----------
  chrome.storage.onChanged.addListener((changes, area) => {
    if (area !== "local") return;
    if (changes.cfg) {
      S.cfg = changes.cfg.newValue || {};
      nickAlias = S.cfg.nickAlias || {};
    }
    if (changes.runtime && changes.runtime.newValue) {
      // 若 panel 写入了 running=false 命令，停止
    }
  });

  // 启动时先加载配置与运行状态
  (async () => {
    await loadCfg();
    // 不自动开始，需 panel 明确指令
  })();
})();
