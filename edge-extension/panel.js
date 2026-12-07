/* 抖音直播助手 - 侧边栏面板逻辑（单页应用，页面切换无弹窗） */
(function () {
  "use strict";
  const $ = (id) => document.getElementById(id);

  // ---------- 默认配置（与 background 保持一致）----------
  const DEFAULT_CFG = {
    welcome: ["欢迎{昵称}来到直播间~", "欢迎新朋友{昵称}~", "{昵称}来啦,欢迎欢迎~", "直播间欢迎你,{昵称}~"],
    like: ["感谢{昵称}的点赞~", "谢谢{昵称}点赞支持~", "{昵称}的点赞收到啦,感谢支持~"],
    gift: ["感谢{昵称}送的{礼物}~", "感谢{昵称}送的{数量}个{礼物}~", "感谢{昵称}给{主播}送的{数量}个{礼物}~", "谢谢{昵称}的{数量}个{礼物},{主播}收到啦~", "感谢{昵称}送出的{礼物},比心~"],
    follow: ["感谢{昵称}的关注~", "谢谢{昵称}关注,期待常来~", "感谢{昵称}加入粉丝团,爱你哟~"],
    fansclub: ["感谢{昵称}加入粉丝团"],
    share: ["感谢{昵称}的推荐"],
    member: ["感谢{昵称}开通月度会员"],
    tpls: ["欢迎来到{}的直播间,现在正在演唱的是{}", "感谢{}送出的{}"],
    tpl1: "欢迎来到{}的直播间,现在正在演唱的是{}",
    tpl2: "感谢{}送出的{}",
    limitWelcomeOnly: true, floodSeconds: 10, floodMax: 4, floodMsg: "感谢各位新来的老师",
    limitMax: 5, limitSeconds: 10, dupMinutes: 5, eventDedupSeconds: 120,
    nickAlias: {}, autoWelcome: true, autoLike: true, autoGift: true, autoFollow: true
  };

  const LIST_KEYS = ["welcome", "like", "gift", "follow", "fansclub", "share", "member"];
  let CFG = null;
  let HISTORY = [];
  let liveTabId = null;      // 当前抖音直播间标签页
  let liveUrl = "";
  let liveIsRoom = false;    // 是否为真正的直播间页面

  function sleep(ms) { return new Promise((r) => setTimeout(r, ms)); }

  // ---------- Toast（页面内浮层，非弹窗）----------
  function toast(msg, type) {
    const host = $("toastHost");
    const el = document.createElement("div");
    el.className = "toast" + (type ? " " + type : "");
    el.textContent = msg;
    host.appendChild(el);
    setTimeout(() => {
      el.style.transition = "opacity .3s, transform .3s";
      el.style.opacity = "0";
      el.style.transform = "translateY(10px)";
      setTimeout(() => el.remove(), 320);
    }, 2600);
  }

  // ---------- 页面切换 ----------
  function initNav() {
    document.querySelectorAll(".nav-item").forEach((btn) => {
      btn.addEventListener("click", () => {
        document.querySelectorAll(".nav-item").forEach((b) => b.classList.remove("active"));
        document.querySelectorAll(".view").forEach((v) => v.classList.remove("active"));
        btn.classList.add("active");
        $("view-" + btn.dataset.view).classList.add("active");
        if (btn.dataset.view === "log") renderLog();
        if (btn.dataset.view === "history") renderHistory();
      });
    });
  }

  // ---------- 直播间 URL 判定 ----------
  // 真正的直播间：live.douyin.com/<数字> 或 www.douyin.com/live/<数字>
  function isLiveRoomUrl(url) {
    if (!url) return false;
    return /^https?:\/\/live\.douyin\.com\/\d/.test(url) ||
           /^https?:\/\/www\.douyin\.com\/live\/\d/.test(url);
  }

  // ---------- 查找直播间标签页 ----------
  async function findLiveTab() {
    const tabs = await chrome.tabs.query({});
    // 优先选真正的直播间标签页
    let tab = tabs.find((t) => isLiveRoomUrl(t.url || ""));
    let isRoom = true;
    if (!tab) {
      // 没有直播间，退回任意抖音页面（用于给出准确提示）
      tab = tabs.find((t) => /douyin\.com/.test(t.url || ""));
      isRoom = false;
    }
    liveTabId = tab ? tab.id : null;
    liveUrl = tab ? tab.url : "";
    liveIsRoom = isRoom;
    return tab;
  }

  // ---------- 确保内容脚本已注入（无需用户手动刷新）----------
  async function ensureInjected(tabId) {
    if (!tabId) return false;
    // 先探测是否已注入
    try {
      const r = await chrome.tabs.sendMessage(tabId, { __dyCmd: "ping" });
      if (r && r.ok) return true;
    } catch (e) {}
    // 未注入则用 API 主动注入（扩展刚加载/刚重新加载时）
    try {
      await chrome.scripting.executeScript({
        target: { tabId },
        files: ["parser.js", "content.js"]
      });
      await sleep(250);
      const r2 = await chrome.tabs.sendMessage(tabId, { __dyCmd: "ping" });
      return !!(r2 && r2.ok);
    } catch (e) {
      return false;
    }
  }

  async function pingContent() {
    await findLiveTab();
    if (!liveTabId) {
      $("roomUrl").textContent = "未检测到抖音页面";
      $("roomAnchor").textContent = "—";
      $("roomHint").textContent = "请先在 Edge 中打开抖音直播间（live.douyin.com/房间号），再打开本面板。";
      updateRunningUI(false);
      return false;
    }
    $("roomUrl").textContent = liveUrl;
    if (!liveIsRoom) {
      $("roomAnchor").textContent = "—";
      $("roomHint").textContent = "当前是抖音普通页面（如精选/首页），不是直播间。请打开 live.douyin.com/房间号 的直播间。";
      updateRunningUI(false);
      return false;
    }
    const injected = await ensureInjected(liveTabId);
    if (!injected) {
      $("roomHint").textContent = "脚本注入失败，请刷新直播间页面后重试。";
      return false;
    }
    try {
      const r = await chrome.tabs.sendMessage(liveTabId, { __dyCmd: "ping" });
      if (r && r.anchor) $("roomAnchor").textContent = r.anchor;
      updateRunningUI(!!(r && r.running));
      $("roomHint").textContent = "已识别直播间，可以开始捕获。";
      return true;
    } catch (e) {
      $("roomHint").textContent = "脚本未就绪，请刷新直播间页面后重试。";
      return false;
    }
  }

  // ---------- 运行按钮状态 ----------
  function updateRunningUI(running) {
    $("startBtn").disabled = running;
    $("stopBtn").disabled = !running;
    const pill = $("statusPill");
    pill.classList.toggle("on", running);
    $("statusText").textContent = running ? "捕获中" : "未启动";
  }

  async function refreshRuntime() {
    const { runtime = {} } = await chrome.storage.local.get("runtime");
    $("cntTotal").textContent = runtime.total || 0;
    $("cntSent").textContent = runtime.sent || 0;
    if (runtime.anchor) $("roomAnchor").textContent = runtime.anchor;
    if (typeof runtime.running === "boolean") updateRunningUI(runtime.running);
  }

  // ---------- 控制指令 ----------
  async function sendCmd(cmd) {
    await findLiveTab();
    if (!liveTabId) { toast("请先打开抖音直播间页面", "warn"); return null; }
    if (!liveIsRoom) { toast("当前是抖音普通页面，请打开直播间后再操作", "warn"); return null; }
    const injected = await ensureInjected(liveTabId);
    if (!injected) { toast("无法注入脚本，请刷新直播间页面后重试", "error"); return null; }
    try {
      return await chrome.tabs.sendMessage(liveTabId, cmd);
    } catch (e) {
      toast("无法连接直播间，请刷新页面后重试", "error");
      return null;
    }
  }

  function initControls() {
    $("startBtn").addEventListener("click", async () => {
      await saveCfg(false);   // 启动时保存当前开关
      const minutes = parseInt($("minutes").value, 10) || 0;
      const r = await sendCmd({ __dyCmd: "start", minutes });
      // toast 统一由 content 广播（下方 storage 监听）发出，避免重复
      if (r) updateRunningUI(true);
    });
    $("stopBtn").addEventListener("click", async () => {
      const r = await sendCmd({ __dyCmd: "stop" });
      // toast 统一由 content 广播（下方 storage 监听）发出，避免重复
      if (r) updateRunningUI(false);
    });
    $("sendTplBtn").addEventListener("click", async () => {
      const text = $("tplInput").value.trim();
      if (!text) { toast("请输入话术", "warn"); return; }
      const r = await sendCmd({ __dyCmd: "template", text });
      if (r) { $("tplInput").value = ""; toast("已加入发送队列", "ok"); }
    });
    $("tplInput").addEventListener("keydown", (e) => {
      if (e.key === "Enter") $("sendTplBtn").click();
    });
  }

  // ---------- 配置表单 <-> 对象 ----------
  function cfgToForm(cfg) {
    $("autoWelcome").checked = !!cfg.autoWelcome;
    $("autoLike").checked = !!cfg.autoLike;
    $("autoGift").checked = !!cfg.autoGift;
    $("autoFollow").checked = !!cfg.autoFollow;
    for (const k of LIST_KEYS) $("cfg_" + k).value = (cfg[k] || []).join("\n");
    $("cfg_limitWelcomeOnly").checked = !!cfg.limitWelcomeOnly;
    $("cfg_floodSeconds").value = cfg.floodSeconds || 10;
    $("cfg_floodMax").value = cfg.floodMax || 4;
    $("cfg_floodMsg").value = cfg.floodMsg || "感谢各位新来的老师";
    $("cfg_limitMax").value = cfg.limitMax || 5;
    $("cfg_limitSeconds").value = cfg.limitSeconds || 10;
    $("cfg_dupMinutes").value = cfg.dupMinutes || 0;
    $("cfg_eventDedupSeconds").value = cfg.eventDedupSeconds || 120;
    const alias = cfg.nickAlias || {};
    $("cfg_nickAlias").value = Object.keys(alias).map((k) => k + " = " + alias[k]).join("\n");
    renderQuickTpls(cfg);
  }

  function collectSwitches(cfg) {
    cfg.autoWelcome = $("autoWelcome").checked;
    cfg.autoLike = $("autoLike").checked;
    cfg.autoGift = $("autoGift").checked;
    cfg.autoFollow = $("autoFollow").checked;
  }

  async function loadCfg() {
    const { cfg } = await chrome.storage.local.get("cfg");
    CFG = { ...DEFAULT_CFG, ...(cfg || {}) };
    CFG.nickAlias = (cfg && cfg.nickAlias) || {};
    cfgToForm(CFG);
    return CFG;
  }

  async function saveCfg(showToast) {
    const cfg = { ...CFG };
    collectSwitches(cfg);
    for (const k of LIST_KEYS) {
      cfg[k] = $("cfg_" + k).value.split("\n").map((s) => s.trim()).filter(Boolean);
    }
    cfg.limitWelcomeOnly = $("cfg_limitWelcomeOnly").checked;
    cfg.floodSeconds = parseInt($("cfg_floodSeconds").value, 10) || 10;
    cfg.floodMax = parseInt($("cfg_floodMax").value, 10) || 4;
    cfg.floodMsg = $("cfg_floodMsg").value.trim() || "感谢各位新来的老师";
    cfg.limitMax = parseInt($("cfg_limitMax").value, 10) || 0;
    cfg.limitSeconds = parseInt($("cfg_limitSeconds").value, 10) || 0;
    cfg.dupMinutes = parseInt($("cfg_dupMinutes").value, 10) || 0;
    cfg.eventDedupSeconds = parseInt($("cfg_eventDedupSeconds").value, 10) || 120;
    const alias = {};
    $("cfg_nickAlias").value.split("\n").forEach((line) => {
      const i = line.indexOf("=");
      if (i < 0) return;
      const k = line.slice(0, i).trim(), v = line.slice(i + 1).trim();
      if (k) alias[k] = v;
    });
    cfg.nickAlias = alias;
    await chrome.storage.local.set({ cfg });
    CFG = cfg;
    renderQuickTpls(cfg);
    if (showToast) toast("配置已保存", "ok");

    // 若当前直播间已在历史中，同步更新其配置快照
    if (liveUrl) await snapshotCurrent();
    return cfg;
  }

  function initConfig() {
    $("saveCfgBtn").addEventListener("click", () => saveCfg(true));
    $("resetCfgBtn").addEventListener("click", async () => {
      await chrome.storage.local.set({ cfg: JSON.parse(JSON.stringify(DEFAULT_CFG)) });
      await loadCfg();
      toast("已恢复默认配置", "warn");
    });
  }

  // ---------- 快捷模板 ----------
  function renderQuickTpls(cfg) {
    const host = $("quickTpls");
    host.innerHTML = "";
    const pool = [...(cfg.tpls || []), cfg.tpl1, cfg.tpl2].filter(Boolean);
    const seen = new Set();
    for (const t of pool) {
      if (seen.has(t)) continue;
      seen.add(t);
      const chip = document.createElement("span");
      chip.className = "chip";
      chip.textContent = t.length > 18 ? t.slice(0, 18) + "…" : t;
      chip.title = t;
      chip.addEventListener("click", () => {
        $("tplInput").value = t;
        $("tplInput").focus();
      });
      host.appendChild(chip);
    }
  }

  // ---------- 历史记录 ----------
  function normUrl(u) {
    u = (u || "").trim();
    const m = u.match(/^(\d{6,})$/);
    if (m) return "https://live.douyin.com/" + m[1];
    return u;
  }
  function displayNote(h) {
    if (h.note) return h.note;
    if (h.anchor) return h.anchor;
    return "未命名直播间";
  }

  async function snapshotCurrent() {
    if (!liveUrl) return;
    const { history = [] } = await chrome.storage.local.get("history");
    const idx = history.findIndex((h) => normUrl(h.url) === normUrl(liveUrl));
    if (idx < 0) return;
    history[idx].cfg = JSON.parse(JSON.stringify(CFG));
    history[idx].last = new Date().toISOString();
    await chrome.storage.local.set({ history });
  }

  async function renderHistory() {
    const { history = [] } = await chrome.storage.local.get("history");
    HISTORY = history;
    $("histCount").textContent = history.length + " 条";
    const host = $("histList");
    host.innerHTML = "";
    if (!history.length) {
      host.innerHTML = '<div class="empty">暂无历史记录，点击「添加当前直播间」保存。</div>';
      return;
    }
    history.forEach((h, idx) => {
      const item = document.createElement("div");
      item.className = "hist-item";
      const urlLine = document.createElement("div");
      urlLine.className = "hist-url";
      urlLine.textContent = h.url;
      item.appendChild(urlLine);

      const meta = document.createElement("div");
      meta.className = "hist-meta";
      const anchor = h.anchor ? "主播：" + h.anchor : "";
      const cnt = "打开 " + (h.count || 0) + " 次";
      meta.textContent = [anchor, cnt].filter(Boolean).join(" · ");
      item.appendChild(meta);

      const note = document.createElement("input");
      note.type = "text";
      note.className = "hist-note-input";
      note.value = h.note || "";
      note.placeholder = "备注（默认显示主播昵称）";
      note.addEventListener("change", async () => {
        const { history: hs = [] } = await chrome.storage.local.get("history");
        if (hs[idx]) hs[idx].note = note.value.trim();
        await chrome.storage.local.set({ history: hs });
      });
      item.appendChild(note);

      const actions = document.createElement("div");
      actions.className = "hist-actions";
      const openBtn = document.createElement("button");
      openBtn.className = "open";
      openBtn.textContent = "打开并套用配置";
      openBtn.addEventListener("click", async () => {
        const { history: hs = [] } = await chrome.storage.local.get("history");
        const target = hs[idx];
        if (!target) return;
        // 套用配置快照
        if (target.cfg) {
          await chrome.storage.local.set({ cfg: target.cfg });
          await loadCfg();
          toast("已套用「" + displayNote(target) + "」的话术配置", "ok");
        } else {
          toast("该直播间暂无配置快照", "warn");
        }
        hs[idx].count = (hs[idx].count || 0) + 1;
        hs[idx].last = new Date().toISOString();
        await chrome.storage.local.set({ history: hs });
        await chrome.tabs.create({ url: target.url });
      });
      actions.appendChild(openBtn);

      const delBtn = document.createElement("button");
      delBtn.textContent = "删除";
      delBtn.addEventListener("click", async () => {
        const { history: hs = [] } = await chrome.storage.local.get("history");
        hs.splice(idx, 1);
        await chrome.storage.local.set({ history: hs });
        renderHistory();
      });
      actions.appendChild(delBtn);
      item.appendChild(actions);
      host.appendChild(item);
    });
  }

  function initHistory() {
    $("addCurrentBtn").addEventListener("click", async () => {
      await findLiveTab();
      if (!liveTabId) { toast("请先打开抖音直播间", "warn"); return; }
      const { history = [] } = await chrome.storage.local.get("history");
      const url = normUrl(liveUrl);
      let h = history.find((x) => normUrl(x.url) === url);
      if (!h) {
        // 读主播昵称
        let anchor = "";
        try {
          const r = await chrome.tabs.sendMessage(liveTabId, { __dyCmd: "anchor" });
          if (r && r.anchor) anchor = r.anchor;
        } catch (e) {}
        h = { url, note: "", anchor, last: new Date().toISOString(), count: 1, cfg: JSON.parse(JSON.stringify(CFG)) };
        history.push(h);
        await chrome.storage.local.set({ history });
        toast("已添加到历史记录", "ok");
      } else {
        h.count = (h.count || 0) + 1;
        h.last = new Date().toISOString();
        await chrome.storage.local.set({ history });
        toast("该直播间已在历史中", "warn");
      }
      renderHistory();
    });
    $("clearHistBtn").addEventListener("click", async () => {
      await chrome.storage.local.set({ history: [] });
      renderHistory();
      toast("历史已清空", "warn");
    });
  }

  // ---------- 日志 ----------
  function renderLog() {
    chrome.storage.local.get("logs", ({ logs = [] }) => {
      const box = $("logBox");
      $("logCount").textContent = logs.length + " 条";
      box.textContent = logs.join("\n");
      box.scrollTop = box.scrollHeight;
    });
  }
  function initLog() {
    $("clearLogBtn").addEventListener("click", async () => {
      await chrome.storage.local.set({ logs: [] });
      renderLog();
      toast("日志已清空", "warn");
    });
  }

  // ---------- 存储变化监听 ----------
  function initStorageListener() {
    chrome.storage.onChanged.addListener((changes, area) => {
      if (area !== "local") return;
      if (changes.runtime) {
        const rt = changes.runtime.newValue || {};
        $("cntTotal").textContent = rt.total || 0;
        $("cntSent").textContent = rt.sent || 0;
        if (typeof rt.running === "boolean") updateRunningUI(rt.running);
        if (rt.anchor) $("roomAnchor").textContent = rt.anchor;
        if (rt.status) $("statusText").textContent = rt.status;
      }
      if (changes.logs && $("view-log").classList.contains("active")) renderLog();
      if (changes.__toast) {
        const t = changes.__toast.newValue;
        if (t) toast(t.msg, t.type);
      }
    });
  }

  // ---------- 初始化 ----------
  async function init() {
    initNav();
    initControls();
    initConfig();
    initHistory();
    initLog();
    initStorageListener();
    await loadCfg();
    await refreshRuntime();
    await pingContent();
    // 定时刷新直播间识别与计数
    setInterval(async () => {
      if ($("view-console").classList.contains("active")) {
        await refreshRuntime();
      }
    }, 2000);
  }

  document.addEventListener("DOMContentLoaded", init);
})();
