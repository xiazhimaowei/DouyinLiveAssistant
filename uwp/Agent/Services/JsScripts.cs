namespace DouyinLiveAssistant.Services;

/// <summary>
/// 注入浏览器的 JS 脚本，逐字移植自旧版 PowerShell 的实测脚本。
/// 字段名、选择器、正则都是针对抖音 DOM 调过的，勿随意改动。
/// </summary>
public static class JsScripts
{
    /// <summary>聚焦聊天输入框；返回 FOCUSED / NEED_LOGIN / NO_INPUT / ERR:...</summary>
    public const string FocusJs = @"(function(){
  try{
    var docs=[document];
    var frs=document.querySelectorAll('iframe');
    for(var i=0;i<frs.length;i++){ try{ if(frs[i].contentDocument) docs.push(frs[i].contentDocument); }catch(e){} }
    for(var i=0;i<docs.length;i++){
      var d=docs[i];
      var el=d.querySelector(""[data-e2e='chat-input']"")
        || d.querySelector(""textarea[placeholder]"")
        || d.querySelector('[contenteditable=""true""]');
      if(el){
        var ph=(el.getAttribute('placeholder')||el.getAttribute('data-placeholder')||'');
        if(/登录|扫码|login/.test(ph)) return 'NEED_LOGIN';
        el.focus();
        window.__dyInput = el;
        return 'FOCUSED';
      }
    }
    return 'NO_INPUT';
  }catch(e){ return 'ERR:'+e.message; }
})()";

    /// <summary>读输入框内容（剔除零宽字符），用于判断发送是否成功。</summary>
    public const string ReadJs = @"(function(){
  try{
    var el = window.__dyInput;
    if(!el) return '';
    return (el.value !== undefined ? el.value : (el.innerText||'')).replace(/[\u200b\u200c\u200d\ufeff]/g,'').trim();
  }catch(e){ return ''; }
})()";

    /// <summary>清空采集缓冲（保留节点上的 __capText 标记，避免重复感谢老消息）。</summary>
    public const string ResetCaptureJs = @"(function(){try{window.__capBuf=[];window.__capLast={};}catch(e){}})()";

    /// <summary>读页面可见性。</summary>
    public const string VisibilityJs = @"try{document.visibilityState}catch(e){""error""}";

    /// <summary>读页面正文前 3000 字（判断是否直播结束）。</summary>
    public const string BodyTextJs = @"document.body.innerText.slice(0,3000)";

    /// <summary>读 document.title。</summary>
    public const string TitleJs = @"document.title";

    /// <summary>
    /// 读主播昵称：内嵌数据 → 标题 → og:title → DOM 节点（限上半屏）。
    /// </summary>
    public const string AnchorJs = @"(function(){
  try{
    var BAD = /^(抖音|抖音直播|抖音火山版|直播间|正在直播|直播中|首页|全部|推荐|关注|商城)$/;
    function clean(v){
      if (typeof v !== 'string') { return ''; }
      v = v.replace(/[\s\u00a0\u3000]+/g,' ').trim();
      if (!v || v.length > 40) { return ''; }
      if (BAD.test(v)) { return ''; }
      return v;
    }
    function fromTitle(t){
      t = (t || '').replace(/[\s\u00a0\u3000]+/g,' ').trim();
      if (!t) { return ''; }
      t = t.replace(/\s*[-_–—|｜]\s*抖音[\s\S]*$/,'').trim();
      t = t.replace(/\s*[-_–—|｜]\s*$/,'').trim();
      t = t.replace(/^(?:[【\[][^】\]]{0,14}[】\]]\s*)+/,'').trim();
      t = t.replace(/(的抖音直播间|的直播间|的抖音直播|的直播|正在直播|直播中|直播间)\s*$/,'').trim();
      return clean(t);
    }
    function deepFind(o, depth){
      if (!o || typeof o !== 'object' || depth > 7) { return ''; }
      if (!Array.isArray(o)) {
        var keys = ['anchorInfo','anchor_info','anchor','owner','roomOwner','room_owner'];
        for (var i = 0; i < keys.length; i++) {
          var v = o[keys[i]];
          if (v && typeof v === 'object' && typeof v.nickname === 'string') {
            var r = clean(v.nickname);
            if (r) {
              var av = '';
              try{
                var at = v.avatar_thumb || v.avatar_medium || v.avatar || null;
                if (at && at.url_list && at.url_list.length && typeof at.url_list[0] === 'string') { av = at.url_list[0]; }
              }catch(e){}
              if (!av && typeof v.avatar === 'string') { av = v.avatar; }
              return r + '\u0001' + av;
            }
          }
        }
      }
      var n = 0;
      for (var k in o) {
        if (!Object.prototype.hasOwnProperty.call(o,k)) { continue; }
        if (++n > 800) { break; }
        var rr = deepFind(o[k], depth+1);
        if (rr) { return rr; }
      }
      return '';
    }
    // 1) 内嵌数据
    var OG=(function(){ try{ var m=document.querySelector('meta[property=""og:image""]'); if(m){ return m.getAttribute('content')||''; } }catch(e){} return ''; })();
    var els = document.querySelectorAll('script[data-config]');
    for (var i=0;i<els.length && i<12;i++){
      var raw=els[i].getAttribute('data-config');
      if(!raw) continue;
      try{
        if(/%7B|%22/.test(raw)) raw=decodeURIComponent(raw);
        var r=deepFind(JSON.parse(raw),0); if(r) return r;
      }catch(e){}
    }
    var rd=document.getElementById('RENDER_DATA');
    if(rd && rd.textContent){
      try{
        var raw2=rd.textContent;
        if(/%7B|%22/.test(raw2)) raw2=decodeURIComponent(raw2);
        var r2=deepFind(JSON.parse(raw2),0); if(r2) return r2;
      }catch(e){}
    }
    var jels=document.querySelectorAll('script[type=""application/json""]');
    for (var j=0;j<jels.length && j<12;j++){
      var txt=jels[j].textContent;
      if(!txt || txt.length>2000000) continue;
      try{ var r3=deepFind(JSON.parse(txt),0); if(r3) return r3; }catch(e){}
    }
    // 1.5) 源码正则兜底：头像数据藏在转义 JSON（owner.nickname + avatar_thumb.url_list）
    (function(){
      try{
        var src=document.documentElement.innerHTML;
        var ix=src.indexOf('nickname\\""');
        if(ix<0){ ix=src.indexOf('""nickname""'); }
        if(ix<0){ return; }
        var seg=src.substr(ix,4000);
        var nmm=seg.match(/\\?""\s*nickname\\?""\s*:\s*\\?""((?:[^""\\\\]|\\\\.){1,40}?)\\?""/);
        var avm=seg.match(/url_list\\?""\s*:\s*\[\s*\\?""([^""\\\\]+)/);
        if(nmm){
          var nm2=clean(nmm[1]);
          var av2=avm?avm[1]:'';
          if(nm2){ window.__srcAvatar=nm2+'\u0001'+av2; }
        }
      }catch(e){}
    })();
    if(window.__srcAvatar) return window.__srcAvatar;
    // 2) 标题（配 og:image 作头像）
    var r4=fromTitle(document.title); if(r4) return r4 + '\u0001' + OG;
    // 3) og:title
    var og=document.querySelector('meta[property=""og:title""]');
    if(og && og.getAttribute('content')){
      var r5=fromTitle(og.getAttribute('content'));
      if(r5) return r5 + '\u0001' + OG;
    }
    // 4) DOM 节点（限上半屏，避开弹幕区观众昵称）
    var sels=['[data-e2e=""live-room-anchor-info""] [data-e2e=""anchor-name""]',
              '[data-e2e=""anchor-name""]',
              '[data-e2e=""live-room-anchor-info""]',
              '[class*=""anchorName""]',
              '[class*=""anchor-name""]'];
    for (var s=0;s<sels.length;s++){
      var nodes=document.querySelectorAll(sels[s]);
      for (var q=0;q<nodes.length && q<6;q++){
        var el=nodes[q];
        try{
          var rect=el.getBoundingClientRect();
          if(rect.top>600) continue;
        }catch(e){}
        var first=((el.innerText||el.textContent||'')).split(/\r?\n/)[0];
        var r6=clean(first);
        if(r6){
          var av6='';
          try{ var img=el.querySelector('img'); if(img && img.src) { av6=img.src; } }catch(e){}
          if(!av6 && OG) { av6=OG; }
          return r6 + '\u0001' + av6;
        }
      }
    }
    return '';
  }catch(e){ return ''; }
})()";

    /// <summary>
    /// 弹幕增量捕获。__EVENT_TTL_MS__ 在 C# 侧替换为 dupMinutes*60*1000。
    /// 返回 JSON 数组字符串（每项一条归一化文本）。
    /// </summary>
    public static string BuildPollJs(int eventTtlMs) => @"(function(){
  try{
    var g = window;
    if(!g.__capBuf) g.__capBuf = [];
    if(!g.__capLast) g.__capLast = {};
    if(!g.__capHist) g.__capHist = {};
    var SEL = '[class*=""chatroom___item""], [data-e2e=""chat-message-item""]';
    var b = document.querySelector('[class*=""dy-account-close""]'); if(b) b.click();
    var EVENT_TTL = __EVENT_TTL_MS__;
    var REPLAY_TTL = 1800000;
    var CHAT_TTL = 60000;
    var FLAP_TTL = 8000;
    function norm(t){ return ('' + (t||'')).replace(/\s+/g,' ').trim(); }
    function isEvent(s){ return /(送出了|送给|为主播点赞|关注了主播|加入了粉丝团|开通了?.{0,6}会员|会员支持榜|成为在线观众|来了$)/.test(s); }
    function txtOf(el){
      try{
        var raw = (el.innerText || ''), parts = raw.split(/\r?\n/), out = [];
        for(var i=0;i<parts.length;i++){
          var p = parts[i].replace(/[ \t\u00a0\u3000]+/g,' ').trim();
          if(p) out.push(p);
        }
        return out.join('\n');
      }catch(e){ return ''; }
    }
    function splitOneLine(t){
      var re = /(?:^|\s)([^\s：:]{1,24})[：:]/g, idxs = [], m;
      while((m = re.exec(t)) !== null){ idxs.push(m.index + m[0].length - 1 - m[1].length); }
      if(!idxs.length) return [t];
      var pre = (idxs[0] > 0) ? t.slice(0, idxs[0]).trim() : '';
      var isBc = /欢迎|恭喜|抖音|主播|直播间|系统|提示|关注|点赞|礼物|粉丝团|加入了|推荐了|分享了|成为|在线观众|TOP/.test(pre) || pre.length > 16;
      var starts = [0];
      if(pre && isBc){ for(var a=0;a<idxs.length;a++) starts.push(idxs[a]); }
      else { for(var b2=1;b2<idxs.length;b2++) starts.push(idxs[b2]); }
      var segs = [];
      for(var i2=0;i2<starts.length;i2++){
        var en = (i2 < starts.length - 1) ? starts[i2+1] : t.length;
        segs.push(t.slice(starts[i2], en).trim());
      }
      for(var k=1;k<segs.length;k++){
        var mc = segs[k].match(/^([0-9A-Za-z]{1,2})\s*[：:]/);
        if(!mc) continue;
        if(!/[：:]/.test(segs[k-1])) continue;
        var mp = segs[k-1].match(/\s([0-9A-Za-z]{1,2})$/);
        if(!mp) continue;
        segs[k-1] = segs[k-1].slice(0, mp.index).replace(/\s+$/,'');
        segs[k] = mp[1] + ' ' + segs[k];
      }
      return segs;
    }
    function splitSegs(t){
      var lines = ('' + (t||'')).split('\n'), out = [];
      for(var i=0;i<lines.length;i++){
        var ln = lines[i].trim();
        if(!ln) continue;
        var ss = splitOneLine(ln);
        for(var j=0;j<ss.length;j++){ if(ss[j]) out.push(ss[j]); }
      }
      return out.length ? out : [t];
    }
    var nodes = [], list = document.querySelectorAll(SEL);
    for(var i=0;i<list.length;i++){
      var t0 = txtOf(list[i]);
      if(t0) nodes.push({ el: list[i], t: t0 });
    }
    function isWrapper(a){
      if(!a.el || typeof a.el.contains !== 'function') return false;
      for(var j=0;j<nodes.length;j++){
        var o = nodes[j];
        if(o.el === a.el) continue;
        if(o.t.length >= a.t.length * 0.5) continue;
        try{ if(a.el.contains(o.el)) return true; }catch(e){}
      }
      return false;
    }
    var cand = [], batchSeen = {};
    function addCand(s){
      s = '' + (s||'');
      if(s.indexOf('\n') >= 0){
        var ls = s.split('\n');
        for(var lq=0;lq<ls.length;lq++){ if(ls[lq].trim()) addCand(ls[lq]); }
        return;
      }
      s = norm(s);
      if(!s || s.length > 300) return;
      var evs = s.match(/送给|送出了|来了|为主播点赞|关注了主播|加入了粉丝团/g);
      if(s.indexOf('：') < 0 && s.indexOf(':') < 0 && evs && evs.length > 1) return;
      if(batchSeen[s]) return;
      batchSeen[s] = 1;
      cand.push(s);
    }
    for(var n=0;n<nodes.length;n++){
      var nd = nodes[n];
      if(isWrapper(nd)) continue;
      var prev = nd.el.__capText || '';
      if(prev === nd.t) continue;
      nd.el.__capText = nd.t;
      var segs = [];
      if(!prev){ segs = splitSegs(nd.t); }
      else if(nd.t.indexOf(prev) === 0){ segs = splitSegs(nd.t.slice(prev.length)); }
      else {
        var all = splitSegs(nd.t);
        for(var q=0;q<all.length;q++){
          var s0 = all[q];
          if(!s0) continue;
          if(prev.indexOf(s0) >= 0) continue;
          segs.push(s0);
        }
      }
      for(var q3=0;q3<segs.length;q3++){ addCand(segs[q3]); }
    }
    var now = Date.now(), stale = 0;
    for(var a=0;a<cand.length;a++){
      var h0 = g.__capHist[cand[a]];
      if(h0 && (now - h0) < REPLAY_TTL) stale++;
    }
    if(cand.length >= 2 && stale >= 2){
      var kept = [];
      for(var r=0;r<cand.length;r++){
        var hh = g.__capHist[cand[r]];
        if(hh && (now - hh) < REPLAY_TTL){ g.__capHist[cand[r]] = now; }
        else { kept.push(cand[r]); }
      }
      cand = kept;
    }
    for(var k2=0;k2<cand.length;k2++){
      var s = cand[k2];
      var win = isEvent(s) ? EVENT_TTL : CHAT_TTL;
      var h = g.__capHist[s];
      if(h && (now - h) < win){ g.__capHist[s] = now; continue; }
      var lz = g.__capLast[s];
      if(lz && (now - lz) < FLAP_TTL){ g.__capHist[s] = now; continue; }
      g.__capLast[s] = now;
      g.__capHist[s] = now;
      g.__capBuf.push(s);
      if(g.__capBuf.length > 800) g.__capBuf.splice(0, g.__capBuf.length - 800);
    }
    var lim = now - REPLAY_TTL, keep = {};
    for(var k in g.__capHist){ if(g.__capHist[k] >= lim) keep[k] = g.__capHist[k]; }
    var kn = 0; for(var kk in keep){ kn++; }
    if(kn > 5000){
      var lim2 = now - 180000, keep2 = {};
      for(var k3 in keep){ if(keep[k3] >= lim2) keep2[k3] = keep[k3]; }
      keep = keep2;
    }
    g.__capHist = keep;
    for(var k4 in g.__capLast){ if(now - g.__capLast[k4] > 120000) delete g.__capLast[k4]; }
    var out = g.__capBuf.splice(0, g.__capBuf.length);
    return JSON.stringify(out);
  }catch(e){ return '[]'; }
})()".Replace("__EVENT_TTL_MS__", eventTtlMs.ToString());
}
