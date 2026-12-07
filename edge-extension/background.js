/* 抖音直播助手 - 后台 Service Worker (Manifest V3) */

// ---------- 默认配置 ----------
const DEFAULT_CFG = {
  welcome: ["欢迎{昵称}来到直播间~", "欢迎新朋友{昵称}~", "{昵称}来啦,欢迎欢迎~", "直播间欢迎你,{昵称}~"],
  like: ["感谢{昵称}的点赞~", "谢谢{昵称}点赞支持~", "{昵称}的点赞收到啦,感谢支持~"],
  gift: [
    "感谢{昵称}送的{礼物}~",
    "感谢{昵称}送的{数量}个{礼物}~",
    "感谢{昵称}给{主播}送的{数量}个{礼物}~",
    "谢谢{昵称}的{数量}个{礼物},{主播}收到啦~",
    "感谢{昵称}送出的{礼物},比心~"
  ],
  follow: ["感谢{昵称}的关注~", "谢谢{昵称}关注,期待常来~", "感谢{昵称}加入粉丝团,爱你哟~"],
  fansclub: ["感谢{昵称}加入粉丝团"],
  share: ["感谢{昵称}的推荐"],
  member: ["感谢{昵称}开通月度会员"],
  tpls: ["欢迎来到{}的直播间,现在正在演唱的是{}", "感谢{}送出的{}"],
  tpl1: "欢迎来到{}的直播间,现在正在演唱的是{}",
  tpl2: "感谢{}送出的{}",
  limitWelcomeOnly: true,
  floodSeconds: 10,
  floodMax: 4,
  floodMsg: "感谢各位新来的老师",
  limitMax: 5,
  limitSeconds: 10,
  dupMinutes: 5,
  eventDedupSeconds: 120,
  nickAlias: {},
  // 自动感谢开关
  autoWelcome: true,
  autoLike: true,
  autoGift: true,
  autoFollow: true
};

const DEFAULT_RUNTIME = {
  running: false,
  total: 0,
  sent: 0,
  status: "未启动",
  anchor: "",
  url: "",
  cmd: null   // { type, value, ts }
};

// ---------- 安装 / 启动初始化 ----------
chrome.runtime.onInstalled.addListener(async (details) => {
  const { cfg, history, runtime } = await chrome.storage.local.get(["cfg", "history", "runtime"]);
  const patch = {};
  if (!cfg) patch.cfg = DEFAULT_CFG;
  else patch.cfg = { ...DEFAULT_CFG, ...cfg };   // 补齐新字段
  if (!history) patch.history = [];
  if (!runtime) patch.runtime = DEFAULT_RUNTIME;
  await chrome.storage.local.set(patch);
});

// service worker 每次唤醒也补齐关键键（防止异常状态）
chrome.runtime.onStartup.addListener(async () => {
  const { cfg, runtime } = await chrome.storage.local.get(["cfg", "runtime"]);
  const patch = {};
  if (!cfg) patch.cfg = DEFAULT_CFG;
  if (!runtime) patch.runtime = DEFAULT_RUNTIME;
  if (Object.keys(patch).length) await chrome.storage.local.set(patch);
});

// ---------- 点击图标打开侧边栏 ----------
chrome.sidePanel
  .setPanelBehavior({ openPanelOnActionClick: true })
  .catch((e) => console.warn("sidePanel behavior:", e));

// ---------- 通知点击：聚焦对应直播间标签 ----------
chrome.notifications.onClicked.addListener(async (tabIdStr) => {
  const id = Number(tabIdStr);
  if (!Number.isNaN(id)) {
    try { await chrome.tabs.update(id, { active: true }); } catch (e) {}
  }
});

// ---------- 转发 content -> panel 的 toast / log 广播 ----------
chrome.runtime.onMessage.addListener((msg, sender) => {
  if (!msg || !msg.__dy) return;
  // 由 panel 接收（panel 打开时才有 recipient）；用 storage 广播兜底
  if (msg.__dy === "toast") {
    chrome.storage.local.set({
      __toast: { msg: msg.msg, type: msg.type, ts: Date.now() }
    });
  }
  // log 已由 content 直接写 storage，这里不重复
});

// ============================================================
// CDP 真实输入发送（核心）
// 背景：content script 派发的合成事件 isTrusted=false，抖音前端会忽略，
//       导致"文字进了输入框但发不出去(BLOCKED)"。改用 debugger API 调用 CDP，
//       Input.insertText / Input.dispatchKeyEvent 是浏览器级真实输入，必然被识别。
// ============================================================
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const attachedTabs = new Set();
const dbgTarget = (tabId) => ({ tabId });

function dbgSendCommand(tabId, method, params) {
  return new Promise((resolve, reject) => {
    chrome.debugger.sendCommand(dbgTarget(tabId), method, params || {}, (result) => {
      if (chrome.runtime.lastError) reject(new Error(chrome.runtime.lastError.message));
      else resolve(result);
    });
  });
}

async function dbgAttach(tabId) {
  if (attachedTabs.has(tabId)) return true;
  return new Promise((resolve) => {
    chrome.debugger.attach(dbgTarget(tabId), "1.3", async () => {
      const err = chrome.runtime.lastError && chrome.runtime.lastError.message;
      if (err) {
        // service worker 重启后内存集合丢失，但 CDP 连接可能还在：直接测试能否通信
        try {
          await dbgSendCommand(tabId, "Runtime.evaluate", { expression: "1", returnByValue: true });
          attachedTabs.add(tabId);
          resolve(true);
        } catch (e) {
          resolve(false);
        }
      } else {
        attachedTabs.add(tabId);
        resolve(true);
      }
    });
  });
}

chrome.debugger.onDetach.addListener((source) => {
  if (source.tabId != null) attachedTabs.delete(source.tabId);
});

// 在页面主世界定位并聚焦输入框（含 iframe、可见性、登录态过滤）
const FOCUS_JS = `(() => {
  const docs = [document];
  for (const fr of document.querySelectorAll('iframe')) {
    try { if (fr.contentDocument) docs.push(fr.contentDocument); } catch(e) {}
  }
  let best = null;
  for (const d of docs) {
    const cands = [
      d.querySelector('[data-e2e="chat-input"]'),
      d.querySelector('[contenteditable="true"][data-e2e]'),
      d.querySelector('textarea[placeholder]'),
      d.querySelector('[contenteditable="true"]'),
      d.querySelector('input[type="text"]')
    ];
    for (const el of cands) {
      if (!el) continue;
      const ph = el.getAttribute('placeholder') || el.getAttribute('data-placeholder') || '';
      if (/登录|扫码|login|搜索|search/.test(ph)) continue;
      let r; try { r = el.getBoundingClientRect(); } catch(e) {}
      if (r && (r.width === 0 || r.height === 0)) continue;
      best = el; break;
    }
    if (best) break;
  }
  if (!best) return 'NO_INPUT';
  try { best.focus(); } catch(e) {}
  window.__dyCdpInput = best;
  return 'OK';
})()`;

const READ_JS = `(() => {
  const el = window.__dyCdpInput;
  if (!el) return '';
  const v = el.isContentEditable ? (el.innerText || el.textContent || '')
          : (el.value !== undefined ? el.value : '');
  return v.replace(/[\\u200b\\u200c\\u200d\\ufeff]/g, '').trim();
})()`;

// 彻底清空输入框（含历史累积的换行残留），触发 input 通知框架同步
const CLEAR_JS = `(() => {
  const el = window.__dyCdpInput;
  if (!el) return;
  try {
    if (el.isContentEditable) el.textContent = '';
    else if ('value' in el) el.value = '';
    el.dispatchEvent(new Event('input', { bubbles: true, composed: true }));
  } catch (e) {}
})()`;

async function cdpSendText(tabId, text) {
  if (!(await dbgAttach(tabId))) return "ATTACH_FAIL";
  try {
    // 1. 聚焦输入框
    const fr = await dbgSendCommand(tabId, "Runtime.evaluate", { expression: FOCUS_JS, returnByValue: true });
    const focusRes = fr && fr.result && fr.result.value;
    if (focusRes !== "OK") return focusRes || "NO_INPUT";

    // 2. 彻底清空（含历史换行残留）+ 插入文本（isTrusted=true）
    await dbgSendCommand(tabId, "Runtime.evaluate", { expression: CLEAR_JS, returnByValue: true });
    await dbgSendCommand(tabId, "Input.insertText", { text });
    await sleep(120);

    // 3. 校验内容是否一致（防止受控组件回滚），不一致则重试一次
    const rr = await dbgSendCommand(tabId, "Runtime.evaluate", { expression: READ_JS, returnByValue: true });
    const got = ((rr && rr.result && rr.result.value) || "").replace(/\s+/g, "");
    const want = text.replace(/\s+/g, "");
    if (got !== want) {
      await dbgSendCommand(tabId, "Runtime.evaluate", { expression: CLEAR_JS, returnByValue: true });
      await dbgSendCommand(tabId, "Input.insertText", { text });
      await sleep(120);
    }

    // 4. 按 Enter 发送
    //    关键：只发 keyDown + keyUp，绝不发 char("\r")。
    //    char 会在抖音 keydown 发送并清空后，又往 contenteditable 插一个换行，
    //    导致输入框随每次发送累积换行、越撑越高。
    await dbgSendCommand(tabId, "Input.dispatchKeyEvent", {
      type: "keyDown", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13, nativeVirtualKeyCode: 13
    });
    await dbgSendCommand(tabId, "Input.dispatchKeyEvent", {
      type: "keyUp", key: "Enter", code: "Enter", windowsVirtualKeyCode: 13, nativeVirtualKeyCode: 13
    });
    await sleep(320);

    // 5. 校验：READ_JS 已 trim，若仍有文字残留说明没发出去
    const rr2 = await dbgSendCommand(tabId, "Runtime.evaluate", { expression: READ_JS, returnByValue: true });
    const left = ((rr2 && rr2.result && rr2.result.value) || "").trim();
    if (left) {
      // 发送被拦截：清掉输入框里残留的文字/换行，避免污染下一条
      await dbgSendCommand(tabId, "Runtime.evaluate", { expression: CLEAR_JS, returnByValue: true });
      return "BLOCKED";
    }
    // 发送成功后再清一次，杜绝任何不可见换行累积撑高输入框
    await dbgSendCommand(tabId, "Runtime.evaluate", { expression: CLEAR_JS, returnByValue: true });
    return "OK";
  } catch (e) {
    return "ERR:" + String(e.message || e).slice(0, 40);
  }
}

// 接收 content script 的发送请求，用 CDP 执行后回传结果
chrome.runtime.onMessage.addListener((msg, sender, reply) => {
  if (!msg || msg.__dyCmd !== "cdpSend") return;
  const tabId = sender.tab && sender.tab.id;
  if (!tabId) { reply({ result: "NO_TAB" }); return true; }
  cdpSendText(tabId, msg.text).then((result) => {
    reply({ result });
  });
  return true;
});
