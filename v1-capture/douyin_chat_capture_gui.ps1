# 抖音直播弹幕捕获器 - 原生 PowerShell WPF 图形界面版 (含自动感谢回复)
# 仅依赖系统自带 PowerShell + 本机 Chrome/Edge, 零安装
# 运行: 右键"使用 PowerShell 运行", 或 powershell -ExecutionPolicy Bypass -File douyin_chat_capture_gui.ps1
# 可选参数: -Room <链接或房间号> -Out <输出.txt> -Mins <分钟数>  (提供 Room 时自动开始捕获)
param(
  [string]$Room = '',
  [string]$Out = '',
  [int]$Mins = 0,
  [switch]$AutoWelcome,
  [switch]$AutoLike,
  [switch]$AutoGift,
  [switch]$AutoFollow
)
Add-Type -AssemblyName PresentationFramework
Add-Type -AssemblyName PresentationCore
Add-Type -AssemblyName WindowsBase

$ErrorActionPreference = 'Stop'

# ============ 共享状态 ============
$script:sync = [hashtable]::Synchronized(@{})
$sync.Queue   = [System.Collections.Queue]::Synchronized((New-Object System.Collections.Queue))
$sync.SendQueue = [System.Collections.Queue]::Synchronized((New-Object System.Collections.Queue))
$sync.Running = $false
$sync.Stop    = $false
$sync.Total   = 0
$sync.SentTotal = 0
$sync.LastNick  = ''
$sync.NickAlias = @{}    # 观众称呼映射(抖音昵称 -> 想叫的称呼), 后台线程只读
$sync.EventSeen = @{}    # 事件级去重: "kind|昵称|礼物|主播" -> 上次处理时间
$sync.CapHist   = @{}    # 采集侧历史: "h|整条文本" -> 最近一次出现时间(识别页面重渲染导致的整批重放)
$sync.AnchorName = ''    # 采集侧读到的主播昵称, 界面定时器取走写进历史备注
$sync.AnchorRoom = ''    # 上面这个昵称属于哪个直播间
$sync.Status  = '就绪'
$sync.AutoWelcome = $false
$sync.AutoLike    = $false
$sync.AutoGift    = $false
$sync.AutoFollow  = $false

# ============ 自动回复配置 ============
# 兼容 exe 打包(ps2exe 下 $PSScriptRoot 可能为空): 回退到 exe 所在目录
$script:appDir = $PSScriptRoot
if (-not $script:appDir) {
  try { $script:appDir = Split-Path ([System.Diagnostics.Process]::GetCurrentProcess().MainModule.FileName) -Parent } catch {}
}
if (-not $script:appDir) { $script:appDir = (Get-Location).Path }

# 数据目录: 优先用程序所在目录(解压即用/便携版, 配置跟着程序走);
# 程序目录不可写时(MSIX 包体落在 WindowsApps 下, 该目录只读)改用 %LOCALAPPDATA%\DouyinChatCapture
$script:dataDir  = $script:appDir
$script:portable = $true
try {
  $probe = Join-Path $script:appDir ('.wtest_' + [Guid]::NewGuid().ToString('N') + '.tmp')
  [System.IO.File]::WriteAllText($probe, 'ok')
  [System.IO.File]::Delete($probe)
} catch {
  $script:portable = $false
  $base = $env:LOCALAPPDATA
  if (-not $base) { try { $base = [Environment]::GetFolderPath('LocalApplicationData') } catch {} }
  if (-not $base) { $base = $env:TEMP }
  if (-not $base) { $base = $script:appDir }
  $script:dataDir = Join-Path $base 'DouyinChatCapture'
}
if (-not (Test-Path $script:dataDir)) { try { New-Item -ItemType Directory -Path $script:dataDir -Force | Out-Null } catch {} }
$script:configPath = Join-Path $script:dataDir 'auto_reply_config.json'
$script:statePath  = Join-Path $script:dataDir 'gui_state.json'
$script:statusPath = Join-Path $script:dataDir 'capture_status.txt'
$script:lastStatusTick = $null
# 首次以只读目录方式运行(MSIX): 把随包分发的默认配置播种到数据目录, 保证第一次打开就有话术
if (-not $script:portable -and -not (Test-Path $script:configPath)) {
  $seed = Join-Path $script:appDir 'auto_reply_config.json'
  if (Test-Path $seed) { try { Copy-Item $seed $script:configPath -Force } catch {} }
}
$script:AppVersion = '1.4.5'   # 程序版本号, 显示在主窗口标题; 发版时只改这一处
function Get-DefaultConfig {
  @{
    welcome = @('欢迎{昵称}来到直播间~', '欢迎新朋友{昵称}~', '{昵称}来啦,欢迎欢迎~', '直播间欢迎你,{昵称}~')
    like    = @('感谢{昵称}的点赞~', '谢谢{昵称}点赞支持~', '{昵称}的点赞收到啦,感谢支持~')
    # 送礼话术: 三条带 {数量}/{主播}, 两条干净的做兜底。
    # 播报里没读到数量或收礼人时, 程序只会挑不带对应关键词的那几条,
    # 所以必须留"感谢{昵称}送的{礼物}~"这种什么信息都能用的, 否则会漏谢。
    gift = @(
      '感谢{昵称}送的{礼物}~',
      '感谢{昵称}送的{数量}个{礼物}~',
      '感谢{昵称}给{主播}送的{数量}个{礼物}~',
      '谢谢{昵称}的{数量}个{礼物},{主播}收到啦~',
      '感谢{昵称}送出的{礼物},比心~'
    )
    follow  = @('感谢{昵称}的关注~', '谢谢{昵称}关注,期待常来~', '感谢{昵称}加入粉丝团,爱你哟~')
    # 加入粉丝团(系统播报"恭喜XX成为第N名以星⭐成员")专用, 与"关注"分开, 避免关注话术套到粉丝团播报上
    fansclub = @('感谢{昵称}加入粉丝团')
    # 推荐直播(系统播报"XX 推荐了直播")专用
    share   = @('感谢{昵称}的推荐')
    # 会员相关(开通会员 / 会员支持榜)专用
    member  = @('感谢{昵称}开通月度会员')
    tpls = @('欢迎来到{}的直播间,现在正在演唱的是{}', '感谢{}送出的{}')
    tpl1 = '欢迎来到{}的直播间,现在正在演唱的是{}'
    tpl2 = '感谢{}送出的{}'
    limitWelcomeOnly = $true
    floodSeconds = 10
    floodMax = 4
    floodMsg = '感谢各位新来的老师'
    limitMax = 5
    limitSeconds = 10
    # 同一人的入场/点赞重复欢迎窗口(分钟); 0 = 不限制
    dupMinutes = 5
    # 观众称呼映射: 抖音昵称 -> 想叫的称呼, 命中后感谢语里的 {昵称} 换成称呼
    nickAlias = @{}
    # 直播间历史: 每项 { url; note; last; count }, 最新的排最前
    roomHistory = @()
  }
}
function Load-ReplyConfig {
  $cfg = $null
  if (Test-Path $script:configPath) {
    try { $cfg = Get-Content $script:configPath -Raw -Encoding UTF8 | ConvertFrom-Json } catch {}
  }
  if (-not $cfg) { return Get-DefaultConfig }
  # 旧配置文件可能缺后来新增的字段(如 fansclub / share), 这里按默认配置补齐,
  # 否则这些事件的感谢语取不到值, 表现成"识别到了却没有任何回复"
  try {
    $def = Get-DefaultConfig
    $names = @($cfg.PSObject.Properties.Name)
    foreach ($k in @($def.Keys)) {
      if ($names -notcontains $k) {
        $cfg | Add-Member -NotePropertyName $k -NotePropertyValue $def[$k] -Force
        $names += $k
      }
    }
  } catch {}
  return $cfg
}
$sync.ReplyConfig = Load-ReplyConfig

# 把配置里的 nickAlias 转成哈希表, 放进共享状态给采集线程只读使用。
# 每次保存配置后都要重建一次(整体替换引用, 不在原表上改, 保证线程读到的是一份完整数据)
function Get-NickAliasTable {
  $t = @{}
  $na = $sync.ReplyConfig.nickAlias
  if (-not $na) { return $t }
  try {
    if ($na -is [System.Collections.IDictionary]) {
      foreach ($k in @($na.Keys)) {
        $kk = "$k".Trim(); $vv = "$($na[$k])".Trim()
        if ($kk -and $vv) { $t[$kk] = $vv }
      }
    } else {
      foreach ($p in $na.PSObject.Properties) {
        $kk = "$($p.Name)".Trim(); $vv = "$($p.Value)".Trim()
        if ($kk -and $vv) { $t[$kk] = $vv }
      }
    }
  } catch {}
  return $t
}
$sync.NickAlias = Get-NickAliasTable

# ============ 直播间历史 ============
# 记下填过的直播间链接, 可加备注, 下次直接从列表点回来。
# 存在配置文件的 roomHistory 字段: 每项 @{ url; note; anchor; last; count }, 数组第一项最新。
# anchor = 自动读到的主播昵称(打开直播间时抓的), note 为空时用它当默认备注。
$script:roomHistoryMax = 30
function Get-RoomHistoryList {
  $list = New-Object System.Collections.ArrayList
  $raw = $null
  try { $raw = $sync.ReplyConfig.roomHistory } catch {}
  foreach ($e in @($raw)) {
    if (-not $e) { continue }
    $u = ("$($e.url)").Trim()
    if (-not $u) { continue }
    $c = 0
    [void][int]::TryParse("$($e.count)", [ref]$c)
    $an = ''
    try { $an = ("$($e.anchor)").Trim() } catch {}
    $cf = $null
    try { $cf = $e.cfg } catch {}
    [void]$list.Add(@{ url = $u; note = ("$($e.note)").Trim(); anchor = $an; last = "$($e.last)"; count = $c; cfg = $cf })
  }
  return ,$list
}
function Save-RoomHistory {
  # 只改 roomHistory 一个字段, 其余配置原样写回, 避免踩掉别处的设置
  try {
    $arr = @()
    foreach ($e in @($script:roomHistory)) {
      $item = @{ url = [string]$e.url; note = [string]$e.note; anchor = [string]$e.anchor; last = [string]$e.last; count = [int]$e.count }
      # cfg = 这个直播间专属的感谢语配置快照, 写盘时必须带上, 否则一保存就丢
      if ($e.cfg) { $item.cfg = $e.cfg }
      $arr += $item
    }
    $cfg = $sync.ReplyConfig
    if ($cfg -is [System.Collections.IDictionary]) {
      $cfg['roomHistory'] = $arr
    } elseif (@($cfg.PSObject.Properties.Name) -contains 'roomHistory') {
      $cfg.roomHistory = $arr
    } else {
      $cfg | Add-Member -NotePropertyName roomHistory -NotePropertyValue $arr -Force
    }
    $cfg | ConvertTo-Json -Depth 6 | Set-Content -Path $script:configPath -Encoding UTF8
  } catch {}
}
function Add-RoomHistory([string]$room) {
  $u = "$room".Trim()
  if (-not $u) { return $null }
  # 只填房间号时统一补成链接, 免得同一个厅存成两条
  if ($u -match '^\d+$') { $u = "https://live.douyin.com/$u" }
  $now = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
  $hit = $null
  foreach ($e in @($script:roomHistory)) {
    if (([string]$e.url).TrimEnd('/') -ieq $u.TrimEnd('/')) { $hit = $e; break }
  }
  if ($hit) {
    # 老记录: 次数+1、更新时间, 备注保留, 提到最前
    $hit.count = [int]$hit.count + 1
    $hit.last = $now
    # 备注被清空过、而这个厅之前读到过主播昵称, 就用昵称补回来
    if (-not ("$($hit.note)".Trim()) -and "$($hit.anchor)".Trim()) { $hit.note = "$($hit.anchor)".Trim() }
    [void]$script:roomHistory.Remove($hit)
    $script:roomHistory.Insert(0, $hit)
  } else {
    $script:roomHistory.Insert(0, @{ url = $u; note = ''; anchor = ''; last = $now; count = 1; cfg = $null })
  }
  while ($script:roomHistory.Count -gt $script:roomHistoryMax) {
    $script:roomHistory.RemoveAt($script:roomHistory.Count - 1)
  }
  Save-RoomHistory
  return $hit
}
# 采集侧读到主播昵称后回调: 记下 anchor, 备注为空时自动填成主播昵称(用户自己写过的备注不动)
function Set-RoomHistoryAnchor([string]$room, [string]$anchorName) {
  $u = "$room".Trim()
  $a = "$anchorName".Trim()
  if (-not $u -or -not $a) { return $false }
  if ($u -match '^\d+$') { $u = "https://live.douyin.com/$u" }
  $hit = $null
  foreach ($e in @($script:roomHistory)) {
    if (([string]$e.url).TrimEnd('/') -ieq $u.TrimEnd('/')) { $hit = $e; break }
  }
  if (-not $hit) {
    $hit = @{ url = $u; note = $a; anchor = $a; last = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss'); count = 1; cfg = $null }
    $script:roomHistory.Insert(0, $hit)
    while ($script:roomHistory.Count -gt $script:roomHistoryMax) {
      $script:roomHistory.RemoveAt($script:roomHistory.Count - 1)
    }
    Save-RoomHistory
    return $true
  }
  $changed = $false
  if ("$($hit.anchor)".Trim() -ne $a) { $hit.anchor = $a; $changed = $true }
  if (-not ("$($hit.note)".Trim())) { $hit.note = $a; $changed = $true }
  if ($changed) { Save-RoomHistory }
  return $changed
}
$script:roomHistory = Get-RoomHistoryList
$script:lastAnchorTag = ''    # 已处理过的"房间|主播昵称", 避免定时器每 250ms 重复写盘
$script:histRender = $null    # 历史窗口开着时的重画函数
$script:histEditing = $false  # 正在编辑备注, 此时不重画列表(会打断输入)

# ============ 直播间专属感谢语配置 ============
# 每个记忆过的直播间可以在历史条目里存一份自己的话术配置(cfg 字段):
# - 开始捕获时, 把当前整套话术快照存进该直播间(记忆);
# - 换到记忆过的链接时, 自动把配置换回它上次的快照, 并弹 toast 提醒。
# roomHistory(直播间历史)永远全局共享, 不进快照。
$script:lastRoomCfgLoaded = ''  # 刚套用过专属配置的直播间, 防止 TextChanged/DropDownClosed 重复触发
function Get-NormRoom([string]$room) {
  $u = "$room".Trim()
  if (-not $u) { return '' }
  if ($u -match '^\d+$') { $u = "https://live.douyin.com/$u" }
  return $u.TrimEnd('/').ToLower()
}
function Get-RoomHistoryHit([string]$room) {
  $nu = Get-NormRoom $room
  if (-not $nu) { return $null }
  foreach ($e in @($script:roomHistory)) {
    if ((Get-NormRoom "$($e.url)") -eq $nu) { return $e }
  }
  return $null
}
# 把当前整套感谢语配置(不含直播间历史)快照存进某个已记忆的直播间
function Save-RoomCfgSnapshot([string]$room) {
  $hit = Get-RoomHistoryHit $room
  if (-not $hit) { return $false }   # 还没进过历史的链接不记配置
  $snap = @{}
  try {
    $c = $sync.ReplyConfig
    if ($c -is [System.Collections.IDictionary]) {
      foreach ($k in @($c.Keys)) { if ($k -ne 'roomHistory') { $snap[$k] = $c[$k] } }
    } else {
      foreach ($p in @($c.PSObject.Properties)) { if ($p.Name -ne 'roomHistory') { $snap[$p.Name] = $p.Value } }
    }
  } catch { return $false }
  if ($snap.Count -eq 0) { return $false }
  $hit.cfg = $snap
  Save-RoomHistory
  return $true
}
# 切到已记忆的直播间时, 把它上次保存的配置套用回来(写盘+换引用+刷新界面模板行)
# 成功返回该直播间的备注(用于 toast 文案), 没有快照或失败返回 $null
function Apply-RoomStoredCfg([string]$room) {
  $hit = Get-RoomHistoryHit $room
  if (-not $hit) { return $null }
  $snap = $hit.cfg
  if (-not $snap) { return $null }
  try {
    $new = @{}
    if ($snap -is [System.Collections.IDictionary]) {
      foreach ($k in @($snap.Keys)) { $new[$k] = $snap[$k] }
    } else {
      foreach ($p in @($snap.PSObject.Properties)) { $new[$p.Name] = $p.Value }
    }
    # 快照可能缺新版本新增的字段, 用默认配置补齐
    $def = Get-DefaultConfig
    foreach ($k in @($def.Keys)) { if (-not $new.ContainsKey($k)) { $new[$k] = $def[$k] } }
    # 直播间历史用当前内存里的, 不能用快照里的旧历史
    $new['roomHistory'] = @($script:roomHistory | ForEach-Object {
      $o = @{ url = [string]$_.url; note = [string]$_.note; anchor = [string]$_.anchor; last = [string]$_.last; count = [int]$_.count }
      if ($_.cfg) { $o.cfg = $_.cfg }
      $o
    })
    $new | ConvertTo-Json -Depth 7 | Set-Content -Path $script:configPath -Encoding UTF8
    $sync.ReplyConfig = (Get-Content $script:configPath -Raw -Encoding UTF8 | ConvertFrom-Json)
    $sync.NickAlias = Get-NickAliasTable
    try { Refresh-TplRows } catch {}
  } catch { return $null }
  $nm = ("$($hit.note)").Trim()
  if (-not $nm) { $nm = ("$($hit.anchor)").Trim() }
  if (-not $nm) { $nm = ("$($hit.url)").Trim() }
  return $nm
}
# 屏幕右下角 toast 提醒: 无边框置顶小窗, 停留约 3.5 秒后淡出关闭
$script:toastWin = $null
$script:toastTimer = $null
function Show-AppToast([string]$title, [string]$msg) {
  try {
    if ($script:toastWin) { try { $script:toastWin.Close() } catch {}; $script:toastWin = $null }
    if ($script:toastTimer) { try { $script:toastTimer.Stop() } catch {}; $script:toastTimer = $null }
    $t1 = [System.Security.SecurityElement]::Escape("$title")
    $t2 = [System.Security.SecurityElement]::Escape("$msg")
    $tx = [xml]@"
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        WindowStyle="None" AllowsTransparency="True" Background="Transparent"
        ShowInTaskbar="False" Topmost="True" ShowActivated="False" Width="360" SizeToContent="Height">
  <Border Background="#F0272B31" CornerRadius="10" Padding="16,10" Margin="8">
    <StackPanel>
      <TextBlock Foreground="#8FD3FF" FontSize="13" FontWeight="Bold" Text="$t1"/>
      <TextBlock Foreground="#EDEDED" FontSize="12" TextWrapping="Wrap" Margin="0,4,0,0" Text="$t2"/>
    </StackPanel>
  </Border>
</Window>
"@
    $cr = New-Object System.Xml.XmlNodeReader $tx
    $w = [Windows.Markup.XamlReader]::Load($cr)
    $wa = [System.Windows.SystemParameters]::WorkArea
    $w.Left = $wa.Right - 376
    $w.Add_Loaded({
      try {
        $wa2 = [System.Windows.SystemParameters]::WorkArea
        $w.Top = $wa2.Bottom - $w.ActualHeight - 12
      } catch {}
    })
    $script:toastWin = $w
    $t = New-Object System.Windows.Threading.DispatcherTimer
    $t.Interval = [TimeSpan]::FromMilliseconds(3600)
    $t.Add_Tick({
      try { $script:toastTimer.Stop() } catch {}
      $script:toastTimer = $null
      $tw = $script:toastWin
      if ($tw) {
        try {
          $an = New-Object System.Windows.Media.Animation.DoubleAnimation
          $an.To = 0
          $an.Duration = [TimeSpan]::FromMilliseconds(350)
          $an.Add_Completed({ try { if ($script:toastWin) { $script:toastWin.Close(); $script:toastWin = $null } } catch {} })
          $tw.BeginAnimation([System.Windows.Window]::OpacityProperty, $an)
        } catch { try { $tw.Close() } catch {} }
      }
    })
    $script:toastTimer = $t
    $t.Start()
    $w.Show()
  } catch {}
}

# 读取模板列表: 优先 tpls 数组, 兼容旧的 tpl1/tpl2 字段; 始终保证至少2个
function Get-Tpls {
  $c = $sync.ReplyConfig
  $arr = @()
  if ($c) {
    if ($c -is [hashtable]) {
      if ($c.ContainsKey('tpls')) { $arr = @(@($c.tpls) | Where-Object { "$($_)".Trim() }) }
    } else {
      $props = @($c.PSObject.Properties.Name)
      if ($props -contains 'tpls') { $arr = @(@($c.tpls) | Where-Object { "$($_)".Trim() }) }
    }
    if ($arr.Count -eq 0) {
      $t1 = [string]$c.tpl1; $t2 = [string]$c.tpl2
      if (-not $t1) { $t1 = '欢迎来到{}的直播间,现在正在演唱的是{}' }
      if (-not $t2) { $t2 = '感谢{}送出的{}' }
      $arr = @($t1, $t2)
    }
  }
  while ($arr.Count -lt 2) { $arr += '感谢{}的{}' }
  return ,$arr
}
# 主界面每个模板行的空缺输入框引用, 按行分组
$script:tplState = @()
# 模板1 定时发送: 默认关闭, 分钟数默认 10(只记住分钟数, 开关每次启动都从关闭开始)
$script:tpl1Timer = $null
$script:tpl1TimerOn = $false
$script:tpl1TimerMinutes = 10
$script:tpl1NextAt = $null

# ============ 后台捕获逻辑 (Runspace 中执行) ============
$captureScript = {
  param($sync, $room, $out, $secs)
  $ErrorActionPreference = 'Continue'

  function ts {
    $d = Get-Date
    '{0:yyyy-MM-dd HH:mm:ss}' -f $d
  }

  # --- 发送相关 ---
  $script:sendTimes = New-Object System.Collections.Generic.List[datetime]
  # 入场人数统计(滑动窗口), 用于人数爆发时合并感谢
  $script:welcomeTimes = New-Object System.Collections.Generic.List[datetime]
  $script:lastGroupTs = [datetime]::MinValue

  function Can-Send {
    $cfg = $sync.ReplyConfig
    $max = [int]$cfg.limitMax; $win = [int]$cfg.limitSeconds
    if ($max -le 0 -or $win -le 0) { return $true }
    $now = Get-Date
    for ($i = $script:sendTimes.Count - 1; $i -ge 0; $i--) {
      if (($now - $script:sendTimes[$i]).TotalSeconds -gt $win) { $script:sendTimes.RemoveAt($i) }
    }
    if ($script:sendTimes.Count -ge $max) { return $false }
    $script:sendTimes.Add($now)
    return $true
  }

  $focusJs = @'
(function(){
  try{
    var docs=[document];
    var frs=document.querySelectorAll('iframe');
    for(var i=0;i<frs.length;i++){ try{ if(frs[i].contentDocument) docs.push(frs[i].contentDocument); }catch(e){} }
    for(var i=0;i<docs.length;i++){
      var d=docs[i];
      var el=d.querySelector("[data-e2e='chat-input']")
        || d.querySelector("textarea[placeholder]")
        || d.querySelector('[contenteditable="true"]');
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
})()
'@

  $readJs = @'
(function(){
  try{
    var el = window.__dyInput;
    if(!el) return '';
    return (el.value !== undefined ? el.value : (el.innerText||'')).replace(/[\u200b\u200c\u200d\ufeff]/g,'').trim();
  }catch(e){ return ''; }
})()
'@

  function Send-Message([string]$text) {
    try {
      $focus = Invoke-Eval $focusJs
      if (-not $focus) { return 'NO_RESP' }   # 没等到 CDP 响应, 别拿空值当结果
      if ($focus -ne 'FOCUSED') { return $focus }
      $script:cid++
      Send-Cdp @{ id = $script:cid; method = 'Input.insertText'; params = @{ text = $text } }
      Recv-Cdp $script:cid | Out-Null
      Start-Sleep -Milliseconds 250
      $script:cid++
      Send-Cdp @{ id = $script:cid; method = 'Input.dispatchKeyEvent'; params = @{ type = 'rawKeyDown'; key = 'Enter'; code = 'Enter'; windowsVirtualKeyCode = 13; nativeVirtualKeyCode = 13; text = "`r"; unmodifiedText = "`r" } }
      Recv-Cdp $script:cid | Out-Null
      $script:cid++
      Send-Cdp @{ id = $script:cid; method = 'Input.dispatchKeyEvent'; params = @{ type = 'keyUp'; key = 'Enter'; code = 'Enter'; windowsVirtualKeyCode = 13; nativeVirtualKeyCode = 13 } }
      Recv-Cdp $script:cid | Out-Null
      Start-Sleep -Milliseconds 350
      # 输入框已清空 = 发送成功; 仍有内容 = 被拦(未登录/禁言/限流)
      $left = Invoke-Eval $readJs
      if ($left) { return 'BLOCKED' }
      return 'OK'
    } catch { return "ERR:$($_.Exception.Message)" }
  }

  # 取观众称呼: 配置里配了"抖音昵称 = 想叫的称呼"就用称呼, 否则沿用原昵称
  # (语音厅里常有固定几个熟客, 把他们的长昵称改成"张老师""小李"这类, 感谢语更像人说的)
  function Get-DisplayNick([string]$n) {
    if (-not $n) { return $n }
    $map = $sync.NickAlias
    if (-not $map -or $map.Count -eq 0) { return $n }
    $k = $n -replace '\s', ''
    try {
      if ($map.Contains($k)) { return [string]$map[$k] }
      if ($map.Contains($n)) { return [string]$map[$n] }
    } catch {}
    return $n
  }

  # 该类型是否还有"不带 {主播}"的话术可用。
  # 播报里没有收礼人时, 只挑这类话术发; 一条都没有就干脆不发, 避免出现
  # "感谢X送给主播的…" 这种凭空编出来的主播名。
  # 在"本次播报缺什么"的前提下, 该类型是否还有一条能发的话术。
  # 播报里没有收礼主播 → 不能用带 {主播} 的; 没有礼物数量 → 不能用带 {数量} 的。
  # 一条都用不上就干脆不发, 免得凭空编一个主播名或写成"0个"。
  # 保底感谢语: 只有"送出了 XX"这种播报时(单主播/外场常见), 既没有收礼主播也没有数量,
  # 配置里的话术若全都带 {主播} 或 {数量}, 过滤后就一条不剩, 礼物会被整条漏谢。
  # 这条只用 {昵称}{礼物} —— 两个一定读得到的占位符, 作为最后兜底。
  # 只要还有一条配置话术能用, 就不会选它, 避免有主播/数量时发出过于笼统的感谢。
  $script:FallbackGiftTpl = '感谢{昵称}送的{礼物}~'
  $script:ReplyFallback = $false   # 本次 Pick-Reply 是否用了保底, 供日志标注

  function Test-UsableTemplate([string]$kind, [string]$anchorName, [int]$giftCount) {
    $arr = @($sync.ReplyConfig.$kind | Where-Object { $_ -ne $null -and "$_".Trim() -ne '' })
    if ($arr.Count -eq 0 -and $kind -eq 'fansclub') { $arr = @('感谢{昵称}加入粉丝团') }
    if ($arr.Count -eq 0 -and $kind -eq 'share') { $arr = @('感谢{昵称}的推荐') }
    if ($arr.Count -eq 0 -and $kind -eq 'member') { $arr = @('感谢{昵称}开通月度会员') }
    if ($arr.Count -eq 0 -and $kind -eq 'gift') { return $true }   # 有内置保底, 送礼一定发得出
    if ($arr.Count -eq 0) { return $false }
    if (-not $anchorName) { $arr = @($arr | Where-Object { "$_" -notmatch '\{(?:主播|主播名|收礼主播)\}' }) }
    if ($giftCount -le 0) { $arr = @($arr | Where-Object { "$_" -notmatch '\{(?:数量|个数)\}' }) }
    if ($arr.Count -eq 0 -and $kind -eq 'gift') { return $true }
    return ($arr.Count -gt 0)
  }

  function Pick-Reply([string]$kind, [string]$nick, [string]$giftName, [int]$giftCount = 0, [string]$anchorName = '') {
    # 旧配置文件里若没有该字段, @($null).Count 是 1 而不是 0,
    # 所以必须先过滤掉 null/空串, 否则"缺字段就用默认话术"的兜底永远不生效,
    # 结果就是取到空模板、静默不发(表现成"识别到了却没感谢")
    $arr = @($sync.ReplyConfig.$kind | Where-Object { $_ -ne $null -and "$_".Trim() -ne '' })
    # 旧的配置文件里没有 fansclub / share 字段, 缺省时用固定模板, 保证一定有感谢语
    if ($arr.Count -eq 0 -and $kind -eq 'fansclub') { $arr = @('感谢{昵称}加入粉丝团') }
    if ($arr.Count -eq 0 -and $kind -eq 'share') { $arr = @('感谢{昵称}的推荐') }
    if ($arr.Count -eq 0 -and $kind -eq 'member') { $arr = @('感谢{昵称}开通月度会员') }
    $script:ReplyFallback = $false
    if ($arr.Count -eq 0) {
      # 送礼另有内置保底, 其余事件没配就不发
      if ($kind -ne 'gift') { return $null }
      $arr = @($script:FallbackGiftTpl); $script:ReplyFallback = $true
    }
    # 播报里没带收礼主播, 就把带 {主播} 的话术剔掉再挑
    if (-not $anchorName) {
      $arr = @($arr | Where-Object { "$_" -notmatch '\{(?:主播|主播名|收礼主播)\}' })
    }
    # 播报里没读到礼物个数(不是"1个", 而是压根没数字), 同理剔掉带 {数量} 的话术
    if ($giftCount -le 0) {
      $arr = @($arr | Where-Object { "$_" -notmatch '\{(?:数量|个数)\}' })
    }
    # 两轮过滤后一条不剩: 送礼改用内置保底(只带 {昵称}{礼物}), 其余事件这一次不发
    if ($arr.Count -eq 0) {
      if ($kind -ne 'gift') { return $null }
      $arr = @($script:FallbackGiftTpl); $script:ReplyFallback = $true
    }
    $tpl = "$(@($arr | Get-Random))"
    if (-not $tpl.Trim()) { return $null }
    if (-not $giftName) { $giftName = '礼物' }
    # 替换时连同占位符两侧的空格一起吞掉, 保证发出的感谢语里没有多余空格。
    # 占位符: {昵称} 观众称呼 / {礼物} 礼物名 / {数量} 礼物个数 / {主播} 收礼主播名
    # 另外兼容几个同义写法, 免得用户写成 {主播名}{个数} 时替换不掉
    $tpl = $tpl -replace '\s*\{昵称\}\s*', $nick
    $tpl = $tpl -replace '\s*\{(?:礼物|礼品)\}\s*', $giftName
    if ($giftCount -gt 0) { $tpl = $tpl -replace '\s*\{(?:数量|个数)\}\s*', "$giftCount" }
    if ($anchorName) { $tpl = $tpl -replace '\s*\{(?:主播|主播名|收礼主播)\}\s*', $anchorName }
    return $tpl.Trim()
  }

  # 提取礼物名 + 数量 + 收礼主播, 兼容抖音实际的三种写法:
  #   "A 送给 主播昵称 1个小心心"  (真实 DOM 格式, 中间夹着收礼人 → 收礼人就是语音厅里的麦上主播)
  #   "A 送出了 火箭" / "A：送出了 小心心 x3"  (旧格式/事件文案)
  #   "A 送出了 ×2 玫瑰" / "A 送出了 2个嘉年华"
  # 返回 @{ name = 礼物名; count = 个数; anchor = 收礼主播名(可能为空) }
  function Get-GiftInfo([string]$body) {
    $g = ''
    $anchor = ''
    if ($body -match '送给(?:了)?\s*(.+)$') {
      $g = $Matches[1].Trim()
      # "送给 主播名 礼物" / "送给 主播名 1个礼物": 第一个词是收礼主播, 剩下的才是礼物
      if ($g -match '^(\S{1,24})\s+(.+)$') { $anchor = $Matches[1].Trim(); $g = $Matches[2].Trim() }
    } elseif ($body -match '送出(?:了)?\s*(.+)$') {
      $g = $Matches[1].Trim()
    } else {
      $g = $body
    }
    # 节点里常把系统播报粘在礼物名后面(如"点亮粉丝团 × 1 恭喜XX成为在线观众TOP4"), 先切掉
    # "冠名"播报会把冠名者昵称也粘进来, 形如
    #   "1个冰蓝玫瑰 晴天.. 冠名了柠夏yo的真爱玫瑰 恭喜柠夏yo成功点亮真爱玫瑰"
    # 从"某个昵称 + 冠名"处整段切掉, 只留真正的礼物名
    $g = $g -replace '\s*[^\s]{1,24}\s*冠名(?:了)?.*$', ''
    $g = $g -replace '\s*恭喜.*$', ''
    $g = $g -replace '\s*成功点亮.*$', ''
    $g = $g -replace '\s*成为在线观众.*$', ''
    $g = $g -replace '\s*欢迎来到直播间.*$', ''
    $g = $g -replace '\s*为主播点赞.*$', ''
    # 数量: 先认 "x3 / ×3"(礼物名后面跟个数, 连击最常见), 再认 "3个", 最后认 "3 玫瑰" 这种空格分隔
    # 故意不认 "999朵玫瑰" 那种紧贴中文的数字, 避免把礼物名里的数字当数量
    $count = 0
    if ($g -match '[\s]*[x×X]\s*(\d{1,4})') { $count = [int]$Matches[1] }
    if ($count -le 0 -and $g -match '(\d{1,4})\s*个') { $count = [int]$Matches[1] }
    if ($count -le 0 -and $g -match '^\s*(\d{1,4})\s+(?=\S)') { $count = [int]$Matches[1] }
    # 清掉礼物名里的数量前缀/后缀
    $g = $g -replace '^\s*[x×X]\s*\d+\s*', '' -replace '^\s*\d+\s*个\s*', '' -replace '^\s*\d+\s*', ''
    $g = $g -replace '\s*[x×X]\s*\d+\s*$', '' -replace '\s*\d+\s*个\s*$', '' -replace '\s*\d+\s*$', ''
    $g = $g.Trim()
    if (-not $g) { $g = '礼物' }
    # 注意: count 保持 0 表示"播报里没读到数量", 与"确实只有 1 个"区分开;
    # 下游据此跳过带 {数量} 的话术, 不会把 0 或 1 硬塞进去
    return @{ name = $g; count = $count; anchor = $anchor }
  }

  # 老调用点保留: 只要礼物名
  function Get-GiftName([string]$body) { return (Get-GiftInfo $body).name }

  # 一行里连着好几条送礼播报时, 按"发送者 + 送给"的位置切成独立事件。
  # 抖音礼物条在 DOM 里会被拼成一整段文本, 典型两种:
  #   ① 两条礼物连在一起(同一人秒送两次/两人先后送礼都被复用同一个节点)
  #      "不爱用刀 送给 甜心积木屋 1个点亮粉丝团 不爱用刀 送给 甜心积木屋 1个粉丝团灯牌"
  #      不切开就会把两条并成一条, 礼物名变成"点亮粉丝团 … 1个粉丝团灯牌", 只发一条感谢
  #   ② 弹幕后面紧跟一条送礼
  #      "阅茗笙临洛音：老师们绝对没听过《月下》 火星人1号 送给 甜心积木屋 1个粉丝团灯牌"
  #      前面的聊天会把"火星人1号"顶出 Parse-ChatEvent 的 24 字昵称窗口, 礼物整条丢失
  # 只有切出来的头部本身是完整的一条弹幕(带"昵称：")时才真正切;
  # 否则(如"恭喜XX成为在线观众TOP6 张三 送给 …")保留整行, 交给 Parse-ChatEvent 的兜底取名字。
  function Split-GiftRun([string]$t) {
    if (-not $t) { return @($t) }
    $cuts = New-Object System.Collections.ArrayList
    foreach ($m in [regex]::Matches($t, '送给|送出了?')) {
      $p = $m.Index
      if ($p -le 0) { continue }
      $before = $t.Substring(0, $p).TrimEnd()
      if (-not $before) { continue }
      # 紧邻"送给"的那一段就是发送者昵称
      $mm = [regex]::Match($before, '([^\s]{1,24})$')
      if (-not $mm.Success) { continue }
      $st = $mm.Index
      # 昵称可能本身就是两段短的(如"1 7"): 只取到"7"会把人切成两半, 往前并一段
      if ($mm.Groups[1].Value.Length -le 2) {
        $prevTxt = $before.Substring(0, $st).TrimEnd()
        $mp = [regex]::Match($prevTxt, '([0-9A-Za-z]{1,2})$')
        if ($mp.Success) { $st = $mp.Index }
      }
      if ($st -le 0) { continue }   # 这一段从行首开始, 不是切点
      # 只有切点之后确实长得像一条送礼播报(送给 [+主播] N个X)才切,
      # 否则观众聊天里出现的"我 送给 你…"会被误切出来当成送礼
      if ($t.Substring($st) -notmatch '送给\s+(?:\S{1,24}\s+)?\d{1,4}\s*个') { continue }
      if (-not $cuts.Contains($st)) { [void]$cuts.Add($st) }
    }
    if ($cuts.Count -eq 0) { return @($t) }
    $ordered = @($cuts | Sort-Object)
    $head = $t.Substring(0, $ordered[0]).TrimEnd()
    # 头部既不是一条弹幕(无冒号)、本身也不是一条完整事件时, 说明它只是系统播报前缀,
    # 此时不切, 交给 Parse-ChatEvent 的兜底逻辑去取"送给"前的最后一段名字
    if ($head -and ($head -notmatch '[：:]') -and ($head -notmatch '送给|送出了?|来了|为主播点赞|关注了主播|加入了粉丝团|推荐了?直播')) {
      return @($t)
    }
    $out = New-Object System.Collections.ArrayList
    for ($i = 0; $i -lt $ordered.Count; $i++) {
      $st = $ordered[$i]
      $en = if ($i -lt $ordered.Count - 1) { $ordered[$i + 1] } else { $t.Length }
      $seg = $t.Substring($st, $en - $st).Trim()
      if ($seg) { [void]$out.Add($seg) }
    }
    if ($head) { [void]$out.Insert(0, $head) }
    return $out.ToArray()
  }

  # 弹幕节点偶尔把多条消息粘成一行(如"欢迎来到直播间！... 张三：为主播点赞了"),
  # 按"昵称："出现的位置切分, 避免把整段广告词当成昵称
  function Split-ChatLine([string]$t) {
    # 先按送礼事件边界切一层, 再按"昵称："切(两条礼物粘连时必须先切, 否则会并成一条)
    $runs = @(Split-GiftRun $t)
    if ($runs.Count -gt 1) {
      $acc = @()
      foreach ($r1 in $runs) { $acc += @(Split-ChatLine $r1) }
      return $acc
    }
    $t = "$($runs[0])"
    $ms = [regex]::Matches($t, '(?<=^|\s)([^\s：:]{1,24})[：:]')
    if ($ms.Count -eq 0) { return @($t) }
    # 昵称允许带空格(如"1 7：在吃了呢")。只有冒号前那段确实像系统播报/广告(或过长)时,
    # 才把它当成粘连前缀单独切出去; 否则整行从 0 开始, 避免把带空格昵称的前半截吞掉
    $starts = @(0)
    $preTxt = if ($ms[0].Index -gt 0) { $t.Substring(0, $ms[0].Index).Trim() } else { '' }
    $preIsBroadcast = $preTxt -and (($preTxt -match '欢迎|恭喜|抖音|主播|直播间|系统|提示|关注|点赞|礼物|粉丝团|加入了|推荐了|分享了|成为|在线观众|TOP') -or $preTxt.Length -gt 16)
    if ($preIsBroadcast) {
      foreach ($m in $ms) { $starts += $m.Index }
    } else {
      for ($i = 1; $i -lt $ms.Count; $i++) { $starts += $ms[$i].Index }
    }
    $out = @()
    for ($i = 0; $i -lt $starts.Count; $i++) {
      $st = $starts[$i]
      $en = if ($i -lt $starts.Count - 1) { $starts[$i + 1] } else { $t.Length }
      $out += $t.Substring($st, $en - $st).Trim()
    }
    # 修"昵称前半截被切到上一条末尾": 两条弹幕粘连时, 若下一段昵称只有 1~2 位字母数字,
    # 而上一条末尾正好是多出来的那半截(如 "猫尾：是的 1" + "7：在吃了呢" → "猫尾：是的" + "1 7：在吃了呢")
    for ($i = 1; $i -lt $out.Count; $i++) {
      $cur = "$($out[$i])"
      $mCur = [regex]::Match($cur, '^([0-9A-Za-z]{1,2})\s*[：:]')
      if (-not $mCur.Success) { continue }
      $prev = "$($out[$i - 1])"
      if ($prev -notmatch '[：:]') { continue }
      $mPrev = [regex]::Match($prev, '\s([0-9A-Za-z]{1,2})$')
      if (-not $mPrev.Success) { continue }
      $out[$i - 1] = $prev.Substring(0, $mPrev.Index).TrimEnd()
      $out[$i] = $mPrev.Groups[1].Value + ' ' + $cur
    }
    # 再拆一次: 一条聊天后面还粘了"XXX 来了/为主播点赞了"这类事件, 单独切出来,
    # 否则两种消息会显示在同一行
    $res = @()
    foreach ($seg in $out) {
      $seg = "$seg".Trim()
      if (-not $seg) { continue }
      $m2 = [regex]::Match($seg, '\s([^\s：:]{1,24})\s*(来了|进入了直播间|为主播点赞了?|关注了主播|加入了粉丝团)\s*$')
      if ($m2.Success -and $m2.Index -gt 0) {
        $pre = $seg.Substring(0, $m2.Index).TrimEnd()
        # 只有前面确实是"昵称：正文"这种聊天(且正文非空)才拆, 避免把"张三：我妈 来了"切断
        if ($pre -match '[：:]' -and -not ($pre -match '[：:]\s*$')) {
          $res += $pre
          $res += $seg.Substring($m2.Index + 1).Trim()
          continue
        }
      }
      $res += $seg
    }
    return $res
  }

  # 取"标记词"前最后一段文本, 用于系统播报粘连行(见 Parse-ChatEvent 注释)
  function Get-LastNameBefore([string]$t, [string[]]$markers) {
    foreach ($mk in $markers) {
      $m = [regex]::Match($t, '(?:^|\s)([^\s：:]{1,24})\s*' + [regex]::Escape($mk))
      if ($m.Success) { return $m.Groups[1].Value }
    }
    return ''
  }

  # 抓到的"昵称"里若混进系统播报/广告词, 说明这行是粘连行, 需要走兜底
  function Test-NoisyNick([string]$n) {
    if (-not $n) { return $true }
    return ($n -match '恭喜|成为在线观众|欢迎来到直播间|主播|抖音|直播间|推荐了直播')
  }

  # 解析一条事件行, 返回 @{kind;nick;gift}
  # 抖音偶尔把系统播报和弹幕粘成一行, 例如:
  #   "恭喜XXX成为在线观众TOP6 XXX 送给 主播 1个玫瑰"
  # 前面那段播报会把发送者顶出 24 字的匹配窗口, 导致送礼识别不到, 末尾用兜底逻辑再抓一次
  function Parse-ChatEvent([string]$t) {
    $r = @{ kind = $null; nick = ''; gift = ''; count = 0; anchor = '' }
    # 抖音 DOM 里昵称与播报文字之间偶尔夹零宽字符(肉眼看不见, 却会把正则挡住),
    # 统一清掉; 顺便把不换行空格/全角空格归一成普通空格, 让后面的匹配都稳
    if ($t) {
      $t = ($t -replace '[\u200B-\u200F\u202A-\u202E\u2060\uFEFF\u00AD]', '') -replace '[\u00A0\u3000]', ' '
      $t = $t.Trim()
    }
    # "昵称：内容" 一定是观众发言(冒号前后可能有空格), 里面的字只当聊天, 不当事件
    # 昵称本身也可能带空格(如"1 7"), 所以这里允许昵称含空格; 但若是"欢迎来到直播间 张三：xx"
    # 这种粘连行, 取最后一段当昵称, 避免把整句播报词当成昵称
    if ($t -match '^(.{1,24}?)\s*[：:](.*)$') {
      $r.nick = $Matches[1].Trim(); $body = $Matches[2].Trim()
      if (($r.nick -match '\s') -and (Test-NoisyNick $r.nick)) {
        $r.nick = ($r.nick -split '\s+')[-1]
      }
      if ($body -match '^(送给了?|送出了)') {
        $r.kind = 'gift'
        $gi = Get-GiftInfo $body
        $r.gift = $gi.name; $r.count = $gi.count; $r.anchor = $gi.anchor
      }
      elseif ($body -match '^为主播点赞') { $r.kind = 'like' }
      elseif ($body -match '^(关注了主播|加入了粉丝团)') { $r.kind = 'follow' }
      # 注意: "昵称：内容" 是观众自己打的字, 内容里出现"分享了直播"/"推荐了直播"
      # 只是聊天, 不是系统播报, 绝不能据此发"感谢推荐" (1.0.0.8 修)
      return $r
    }

    $kind = $null; $nick = ''
    # 抖音"加入粉丝团"系统播报(无"昵称："前缀), 常见三种写法:
    #   恭喜 猫尾 成为第21名以星⭐成员      (以星⭐ = 粉丝团灯牌名, 可能带表情/符号)
    #   恭喜 猫尾 成为第21名粉丝团成员
    #   欢迎 猫尾 加入粉丝团 / 猫尾 加入了粉丝团
    # 这几类都并入 fansclub, 用配置里的"粉丝团加入语"感谢
    $mf = [regex]::Match($t, '(?:^|\s)恭喜\s*(.{1,24}?)\s*成为\s*.{0,12}?第\s*\d+\s*名\s*.{0,20}?成员')
    if (-not $mf.Success) {
      $mf = [regex]::Match($t, '(?:^|\s)(?:欢迎)?\s*(.{1,24}?)\s*加入(?:了)?\s*.{0,20}?粉丝团')
    }
    if ($mf.Success) {
      $nmf = $mf.Groups[1].Value.Trim()
      if ($nmf -and -not (Test-NoisyNick $nmf)) { $r.kind = 'fansclub'; $r.nick = $nmf; return $r }
    }

    # 会员相关系统播报(无"昵称："前缀), 两种写法归到 member, 用"开通会员感谢语"感谢:
    #   晴天.. 开通了月度会员        (也可能是 季度会员/年度会员/超级会员)
    #   晴天.. 成为会员支持榜 第1
    # 注意: "恭喜XX成为在线观众TOP1" 是观众榜, 不是会员(1.1.4 起不感谢, 只当聊天记录)
    # 放在 fansclub 判断之后: "恭喜XX成为第21名以星⭐成员" 已在上面 return, 不会落到这里
    $mm = [regex]::Match($t, '(?:^|\s)\s*(.{1,24}?)\s*开通(?:了)?\s*.{0,8}?会员')
    if (-not $mm.Success) {
      $mm = [regex]::Match($t, '(?:^|\s)\s*(.{1,24}?)\s*成为\s*.{0,6}?会员支持榜')
    }
    # 含"送给/送出了/来了"的是粘连行, 让位给后面的送礼/入场兜底, 否则会顶掉真事件
    if ($mm.Success -and $t -notmatch '送给|送出了|送给了|来了\s*$') {
      # "恭喜"前缀会连同昵称一起被捕获(^ 先匹配空), 这里剥掉
      $nmm = ($mm.Groups[1].Value -replace '^恭喜\s*', '').Trim()
      if ($nmm -and -not (Test-NoisyNick $nmm)) { $r.kind = 'member'; $r.nick = $nmm; return $r }
    }

    if ($t -match '^(.{1,24}?)\s*来了\s*$') { $kind = 'welcome'; $nick = $Matches[1] }
    elseif ($t -match '^(.{1,24}?)\s*进入了直播间') { $kind = 'welcome'; $nick = $Matches[1] }
    elseif ($t -match '^(.{1,24}?)\s*送(给|出了?)') { $kind = 'gift'; $nick = $Matches[1] }
    elseif ($t -match '^(.{1,24}?)\s*为主播点赞') { $kind = 'like'; $nick = $Matches[1] }
    elseif ($t -match '^(.{1,24}?)\s*(关注了主播|加入了粉丝团)') { $kind = 'follow'; $nick = $Matches[1] }
    # "XX 推荐了直播" —— 系统播报, 观众把直播间推荐出去, 归到 share, 用"推荐直播感谢语"感谢
    # 变体: 推荐直播间 / 推荐了这个直播间
    # 不收 "分享了直播": 观众聊天打这四个字很常见(如"夏之猫尾：分享了直播"), 误判会乱感谢
    elseif ($t -match '^(.{1,24}?)\s*推荐了?(?:直播(?:间)?|这个直播间)') { $kind = 'share'; $nick = $Matches[1] }
    if ($kind -and -not (Test-NoisyNick $nick)) {
      $r.kind = $kind; $r.nick = $nick
      if ($kind -eq 'gift') {
        $gi = Get-GiftInfo $t
        $r.gift = $gi.name; $r.count = $gi.count; $r.anchor = $gi.anchor
      }
      return $r
    }

    # 兜底: 上面因为前缀太长/昵称里混了播报词而失败时, 直接用"送给/送出了"前的最后一段当发送者
    $nm = Get-LastNameBefore $t @('送给', '送出了', '送出')
    if ($nm) {
      $r.kind = 'gift'; $r.nick = $nm
      $gi = Get-GiftInfo $t
      $r.gift = $gi.name; $r.count = $gi.count; $r.anchor = $gi.anchor
      return $r
    }
    # 同理处理"恭喜XX成为在线观众TOP6 张三 来了"这类入场粘连行
    if ($t -match '^(恭喜|欢迎来到直播间)') {
      $nm = Get-LastNameBefore $t @('来了', '进入了直播间')
      if ($nm) { $r.kind = 'welcome'; $r.nick = $nm; return $r }
    }
    # 推荐直播的粘连行: 前缀太长导致昵称被顶出匹配窗口时, 取"推荐了直播"前的最后一段
    $nmS = Get-LastNameBefore $t @('推荐了直播', '推荐了直播间', '推荐直播')
    if ($nmS) { $r.kind = 'share'; $r.nick = $nmS; return $r }
    return $r
  }

  # 自动感谢的反馈行(已发出/未发出/重复跳过/限流)同时写进 txt 日志。
  # 之前只显示在界面里, 关掉窗口就查不到; 现在能事后对着 txt 查"为什么这条没感谢"
  function Write-EventLog([string]$line) {
    $sync.Queue.Enqueue($line)
    try {
      $p = $sync.Out
      if (-not $p) { $p = $out }
      if ($p) { Add-Content -Path $p -Value $line -Encoding UTF8 }
    } catch { }
  }

  function Handle-AutoReply([string]$t) {
    $ev = Parse-ChatEvent $t
    $kind = $ev.kind; $nickRaw = $ev.nick; $giftName = $ev.gift
    $giftCount = 0   # 0 = 播报里没读到数量(与"确实 1 个"区分), 见 Pick-Reply
    if ($ev.count) { try { $giftCount = [int]$ev.count } catch {} }
    if ($giftCount -lt 0) { $giftCount = 0 }
    $anchor = "$($ev.anchor)".Trim()
    if ($kind) {
      # 发送前把昵称里的空格删掉, 避免感谢语中昵称断开
      $nickRaw = ($nickRaw -replace '\s', '')
      # 配置了"昵称 = 称呼"的观众, 感谢语里用称呼; 没配就用原昵称
      $nick = Get-DisplayNick $nickRaw
      $nickTag = $nick
      if ($nickRaw -and $nickRaw -ne $nick) { $nickTag = "$nick($nickRaw)" }
      $on = $false
      switch ($kind) { 'welcome' { $on = $sync.AutoWelcome } 'like' { $on = $sync.AutoLike } 'gift' { $on = $sync.AutoGift } 'follow' { $on = $sync.AutoFollow } 'fansclub' { $on = $sync.AutoFollow } 'share' { $on = $sync.AutoFollow } 'member' { $on = $sync.AutoFollow } }
      # 日志里显示中文类别名(fansclub → 粉丝团, share → 推荐), 便于对着日志排查
      $kname = $kind
      if ($kind -eq 'fansclub') { $kname = '粉丝团' }
      elseif ($kind -eq 'share') { $kname = '推荐' }
      elseif ($kind -eq 'member') { $kname = '会员' }
      if ($on) {
        if (-not $nick) { $nick = '朋友'; $nickTag = $nick }

        # 事件级去重: 同一人、同类事件在窗口内只处理一次, 避免同一句感谢发两遍。
        #   入场 / 点赞 → 用"分钟"级窗口(默认5分钟, 配置项 dupMinutes), 一个人只欢迎一次
        #   送礼 / 关注 → 用秒级窗口(默认120秒); 送礼另按"礼物名"区分, 同人送不同礼物照常感谢
        $dedupSec = 120
        $tmp = 0
        if ([int]::TryParse("$($sync.ReplyConfig.eventDedupSeconds)", [ref]$tmp)) { $dedupSec = $tmp }
        if ($kind -eq 'welcome' -or $kind -eq 'like') {
          $dupMin = 5
          $tmp = 0
          if ([int]::TryParse("$($sync.ReplyConfig.dupMinutes)", [ref]$tmp)) { $dupMin = $tmp }
          if ($dupMin -lt 0) { $dupMin = 0 }
          $dedupSec = $dupMin * 60
        }
        if ($dedupSec -gt 0) {
          if (-not $sync.EventSeen) { $sync.EventSeen = @{} }
          $nowE = Get-Date
          # 去重键带上收礼主播: 语音厅里同一个人给不同主播送同款礼物, 应该各感谢一次
          $eKey = "$kind|$nickRaw|$giftName|$anchor"
          $lastE = $sync.EventSeen[$eKey]
          if ($lastE -and ($nowE - $lastE).TotalSeconds -lt $dedupSec) {
            $tag = ''
            if ($giftName) {
              $tag = " · $giftName"
              if ($giftCount -gt 1) { $tag = "$tag x$giftCount" }
              if ($anchor) { $tag = "$tag @$anchor" }
            }
            $passed = [int](($nowE - $lastE).TotalSeconds)
            $winTxt = if ($dedupSec -ge 60) { "$([int]($dedupSec / 60))分钟" } else { "$dedupSec秒" }
            Write-EventLog "[$(ts)] [重复跳过] $kname ← $nickTag$tag (${winTxt}内已处理过, 距上次 ${passed}秒)"
            return
          }
          # 顺手清理过期的键, 避免表无限长
          if ($sync.EventSeen.Count -gt 400) {
            foreach ($k in @($sync.EventSeen.Keys)) {
              if (($nowE - $sync.EventSeen[$k]).TotalSeconds -ge $dedupSec) { $sync.EventSeen.Remove($k) }
            }
          }
          $sync.EventSeen[$eKey] = $nowE
        }

        # "仅限制入场感谢"模式: 统计滑动窗口内入场人数, 超过阈值时停止逐个感谢, 改发一次群发感谢
        if ($kind -eq 'welcome' -and $sync.ReplyConfig.limitWelcomeOnly) {
          $fsec = 10; $fmax = 4
          [void][int]::TryParse("$($sync.ReplyConfig.floodSeconds)", [ref]$fsec)
          [void][int]::TryParse("$($sync.ReplyConfig.floodMax)", [ref]$fmax)
          if ($fsec -le 0) { $fsec = 10 }
          if ($fmax -le 0) { $fmax = 4 }
          $now = Get-Date
          for ($i = $script:welcomeTimes.Count - 1; $i -ge 0; $i--) {
            if (($now - $script:welcomeTimes[$i]).TotalSeconds -gt $fsec) { $script:welcomeTimes.RemoveAt($i) }
          }
          $script:welcomeTimes.Add($now)
          if ($script:welcomeTimes.Count -gt $fmax) {
            # 群发感谢每个时间窗口最多发一次
            if (($now - $script:lastGroupTs).TotalSeconds -ge $fsec) {
              $gmsg = [string]$sync.ReplyConfig.floodMsg
              if (-not $gmsg) { $gmsg = '感谢各位新来的老师' }
              if (Can-Send) {
                $r = Send-Message $gmsg
                if ($r -eq 'OK') { $sync.SentTotal++; Write-EventLog "[$(ts)] [自动-入场群发] → $gmsg" }
                else { Write-EventLog "[$(ts)] [自动-入场群发 未发出: $r] → $gmsg" }
              } else {
                Write-EventLog "[$(ts)] [限流跳过] 入场群发"
              }
              $script:lastGroupTs = $now
            } else {
              Write-EventLog "[$(ts)] [入场合并] ${fsec}秒内入场已超${fmax}人, 跳过逐个感谢 ← $nickTag"
            }
            return
          }
        }

        $msg = Pick-Reply $kind $nick $giftName $giftCount $anchor
        if ($msg) {
          # 用了内置保底就在日志里标出来, 方便判断是"配置话术"还是"兜底"发出去的
          $logKname = if ($script:ReplyFallback) { "$kname 保底" } else { $kname }
          # "仅限制入场感谢"开启时, 点赞/送礼/关注感谢与模板不受限流约束
          $skipLimit = ($sync.ReplyConfig.limitWelcomeOnly -and $kind -ne 'welcome')
          if ($skipLimit -or (Can-Send)) {
            $r = Send-Message $msg
            if ($r -eq 'OK') { $sync.SentTotal++; Write-EventLog "[$(ts)] [自动-$logKname] → $msg" }
            else { Write-EventLog "[$(ts)] [自动-$logKname 未发出: $r] → $msg" }
          } else {
            Write-EventLog "[$(ts)] [限流跳过] $logKname ← $nickTag"
          }
        } else {
          $why = '该类事件的感谢语为空, 未发送'
          if (-not (Test-UsableTemplate $kind $anchor $giftCount)) {
            $miss = @()
            if (-not $anchor) { $miss += '收礼主播' }
            if ($giftCount -le 0) { $miss += '礼物数量' }
            if ($miss.Count -gt 0) {
              $why = '话术都要' + ($miss -join '和') + ', 本次播报没读到, 未发送'
            }
          }
          Write-EventLog "[$(ts)] [无话术] $kname ← $nickTag ($why)"
        }
      }
    } elseif (-not ($t -match '[：:]') -and $t -match '推荐了直播|加入了粉丝团|关注了主播|为主播点赞|送出了|送给|开通了?.{0,6}会员|会员支持榜|来了\s*$') {
      # 看着像系统播报/事件, 却没解析出类型 —— 记一条, 以后抖音改文案时能第一时间发现
      Write-EventLog "[$(ts)] [未识别] $t"
    } elseif ($nickRaw) {
      $sync.LastNick = ($nickRaw -replace '\s', '')
    }
  }

  try {
    if ($room -match '^\d+$') { $room = "https://live.douyin.com/$room" }

    # --- 找浏览器 ---
    $exe = @(
      "$env:LOCALAPPDATA\Google\Chrome\Application\chrome.exe",
      "C:\Program Files\Google\Chrome\Application\chrome.exe",
      "C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
      "C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
      "C:\Program Files\Microsoft\Edge\Application\msedge.exe"
    ) | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $exe) { $sync.Status = '未找到 Chrome/Edge'; return }

    # --- 启动浏览器(独立profile + 调试端口) ---
    $sync.Status = '正在启动浏览器...'
    # 清理上次可能残留的自动化浏览器, 否则 Chrome 复用旧进程/旧窗口位置
    Get-CimInstance Win32_Process -Filter "Name='chrome.exe' or Name='msedge.exe'" -ErrorAction SilentlyContinue |
      Where-Object { $_.CommandLine -match 'dy_chat_gui_ps' } |
      ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Milliseconds 600
    $port = Get-Random -Minimum 20000 -Maximum 40000
    $proc = Start-Process -FilePath $exe -ArgumentList `
      "--remote-debugging-port=$port", "--disable-blink-features=AutomationControlled", `
      "--no-first-run", "--window-size=1380,900", "--window-position=60,60", `
      # --- 后台保活: 禁用 Chrome 对后台页面的三种节流 ---
      # ① 定时器节流(后台页面 JS 定时器降为1次/秒)
      "--disable-background-timer-throttling", `
      # ② 窗口被遮挡/最小化时冻结渲染进程
      "--disable-backgrounding-occluded-windows", `
      # ③ 后台渲染进程降优先级
      "--disable-renderer-backgrounding", `
      # ④ IntensiveWakeUpThrottling(隐藏5分钟后定时器降到1次/分钟) —— 后台失效的主因
      "--disable-features=IntensiveWakeUpThrottling", `
      "--user-data-dir=$env:TEMP\dy_chat_gui_ps", "about:blank" -PassThru

    $ws = $null
    try {
      $ct = [System.Threading.CancellationToken]::None
      $sync.Buf = New-Object byte[] (4194304)

      # --- 等待 CDP 就绪 ---
      $wsUrl = $null
      foreach ($i in 1..40) {
        if ($sync.Stop) { return }
        try {
          $targets = Invoke-RestMethod "http://127.0.0.1:$port/json/list" -TimeoutSec 2
          $page = $targets | Where-Object { $_.type -eq 'page' } | Select-Object -First 1
          if ($page) { $wsUrl = $page.webSocketDebuggerUrl; break }
        } catch { Start-Sleep -Milliseconds 500 }
      }
      if (-not $wsUrl) { $sync.Status = '浏览器调试端口连接失败'; return }

      $ws = New-Object System.Net.WebSockets.ClientWebSocket
      try {
        [void]$ws.ConnectAsync([Uri]$wsUrl, $ct).GetAwaiter().GetResult()
      } catch {
        $sync.Status = '浏览器调试连接失败, 请重试'
        return
      }

      $script:pageId = $page.id
      $script:mainCtx = $null
      $script:wsDead = $false
      $script:cid = 0   # CDP 请求 ID 必须用 script 作用域: 函数里 $cid++ 只改局部副本会导致 ID 重复, 响应被张冠李戴

      # 取异常最内层的原因(AggregateException 外层信息没有可读性)
      function Get-RealErr($e) {
        $x = $e
        while ($x.InnerException) { $x = $x.InnerException }
        return $x.Message
      }

      function Send-Cdp($obj) {
        $json = $obj | ConvertTo-Json -Depth 8 -Compress
        $bytes = [Text.Encoding]::UTF8.GetBytes($json)
        try {
          # 必须用 [void] 吃掉 Task 的返回值, 否则 VoidTaskResult 会漏进调用方管道
          [void]$ws.SendAsync([ArraySegment[byte]]::new($bytes), 'Text', $true, $ct).GetAwaiter().GetResult()
        } catch {
          $script:wsDead = $true
          throw (Get-RealErr $_.Exception)
        }
      }
      function Recv-Cdp($id) {
        foreach ($try in 1..500) {
          $ms = New-Object System.IO.MemoryStream
          do {
            try {
              $r = $ws.ReceiveAsync([ArraySegment[byte]]::new($sync.Buf), $ct).GetAwaiter().GetResult()
            } catch {
              $script:wsDead = $true
              throw (Get-RealErr $_.Exception)
            }
            $ms.Write($sync.Buf, 0, $r.Count)
          } while (-not $r.EndOfMessage)
          $msg = ([Text.Encoding]::UTF8.GetString($ms.ToArray()) | ConvertFrom-Json)
          # 记录主框架的执行上下文, Runtime.evaluate 需要它才能稳定求值
          if ($msg.method -eq 'Runtime.executionContextCreated' -and $msg.params -and $msg.params.context) {
            $cc = $msg.params.context
            if ($cc.auxData -and $cc.auxData.frameId -eq $script:pageId) { $script:mainCtx = $cc.id }
          }
          if ($msg.id -eq $id) { return $msg }
        }
      }
      function Invoke-Eval($expr) {
        $script:cid++
        $prm = @{ expression = $expr; returnByValue = $true }
        if ($script:mainCtx) { $prm.contextId = $script:mainCtx }
        Send-Cdp @{ id = $script:cid; method = 'Runtime.evaluate'; params = $prm } | Out-Null
        $res = Recv-Cdp $script:cid
        $v = $null
        if ($res -and $res.result -and $res.result.result) { $v = $res.result.result.value }
        if ($null -eq $v -and $script:mainCtx) {
          # 上下文可能已因页面跳转失效, 退回默认上下文重试一次
          $script:mainCtx = $null
          $script:cid++
          Send-Cdp @{ id = $script:cid; method = 'Runtime.evaluate'; params = @{ expression = $expr; returnByValue = $true } } | Out-Null
          $res = Recv-Cdp $script:cid
          if ($res -and $res.result -and $res.result.result) { $v = $res.result.result.value }
        }
        return $v
      }

      # 开启 Runtime 域, 拿到主框架上下文
      $script:cid++
      Send-Cdp @{ id = $script:cid; method = 'Runtime.enable' } | Out-Null
      Recv-Cdp $script:cid | Out-Null
      Invoke-Eval "'ok'" | Out-Null

      # --- 打开直播间 ---
      $sync.Status = '正在打开直播间...'
      $script:cid++
      Send-Cdp @{ id = $script:cid; method = 'Page.navigate'; params = @{ url = $room } }
      Recv-Cdp $script:cid | Out-Null
      Start-Sleep -Seconds 5
      # 跳转后上下文已重建, 先取一次新上下文
      $script:mainCtx = $null
      Invoke-Eval "'ok'" | Out-Null

      # 未开播页面(一直加载中)标题会是房间链接, body 可能出现"该内容暂时无法"等文字,
      # 此时不能误判为"已结束或不存在"——放行, 交给采集循环的"标题持续20秒"判定未开播
      $docTitle0 = "$(Invoke-Eval 'document.title')".Trim()
      $roomNum0 = ''
      if ($room -match '(\d{6,})') { $roomNum0 = $matches[1] }
      $urlTitle0 = $false
      if ([string]::IsNullOrWhiteSpace($docTitle0)) {
        # 空标题(加载中)放行, 不被 body 文字误判为已结束
        $urlTitle0 = $true
      } elseif ($docTitle0 -notmatch '直播') {
        if (($roomNum0 -and $docTitle0 -like "*$roomNum0*") -or ($docTitle0 -eq $room) -or ($docTitle0 -match '^https?://') -or ($docTitle0 -match '^\d{6,}$') -or ($docTitle0 -match '(^|\.)live\.douyin\.com/')) {
          $urlTitle0 = $true
        }
      }
      $status = Invoke-Eval "document.body.innerText.slice(0,3000)"
      if (-not $urlTitle0 -and $status -match '直播已?结束|该内容暂时无法|找不到') {
        $sync.Status = '直播间已结束或不存在'; return
      }

      # --- 读主播昵称: 交给界面写进直播间历史的默认备注 ---
      # 抖音直播页没有固定的外显昵称节点, 内嵌数据的容器名也会随版本变(data-config / RENDER_DATA / application/json).
      # 所以分四路取, 任一命中即可: 内嵌 JSON -> 页面标题 -> og:title -> 页面顶部的主播名节点.
      # 标题是最稳的一路: "子默（国一云缨）的抖音直播间 - 抖音直播" 这类统一按"去掉站名后缀"还原成昵称.
      $anchorJs = @'
(function(){
  try{
    var BAD = /^(抖音|抖音直播|抖音火山版|直播间|正在直播|直播中|首页|全部|推荐|关注|商城)$/;
    function clean(v){
      if (typeof v !== 'string') { return ''; }
      v = v.replace(/[\s\u00a0\u3000]+/g, ' ').trim();
      if (!v || v.length > 40) { return ''; }
      if (BAD.test(v)) { return ''; }
      return v;
    }
    // "子默（国一云缨）的抖音直播间 - 抖音直播" -> "子默（国一云缨）"
    // "【热门】某某正在直播" -> "某某"
    function fromTitle(t){
      t = (t || '').replace(/[\s\u00a0\u3000]+/g, ' ').trim();
      if (!t) { return ''; }
      t = t.replace(/\s*[-_–—|｜]\s*抖音[\s\S]*$/, '').trim();
      t = t.replace(/\s*[-_–—|｜]\s*$/, '').trim();
      t = t.replace(/^(?:[【\[][^】\]]{0,14}[】\]]\s*)+/, '').trim();
      t = t.replace(/(的抖音直播间|的直播间|的抖音直播|的直播|正在直播|直播中|直播间)\s*$/, '').trim();
      return clean(t);
    }
    // 在内嵌数据里找房间主人: anchorInfo / anchor / owner / roomOwner 的 nickname
    function deepFind(o, depth){
      if (!o || typeof o !== 'object' || depth > 7) { return ''; }
      if (!Array.isArray(o)) {
        var keys = ['anchorInfo','anchor_info','anchor','owner','roomOwner','room_owner'];
        for (var i = 0; i < keys.length; i++) {
          var v = o[keys[i]];
          if (v && typeof v === 'object' && typeof v.nickname === 'string') {
            var r = clean(v.nickname);
            if (r) { return r; }
          }
        }
      }
      var n = 0;
      for (var k in o) {
        if (!Object.prototype.hasOwnProperty.call(o, k)) { continue; }
        if (++n > 800) { break; }
        var rr = deepFind(o[k], depth + 1);
        if (rr) { return rr; }
      }
      return '';
    }
    // 1) 页面内嵌数据: data-config / RENDER_DATA(URI 编码) / 各类 application/json
    var bags = [];
    var dc = document.querySelectorAll('script[data-config]');
    for (var a = 0; a < dc.length && a < 12; a++) { bags.push(dc[a].getAttribute('data-config')); }
    var rd = document.getElementById('RENDER_DATA');
    if (rd && rd.textContent) { bags.push(rd.textContent); }
    var ja = document.querySelectorAll('script[type="application/json"]');
    for (var b = 0; b < ja.length && b < 12; b++) { bags.push(ja[b].textContent); }
    for (var c = 0; c < bags.length; c++) {
      var raw = bags[c];
      if (!raw) { continue; }
      var txt = raw;
      if (txt.indexOf('%7B') >= 0 || txt.indexOf('%22') >= 0) {
        try { txt = decodeURIComponent(txt); } catch (e0) {}
      }
      try { var r1 = deepFind(JSON.parse(txt), 0); if (r1) { return r1; } } catch (e1) {}
    }
    // 2) 页面标题: "子默（国一云缨）的抖音直播间 - 抖音直播" -> "子默（国一云缨）"
    var r2 = fromTitle(document.title);
    if (r2) { return r2; }
    // 3) og:title
    var og = document.querySelector('meta[property="og:title"]');
    if (og) { var r3 = fromTitle(og.getAttribute('content')); if (r3) { return r3; } }
    // 4) 页面顶部的主播名节点(限定上半屏, 避开弹幕区里的观众昵称)
    var sels = ['[data-e2e="live-room-anchor-info"] [data-e2e="anchor-name"]',
                '[data-e2e="anchor-name"]',
                '[data-e2e="live-room-anchor-info"]',
                '[class*="anchorName"]',
                '[class*="anchor-name"]'];
    for (var d = 0; d < sels.length; d++) {
      var list = document.querySelectorAll(sels[d]);
      for (var e = 0; e < list.length && e < 6; e++) {
        var el = list[e];
        if (!el || !el.innerText) { continue; }
        var rc = el.getBoundingClientRect ? el.getBoundingClientRect() : null;
        if (rc && rc.top > 600) { continue; }
        var r4 = clean(el.innerText.split(/\r?\n/)[0]);
        if (r4) { return r4; }
      }
    }
    return '';
  }catch(e){ return ''; }
})()
'@
      $anchorName = ''
      $anchorDeadline = $null
      foreach ($attempt in 1..3) {
        if ($sync.Stop) { break }
        try { $anchorName = "$(Invoke-Eval $anchorJs)".Trim() } catch { $anchorName = '' }
        if ($anchorName) { break }
        if ($attempt -lt 3) { Start-Sleep -Milliseconds 1500 }
      }
      if ($anchorName) {
        $sync.AnchorRoom = $room
        $sync.AnchorName = $anchorName
        $sync.Queue.Enqueue("[$(ts)] [主播] $anchorName")
      } else {
        # 首屏没读到先不放弃: 记下补读截止时间, 采集循环里每 15 秒再试一次(页面脚本注入需要时间)
        $anchorDeadline = (Get-Date).AddMinutes(5)
        $pageTitle = ''
        try { $pageTitle = "$(Invoke-Eval 'document.title')".Trim() } catch {}
        $extra = ''
        if ($pageTitle) { $extra = " (页面标题: $pageTitle)" }
        $sync.Queue.Enqueue("[$(ts)] [主播] 首屏未读到昵称, 稍后自动重试$extra")
      }

      # --- 采集弹幕: 逐节点增量比对(新节点=新消息, 节点文本变长=只取新增尾巴), 1 秒轮询 ---
      $poll = @'
(function(){
  try{
    var g = window;
    if(!g.__capBuf) g.__capBuf = [];
    if(!g.__capLast) g.__capLast = {};
    if(!g.__capHist) g.__capHist = {};     // 内容 -> 最后上报时间(跨节点、跨重渲染, 不依赖 DOM 标记)
    var SEL = '[class*="chatroom___item"], [data-e2e="chat-message-item"]';
    var b = document.querySelector('[class*="dy-account-close"]'); if(b) b.click();

    var EVENT_TTL = __EVENT_TTL_MS__; // 单个事件(送礼/入场/点赞/关注)内容去重窗口 = "同一人重复"窗口
    var REPLAY_TTL = 1800000;         // 整批重放判定窗口(30分钟): 重渲染重放的总是较早的历史
    var CHAT_TTL = 60000;             // 普通聊天内容去重窗口
    var FLAP_TTL = 8000;              // 毫秒级重复(容器+叶子同一条报两次)

    function norm(t){ return ('' + (t||'')).replace(/\s+/g,' ').trim(); }
    function isEvent(s){ return /(送出了|送给|为主播点赞|关注了主播|加入了粉丝团|开通了?.{0,6}会员|会员支持榜|成为在线观众|来了$)/.test(s); }
    // 取节点文本: 保留换行!!
    // 弹幕列表里每条消息是独立块, innerText 用换行分隔。以前把换行一起压成空格,
    // 两条弹幕就粘成一行("猫尾：是的" + "1 7：在吃了呢" → "猫尾：是的 1 7：在吃了呢"),
    // 再按"昵称："切就会切错位置: 昵称带空格时, 前半个字符被切到上一行末尾, 只剩 "7：在吃了呢"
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
    // 把一段文本按"昵称："切成单条
    // 昵称允许带空格(如"1 7：在吃了呢"), 只有冒号前那段确实像系统播报/广告时才算"粘连前缀"丢掉,
    // 否则会把带空格昵称的前半截吞掉, 日志里只剩"7：在吃了呢"
    function splitOneLine(t){
      var re = /(?:^|\s)([^\s：:]{1,24})[：:]/g, idxs = [], m;
      while((m = re.exec(t)) !== null){
        idxs.push(m.index + m[0].length - 1 - m[1].length);
      }
      if(!idxs.length) return [t];
      var pre = (idxs[0] > 0) ? t.slice(0, idxs[0]).trim() : '';
      var isBc = /欢迎|恭喜|抖音|主播|直播间|系统|提示|关注|点赞|礼物|粉丝团|加入了|推荐了|分享了|成为|在线观众|TOP/.test(pre) || pre.length > 16;
      var starts = [0];
      if(pre && isBc){ for(var a=0;a<idxs.length;a++) starts.push(idxs[a]); }
      else { for(var b=1;b<idxs.length;b++) starts.push(idxs[b]); }
      var segs = [];
      for(var i=0;i<starts.length;i++){
        var en = (i < starts.length - 1) ? starts[i+1] : t.length;
        segs.push(t.slice(starts[i], en).trim());
      }
      // 兜底: 两条弹幕粘在同一行、且昵称是"1 7"这种带空格的短名时,
      // 前半个字符会被切到上一段末尾("猫尾：是的 1" + "7：在吃了呢"), 这里把它挪回去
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
    // 先按换行切成物理行(每条弹幕一行), 行内再做"昵称："粘连切分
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

    // ---- 1) 收集本次候选消息: 逐节点增量比对 ----
    var nodes = [], list = document.querySelectorAll(SEL);
    for(var i=0;i<list.length;i++){
      var t0 = txtOf(list[i]);
      if(t0) nodes.push({ el: list[i], t: t0 });
    }
    // 排除外层容器(webcast-chatroom___items 这类, innerText = 所有弹幕拼成的一整段)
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
      // 还带换行的说明是没切干净的多行文本, 一行一条分别入候选
      if(s.indexOf('\n') >= 0){
        var ls = s.split('\n');
        for(var lq=0;lq<ls.length;lq++){ if(ls[lq].trim()) addCand(ls[lq]); }
        return;
      }
      s = norm(s);
      if(!s || s.length > 300) return;
      // 没有"昵称："却出现两个以上事件词, 说明仍是拼接文本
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
      if(!prev){
        segs = splitSegs(nd.t);
      } else if(nd.t.indexOf(prev) === 0){
        segs = splitSegs(nd.t.slice(prev.length));
      } else {
        var all = splitSegs(nd.t);
        for(var q=0;q<all.length;q++){
          var s0 = all[q];
          if(!s0) continue;
          if(prev.indexOf(s0) >= 0) continue;   // 不跟上一版重复
          segs.push(s0);
        }
      }
      for(var q3=0;q3<segs.length;q3++){ addCand(segs[q3]); }
    }

    // ---- 2) 整批重放识别 ----
    // 页面重渲染(最小化后恢复/切标签/聊天列表重建)会把一批历史消息当成新节点重新报上来。
    // 特征: 一次就冒出好几条, 且里面有多条是早就出现过的内容(节点上的标记随重建丢了, 只能靠内容认)。
    //  - 整批都是旧内容 → 全丢
    //  - 旧内容混着新消息 → 只丢旧的, 新消息照常上报
    // 单条消息不参与这个判定(单条旧内容可能真的是同一人隔一会儿又发/又送, 交给 EVENT_TTL 处理)
    var now = Date.now(), stale = 0;
    for(var a=0;a<cand.length;a++){
      var h0 = g.__capHist[cand[a]];
      if(h0 && (now - h0) < REPLAY_TTL) stale++;
    }
    if(cand.length >= 2 && stale >= 2){
      var kept = [];
      for(var r=0;r<cand.length;r++){
        var hh = g.__capHist[cand[r]];
        if(hh && (now - hh) < REPLAY_TTL){ g.__capHist[cand[r]] = now; }   // 旧的: 只刷新时间戳
        else { kept.push(cand[r]); }
      }
      cand = kept;
    }

    // ---- 3) 逐条入库 ----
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

    // ---- 4) 清理过期记录(保留 REPLAY_TTL, 整批判定要用) ----
    var lim = now - REPLAY_TTL, keep = {};
    for(var k in g.__capHist){ if(g.__capHist[k] >= lim) keep[k] = g.__capHist[k]; }
    var kn = 0; for(var kk in keep){ kn++; }
    if(kn > 5000){    // 极端情况: 只留最近 3 分钟
      var lim2 = now - 180000, keep2 = {};
      for(var k3 in keep){ if(keep[k3] >= lim2) keep2[k3] = keep[k3]; }
      keep = keep2;
    }
    g.__capHist = keep;
    for(var k4 in g.__capLast){ if(now - g.__capLast[k4] > 120000) delete g.__capLast[k4]; }

    var out = g.__capBuf.splice(0, g.__capBuf.length);
    return JSON.stringify(out);
  }catch(e){ return '[]'; }
})()
'@

      # 事件内容去重窗口 = "同一人重复"窗口(分钟), 默认 5 分钟; 0 视为不限制 → 退回 5 分钟
      $evtMin = 5
      $tmpMin = 0
      if ([int]::TryParse("$($sync.ReplyConfig.dupMinutes)", [ref]$tmpMin) -and $tmpMin -gt 0) { $evtMin = $tmpMin }
      $pollJs = $poll.Replace('__EVENT_TTL_MS__', "$($evtMin * 60 * 1000)")
      # 整批重放判定窗口(分钟): 页面重渲染重放的总是较早的历史消息, 用稍长的窗口才认得出来
      $replayMin = 30

      # 每次开始监听先清空上一轮遗留的缓冲/去重表(节点上的"上次文本"标记保留, 避免重复感谢老消息)
      try { Invoke-Eval 'try{window.__capBuf=[];window.__capLast={};}catch(e){} "ok"' | Out-Null } catch {}

      $sync.Running = $true
      $sync.Status = '监听中...'
      $start = Get-Date
      # 后台监测计数: 每 10 次轮询(约10秒)查一次页面可见性
      $visCnt = 0
      $bgWarned = $false
      # 关播检测: 每约10秒查一次页面文字, 开播中途关播也能及时发现
      $roomEnded = $false
      $endCheckCnt = 0
      # 未开播检测: 网页标题持续20秒为房间链接 => 判定未开播
      $titleRoomSince = $null
      $roomNum = ''
      if ($room -match '(\d{6,})') { $roomNum = $matches[1] }
      # 主播昵称补读: 首屏没读到时, 每 15 轮(约15秒)再试一次, 5 分钟内读到就补上
      $anchorTick = 0
      if (-not $anchorDeadline) { $anchorDeadline = $null }
      while (-not $sync.Stop) {
        try {
          # 未开播检测: 网页标题持续20秒为房间链接(且无弹幕) => 判定未开播
          try {
            $docTitle = "$(Invoke-Eval 'document.title')".Trim()
            $sync.DbgTitle = $docTitle
            $titleIsRoom = $false
            if ([string]::IsNullOrWhiteSpace($docTitle)) {
              # 加载中页面 document.title 为空, 视为未开播特征
              $titleIsRoom = $true
            } elseif ($docTitle -notmatch '直播') {
              if (($roomNum -and $docTitle -like "*$roomNum*") -or ($docTitle -eq $room) -or ($docTitle -eq $roomNum) -or ($docTitle -match '^https?://') -or ($docTitle -match '^\d{6,}$') -or ($docTitle -match '(^|\.)live\.douyin\.com/')) {
                $titleIsRoom = $true
              }
            }
            $sync.DbgIsRoom = $titleIsRoom
            $sync.DbgTotal = $sync.Total
            $sync.DbgSec = if ($titleRoomSince) { [int](((Get-Date) - $titleRoomSince).TotalSeconds) } else { -1 }
            if ($titleIsRoom -and $sync.Total -eq 0) {
              if (-not $titleRoomSince) { $titleRoomSince = Get-Date }
              elseif (((Get-Date) - $titleRoomSince).TotalSeconds -ge 20) {
                $sync.Status = '直播间未开播'
                $sync.Queue.Enqueue("[$(ts)] [未开播] 网页标题持续为房间链接超过20秒, 停止采集")
                $roomEnded = $true
                $sync.Stop = $true
                break
              }
            } else {
              $titleRoomSince = $null
            }
          } catch {}
          # 运行时检测直播间是否已关播(开播中途结束): 每约10秒查一次页面文字
          $endCheckCnt++
          if ($endCheckCnt -ge 10) {
            $endCheckCnt = 0
            try {
              $pageTxt = "$(Invoke-Eval 'document.body.innerText.slice(0,3000)')"
              # 标题为房间链接(加载中/未开播)时, 不被 body 的结束关键词误判
              if (-not $titleIsRoom -and $pageTxt -match '直播已?结束|该内容暂时无法|主播暂时离开|找不到该直播|直播已关闭') {
                $sync.Status = '直播间已结束或不存在'
                $sync.Queue.Enqueue("[$(ts)] [结束] 检测到直播间已关播, 停止采集")
                $roomEnded = $true
                $sync.Stop = $true
                break
              }
            } catch {}
          }
          if (-not $sync.AnchorName -and $anchorDeadline -and (Get-Date) -lt $anchorDeadline) {
            $anchorTick++
            if (($anchorTick % 15) -eq 0) {
              $an = ''
              try { $an = "$(Invoke-Eval $anchorJs)".Trim() } catch { $an = '' }
              if ($an) {
                $sync.AnchorRoom = $room
                $sync.AnchorName = $an
                $anchorDeadline = $null
                $sync.Queue.Enqueue("[$(ts)] [主播] $an")
              }
            }
          }
          # 只取字符串结果(防止内部 Task 返回值混入), 且必须是合法 JSON 数组
          $raws = @(Invoke-Eval $pollJs | Where-Object { $_ -is [string] })
          $arr = @()
          if ($raws.Count -gt 0) {
            $raw = [string]$raws[$raws.Count - 1]
            if ($raw.TrimStart().StartsWith('[')) { $arr = @($raw | ConvertFrom-Json) }
          }
          # 一行里可能粘了好几条消息(节点复用/容器文本), 先全部切成单条存起来, 再整批判定,
          # 这样日志里不会把多条弹幕堆成一行, 也能认出"整批历史被重放"的情况
          $segs = New-Object System.Collections.ArrayList
          foreach ($t in $arr) {
            # 过滤空内容(弹幕区偶发的空白条目/空对象), 避免刷无意义日志
            $s = "$t".Trim()
            if (-not $s) { continue }
            foreach ($seg in (Split-ChatLine $s)) {
              $seg = "$seg".Trim()
              # 去掉抖音固定的合规提示(不是弹幕), 但保留同一行里真正的那条消息
              $seg = $seg -replace '\s*欢迎来到直播间[！!]\s*抖音严禁.*$', ''
              $seg = $seg -replace '\s*抖音严禁未成年人.*$', ''
              $seg = $seg.Trim()
              if ($seg) { [void]$segs.Add($seg) }
            }
          }
          # 页面重渲染兜底(浏览器页面状态丢失后 JS 端记不住历史): 一次来 2 条以上,
          # 且里面有 2 条以上是最近 N 分钟内出现过的内容, 判定为历史重放 —— 丢掉旧的那几条, 新消息照常处理
          if ($segs.Count -ge 2) {
            $nowD = Get-Date
            $oldCnt = 0
            foreach ($sg in $segs) {
              $tOld = $sync.CapHist["h|$sg"]
              if ($tOld -and ($nowD - $tOld).TotalSeconds -lt ($replayMin * 60)) { $oldCnt++ }
            }
            if ($oldCnt -ge 2) {
              $keep = New-Object System.Collections.ArrayList
              foreach ($sg in $segs) {
                $tOld = $sync.CapHist["h|$sg"]
                if ($tOld -and ($nowD - $tOld).TotalSeconds -lt ($replayMin * 60)) { $sync.CapHist["h|$sg"] = $nowD }
                else { [void]$keep.Add($sg) }
              }
              $sync.Queue.Enqueue("[$(ts)] [重复丢弃] 页面重渲染, 忽略 $($segs.Count - $keep.Count) 条重放的历史消息")
              $segs = $keep
            }
          }
          foreach ($seg in $segs) {
            $sync.CapHist["h|$seg"] = Get-Date
            $line = "[$(ts)] $seg"
            $sync.Queue.Enqueue($line)
            $sync.Total++
            Add-Content -Path $out -Value $line -Encoding UTF8
            Handle-AutoReply $seg
          }
          # 历史表定期瘦身, 避免长时间直播越积越大
          if ($sync.CapHist.Count -gt 3000) {
            $limD = (Get-Date).AddMinutes(-$replayMin)
            foreach ($hk in @($sync.CapHist.Keys)) {
              if ($sync.CapHist[$hk] -lt $limD) { $sync.CapHist.Remove($hk) }
            }
          }
        } catch {
          if (-not $sync.Stop) {
            $real = Get-RealErr $_.Exception
            if ($script:wsDead) {
              # 调试连接已断开(页面刷新/浏览器被关/网络抖动), 自动尝试重连
              $sync.Status = '连接断开, 正在自动重连...'
              $ok = $false
              for ($att = 1; $att -le 3; $att++) {
                try {
                  $tg = Invoke-RestMethod "http://127.0.0.1:$port/json/list" -TimeoutSec 2
                  $pg = $tg | Where-Object { $_.type -eq 'page' -and $_.webSocketDebuggerUrl } | Select-Object -First 1
                  if (-not $pg) { throw '未找到可连接的页面' }
                  if ($ws) { try { $ws.Dispose() } catch {} }
                  $ws = New-Object System.Net.WebSockets.ClientWebSocket
                  [void]$ws.ConnectAsync([Uri]$pg.webSocketDebuggerUrl, $ct).GetAwaiter().GetResult()
                  $script:pageId = $pg.id
                  $script:mainCtx = $null
                  $script:wsDead = $false
                  Invoke-Eval "'ok'" | Out-Null
                  $ok = $true
                  break
                } catch {
                  $script:wsDead = $true
                  Start-Sleep -Milliseconds 900
                }
              }
              if ($ok) {
                $sync.Status = '已自动重连, 继续监听...'
                $sync.Queue.Enqueue("[$(ts)] [重连] 调试连接已恢复, 继续采集")
              } else {
                $sync.Status = ("连接已断开: " + $real + " (请停止后重新开始)").Substring(0, [Math]::Min(60, ("连接已断开: " + $real + " (请停止后重新开始)").Length))
                Start-Sleep -Seconds 2
              }
            } else {
              $msg2 = "读取异常: " + $real
              $sync.Status = $msg2.Substring(0, [Math]::Min(60, $msg2.Length))
            }
          }
        }
        # 处理模板发送请求 ("仅限制入场感谢"开启时模板不受限流)
        while ($sync.SendQueue.Count -gt 0) {
          $msg = $sync.SendQueue.Dequeue()
          if ($sync.ReplyConfig.limitWelcomeOnly -or (Can-Send)) {
            $r = Send-Message $msg
            if ($r -eq 'OK') { $sync.SentTotal++; $sync.Queue.Enqueue("[$(ts)] [模板] → $msg") }
            else { $sync.Queue.Enqueue("[$(ts)] [模板 未发出: $r] → $msg") }
          } else {
            $sync.Queue.Enqueue("[$(ts)] [限流跳过] 模板: $msg")
          }
        }
        if ($secs -gt 0 -and ((Get-Date) - $start).TotalSeconds -ge $secs) { break }
        # --- 后台监测: 页面被最小化/切走时 Chrome 会节流页面 JS, 弹幕就不进 DOM 了 ---
        # 每 10 秒查一次可见性; 发现 hidden 就用 CDP 的 Page.bringToFront 把页面拉回前台,
        # 并在日志里说明(只在状态变化时记一条, 不刷屏)
        $visCnt++
        if ($visCnt -ge 10) {
          $visCnt = 0
          $vs = ''
          try { $vs = "$(Invoke-Eval 'try{document.visibilityState}catch(e){""error""}')" } catch {}
          if ($vs -eq 'hidden') {
            $ok2 = $false
            try {
              $script:cid++
              Send-Cdp @{ id = $script:cid; method = 'Page.bringToFront' } | Out-Null
              Recv-Cdp $script:cid | Out-Null
              $ok2 = $true
            } catch {}
            if (-not $bgWarned) {
              if ($ok2) { $sync.Queue.Enqueue("[$(ts)] [后台保活] 检测到浏览器页面在后台(会被Chrome节流), 已自动拉回前台") }
              else { $sync.Queue.Enqueue("[$(ts)] [后台保活] 浏览器页面在后台, 自动恢复失败 - 请手动点开浏览器窗口") }
              $bgWarned = $true
            }
          } elseif ($vs -eq 'visible') {
            $bgWarned = $false
          }
        }
        # 1 秒取一次缓冲: 消息本身由页面的 observer 实时收集, 这里只是把缓冲搬过来
        Start-Sleep -Seconds 1
      }
      if (-not $roomEnded) { $sync.Status = "已停止, 共捕获 $($sync.Total) 条" }
    }
    finally {
      if ($ws) { $ws.Dispose() }
      Get-CimInstance Win32_Process -Filter "Name='chrome.exe' or Name='msedge.exe'" |
        Where-Object { $_.CommandLine -match 'dy_chat_gui_ps' } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -Confirm:$false -ErrorAction SilentlyContinue }
      if ($proc -and -not $proc.HasExited) { try { $proc.Kill() } catch {} }
      $sync.Running = $false
    }
  }
  catch {
    $sync.Status = "出错: $($_.Exception.Message)"
    $sync.Running = $false
  }
}

# ============ 界面 (XAML) ============
[xml]$xamlDoc = @'
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        Title="抖音直播弹幕捕获器" Height="820" Width="780"
        WindowStartupLocation="CenterScreen" Background="#F5F6F8">
  <Grid Margin="14">
    <Grid.RowDefinitions>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="*"/>
      <RowDefinition Height="Auto"/>
    </Grid.RowDefinitions>

    <Grid Grid.Row="0">
      <Grid.ColumnDefinitions>
        <ColumnDefinition Width="72"/>
        <ColumnDefinition Width="*"/>
        <ColumnDefinition Width="Auto"/>
      </Grid.ColumnDefinitions>
      <TextBlock Text="直播间:" VerticalAlignment="Center" FontSize="14"/>
      <ComboBox x:Name="RoomBox" Grid.Column="1" Height="30" FontSize="14" IsEditable="True"
                IsTextSearchEnabled="False" VerticalContentAlignment="Center" MaxDropDownHeight="330"
                TextSearch.TextPath="Url" Padding="4,0"
                ToolTip="粘贴直播间链接 https://live.douyin.com/xxxxx 或直接填房间号; 点右侧箭头可从「历史」里挑, 链接后面的浅色字是备注">
        <ComboBox.ItemContainerStyle>
          <Style TargetType="ComboBoxItem">
            <Setter Property="Padding" Value="7,5"/>
            <Setter Property="HorizontalContentAlignment" Value="Stretch"/>
          </Style>
        </ComboBox.ItemContainerStyle>
        <ComboBox.ItemTemplate>
          <DataTemplate>
            <Grid>
              <Grid.ColumnDefinitions>
                <ColumnDefinition Width="Auto"/>
                <ColumnDefinition Width="*"/>
              </Grid.ColumnDefinitions>
              <TextBlock Grid.Column="0" Text="{Binding Url}" FontSize="12.5" Foreground="#202124"/>
              <TextBlock Grid.Column="1" Text="{Binding Note}" Margin="8,0,2,0" FontSize="12"
                         Foreground="#A8AEB5" VerticalAlignment="Center" TextTrimming="CharacterEllipsis"/>
            </Grid>
          </DataTemplate>
        </ComboBox.ItemTemplate>
      </ComboBox>
      <Button x:Name="HistoryBtn" Grid.Column="2" Content="历史 ▾" Width="72" Height="30" Margin="6,0,0,0" FontSize="12.5"
              ToolTip="填过的直播间都会记下来, 备注默认是主播昵称; 下次点一下就能放回上面"/>
    </Grid>

    <Grid Grid.Row="1" Margin="0,8,0,0">
      <Grid.ColumnDefinitions>
        <ColumnDefinition Width="72"/>
        <ColumnDefinition Width="*"/>
        <ColumnDefinition Width="Auto"/>
        <ColumnDefinition Width="90"/>
        <ColumnDefinition Width="Auto"/>
      </Grid.ColumnDefinitions>
      <TextBlock Text="保存到:" VerticalAlignment="Center" FontSize="14"/>
      <TextBox x:Name="OutBox" Grid.Column="1" Height="30" FontSize="13" VerticalContentAlignment="Center"/>
      <Button x:Name="BrowseBtn" Grid.Column="2" Content="浏览..." Width="64" Height="30" Margin="6,0,0,0"/>
      <TextBlock Grid.Column="3" Text="时长(分):" VerticalAlignment="Center" FontSize="14" Margin="8,0,0,0" HorizontalAlignment="Right"/>
      <TextBox x:Name="MinBox" Grid.Column="4" Height="30" Width="74" FontSize="13" VerticalContentAlignment="Center" Text="0"
               ToolTip="0 = 持续监听直到手动停止"/>
    </Grid>

    <Grid Grid.Row="2" Margin="0,10,0,0">
      <Grid.ColumnDefinitions>
        <ColumnDefinition Width="*"/>
        <ColumnDefinition Width="Auto"/>
        <ColumnDefinition Width="Auto"/>
      </Grid.ColumnDefinitions>
      <StackPanel Orientation="Horizontal" VerticalAlignment="Center">
        <Ellipse x:Name="Dot" Width="10" Height="10" Fill="#9AA0A6" VerticalAlignment="Center"/>
        <TextBlock x:Name="StatusText" Text="就绪" Margin="7,0,0,0" VerticalAlignment="Center" FontSize="13" Foreground="#444"/>
        <TextBlock x:Name="CountText" Text="已捕获: 0 条 | 已发送: 0" Margin="18,0,0,0" VerticalAlignment="Center" FontSize="13" FontWeight="Bold" Foreground="#1A73E8"/>
      </StackPanel>
      <Button x:Name="StopBtn" Grid.Column="1" Content="■ 停止" Width="96" Height="34" FontSize="14" IsEnabled="False" Margin="0,0,8,0"/>
      <Button x:Name="StartBtn" Grid.Column="2" Content="● 开始捕获" Width="120" Height="34" FontSize="14" Background="#1A73E8" Foreground="White"/>
    </Grid>

    <Border Grid.Row="3" Background="White" Margin="0,10,0,0" CornerRadius="6" BorderBrush="#DADCE0" BorderThickness="1" Padding="8,6">
      <Grid>
        <Grid.RowDefinitions>
          <RowDefinition Height="Auto"/>
          <RowDefinition Height="Auto"/>
        </Grid.RowDefinitions>
        <StackPanel Grid.Row="0" Orientation="Horizontal" VerticalAlignment="Center">
          <TextBlock Text="自动感谢:" VerticalAlignment="Center" FontSize="13" FontWeight="Bold" Foreground="#333"/>
          <CheckBox x:Name="ChkWelcome" Content="欢迎入场" Margin="14,0,0,0" VerticalAlignment="Center" FontSize="13"/>
          <CheckBox x:Name="ChkLike" Content="感谢点赞" Margin="14,0,0,0" VerticalAlignment="Center" FontSize="13"/>
          <CheckBox x:Name="ChkGift" Content="感谢送礼" Margin="14,0,0,0" VerticalAlignment="Center" FontSize="13"/>
          <CheckBox x:Name="ChkFollow" Content="关注/粉丝团/推荐/会员" Margin="14,0,0,0" VerticalAlignment="Center" FontSize="13" ToolTip="同时控制 关注主播 / 加入粉丝团(恭喜XX成为第N名…成员) / 推荐了直播 / 会员(开通了月度会员、成为会员支持榜第N) 这四类互动感谢, 四者话术分别配置"/>
          <Button x:Name="ConfigBtn" Content="⚙ 话术/模板配置" Width="124" Height="26" Margin="16,0,0,0" FontSize="12"/>
        </StackPanel>
        <ScrollViewer Grid.Row="1" Margin="0,8,0,0" MaxHeight="120" VerticalScrollBarVisibility="Auto" HorizontalScrollBarVisibility="Disabled">
          <StackPanel x:Name="TplHost"/>
        </ScrollViewer>
      </Grid>
    </Border>

    <Border Grid.Row="5" Background="White" Margin="0,10,0,0" CornerRadius="6" BorderBrush="#DADCE0" BorderThickness="1">
      <TextBox x:Name="LogBox" IsReadOnly="True" FontFamily="Consolas" FontSize="12.5"
               VerticalScrollBarVisibility="Auto" HorizontalScrollBarVisibility="Auto"
               Background="Transparent" BorderThickness="0" Padding="8"
               TextWrapping="NoWrap" Text="弹幕将在这里实时显示..."/>
    </Border>

    <TextBlock Grid.Row="6" Margin="0,6,0,0" FontSize="11.5" Foreground="#80868B"
               Text="提示: 模板在配置窗口用 {} 标出空缺处(段数不限, 可新增/删除, 模板1、2为默认); 主界面只填空缺即可发送; 自动感谢与模板发言需先扫码登录; 同一人默认 5 分钟内只欢迎一次入场与点赞(配置里可改); 浏览器页面重渲染时会把历史弹幕重放, 这些会自动忽略(日志记 [重复丢弃]); 入场人数爆发时自动合并为一条群发感谢; 退出时自动保存本次界面配置。"/>
  </Grid>
</Window>
'@

$reader = New-Object System.Xml.XmlNodeReader $xamlDoc
$window = [Windows.Markup.XamlReader]::Load($reader)
# 窗口图标: 不要用 BitmapFrame 给 Window.Icon 赋值。
# 这样赋值时 WPF 只会取 ico 的第 0 帧(16x16), 且转成窗口 HICON 时会丢掉 alpha 通道,
# 任务栏再放大到 30/32px 就成了"糊掉的直角方块"。
# 不赋值时系统直接读 exe 内嵌的 RT_GROUP_ICON(9 档尺寸, 逐档带圆角) 或 MSIX 包内的
# Assets\Square44x44Logo.*, 小尺寸也是清晰的圆角。dy_icon.ico 仍随包分发, 供安装包/商店使用。
# 主窗口标题带上版本号
$window.Title = "抖音直播弹幕捕获器 v$script:AppVersion"

$ctl = @{}
foreach ($n in 'RoomBox','HistoryBtn','OutBox','BrowseBtn','MinBox','StartBtn','StopBtn','LogBox','StatusText','CountText','Dot',
               'ChkWelcome','ChkLike','ChkGift','ChkFollow','ConfigBtn','TplHost') {
  $ctl[$n] = $window.FindName($n)
}

$script:logLines = New-Object System.Collections.Generic.List[string]
$script:logInited = $false      # 是否已经有内容(避免和 XAML 里的占位文字拼在一起)

# 把日志视图拉到底部。
# 注意: 刚写入文本时 WPF 还没重新排版, 直接 ScrollToEnd 只会滚到"上一版内容的末尾",
# 看起来就像没滚到底。所以这里滚两次: 先滚一次, 再用 Dispatcher 排队一次(等排版完成后再滚)。
function Scroll-LogToEnd {
  $lb = $ctl.LogBox
  if (-not $lb) { return }
  try {
    $lb.CaretIndex = $lb.Text.Length
    $lb.ScrollToEnd()
  } catch {}
  try {
    $lb.Dispatcher.BeginInvoke([System.Windows.Threading.DispatcherPriority]::Background, [System.Action]{
      try {
        $box = $script:ctl.LogBox
        $box.CaretIndex = $box.Text.Length
        $box.ScrollToEnd()
        # 再兜一层: 直接操作内部 ScrollViewer, 保证真的停在最底部
        $sv = $box.Template.FindName('PART_ContentHost', $box)
        if ($sv) { $sv.ScrollToVerticalOffset($sv.ScrollableHeight) }
      } catch {}
    }) | Out-Null
  } catch {}
}

function Add-Log([string]$text, [switch]$NoScroll) {
  $script:logLines.Add($text)
  $rebuild = $false
  # 超过 600 行时一次性砍掉最老的 200 行, 避免每加一行都重写整个文本框
  if ($script:logLines.Count -gt 600) {
    $script:logLines.RemoveRange(0, 200)
    $rebuild = $true
  }
  try {
    if ($rebuild -or (-not $script:logInited)) {
      $ctl.LogBox.Text = ($script:logLines -join "`r`n")
      $script:logInited = $true
    } else {
      $ctl.LogBox.AppendText("`r`n" + $text)
    }
  } catch {}
  if (-not $NoScroll) { Scroll-LogToEnd }
}

function Format-Ts { '{0:yyyy-MM-dd HH:mm:ss}' -f (Get-Date) }

# --- 浏览按钮 ---
$ctl.BrowseBtn.Add_Click({
  $dlg = New-Object Microsoft.Win32.SaveFileDialog
  $dlg.Filter = '文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*'
  $dlg.FileName = "douyin_chat_$(Get-Date -Format yyyyMMdd_HHmmss).txt"
  if ($dlg.ShowDialog()) { $ctl.OutBox.Text = $dlg.FileName }
})

# --- 自动感谢开关 ---
$ctl.ChkWelcome.Add_Click({ $sync.AutoWelcome = [bool]$ctl.ChkWelcome.IsChecked })
$ctl.ChkLike.Add_Click({    $sync.AutoLike    = [bool]$ctl.ChkLike.IsChecked })
$ctl.ChkGift.Add_Click({    $sync.AutoGift    = [bool]$ctl.ChkGift.IsChecked })
$ctl.ChkFollow.Add_Click({  $sync.AutoFollow  = [bool]$ctl.ChkFollow.IsChecked })

# --- 配置窗口 ---
$ctl.ConfigBtn.Add_Click({
  $cfg = $sync.ReplyConfig
  [xml]$cx = @'
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        Title="话术与模板配置" Height="780" Width="620" MinWidth="520" MinHeight="560"
        WindowStartupLocation="CenterOwner" Background="#F5F6F8">
  <ScrollViewer VerticalScrollBarVisibility="Auto" HorizontalScrollBarVisibility="Disabled">
    <Grid Margin="14">
    <Grid.RowDefinitions>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="Auto"/>
      <RowDefinition Height="Auto"/>
    </Grid.RowDefinitions>
    <TextBlock Grid.Row="0" Text="欢迎入场语 (每行一条, 支持 {昵称}):" FontSize="13"/>
    <TextBox x:Name="CfgWelcome" Grid.Row="0" Margin="0,4,0,0" Height="68" AcceptsReturn="True" TextWrapping="Wrap"
             VerticalScrollBarVisibility="Auto" FontSize="12.5" HorizontalAlignment="Stretch"/>
    <TextBlock Grid.Row="1" Text="感谢点赞语 (每行一条, 支持 {昵称}):" FontSize="13" Margin="0,10,0,0"/>
    <TextBox x:Name="CfgLike" Grid.Row="1" Margin="0,4,0,0" Height="56" AcceptsReturn="True" TextWrapping="Wrap"
             VerticalScrollBarVisibility="Auto" FontSize="12.5" HorizontalAlignment="Stretch"/>
    <TextBlock Grid.Row="2" Text="感谢送礼语 (每行一条, 支持 {昵称} {礼物} {数量} {主播}):" FontSize="13" Margin="0,10,0,0"
               ToolTip="例: 感谢{昵称}给{主播}送的{数量}个{礼物}~  |  {数量}=礼物个数, {主播}=收礼主播。播报里没读到数量或收礼人时, 会自动跳过带这两个占位符的话术; 若话术全都被跳过(例如只播报&quot;送出了 人气票&quot;), 会改用内置保底语: 感谢{昵称}送的{礼物}~"/>
    <TextBox x:Name="CfgGift" Grid.Row="2" Margin="0,4,0,0" Height="72" AcceptsReturn="True" TextWrapping="Wrap"
             VerticalScrollBarVisibility="Auto" FontSize="12.5" HorizontalAlignment="Stretch"/>
    <TextBlock Grid.Row="3" Text="感谢关注语 (每行一条, 支持 {昵称}):" FontSize="13" Margin="0,10,0,0"/>
    <TextBox x:Name="CfgFollow" Grid.Row="3" Margin="0,4,0,0" Height="56" AcceptsReturn="True" TextWrapping="Wrap"
             VerticalScrollBarVisibility="Auto" FontSize="12.5" HorizontalAlignment="Stretch"/>
    <TextBlock Grid.Row="4" Text="感谢粉丝团加入语 (每行一条, 支持 {昵称}; 对应&quot;恭喜XX成为第N名以星⭐成员&quot;这类播报):" FontSize="13" Margin="0,10,0,0" TextWrapping="Wrap"/>
    <TextBox x:Name="CfgFansClub" Grid.Row="4" Margin="0,4,0,0" Height="40" AcceptsReturn="True" TextWrapping="Wrap"
             VerticalScrollBarVisibility="Auto" FontSize="12.5" HorizontalAlignment="Stretch"/>
    <TextBlock Grid.Row="5" Text="感谢推荐直播语 (每行一条, 支持 {昵称}; 对应&quot;XX 推荐了直播&quot;):" FontSize="13" Margin="0,10,0,0" TextWrapping="Wrap"/>
    <TextBox x:Name="CfgShare" Grid.Row="5" Margin="0,4,0,0" Height="40" AcceptsReturn="True" TextWrapping="Wrap"
             VerticalScrollBarVisibility="Auto" FontSize="12.5" HorizontalAlignment="Stretch"/>
    <TextBlock Grid.Row="6" Text="感谢开通会员语 (每行一条, 支持 {昵称}; 对应&quot;XX 开通了月度会员&quot; &quot;XX 成为会员支持榜 第1&quot;; 观众榜(在线观众TOP1)不算会员):" FontSize="13" Margin="0,10,0,0" TextWrapping="Wrap"/>
    <TextBox x:Name="CfgMember" Grid.Row="6" Margin="0,4,0,0" Height="40" AcceptsReturn="True" TextWrapping="Wrap"
             VerticalScrollBarVisibility="Auto" FontSize="12.5" HorizontalAlignment="Stretch"/>
    <TextBlock Grid.Row="7" Text="模板 (固定文字直接写, 空缺处用 {} 标出, 段数不限; 模板1、2为默认不可删除, 可新增/删除更多):" FontSize="13" Margin="0,10,0,0" TextWrapping="Wrap"/>
    <ScrollViewer Grid.Row="7" Margin="0,4,0,0" MaxHeight="150" VerticalScrollBarVisibility="Auto" HorizontalScrollBarVisibility="Disabled">
      <StackPanel x:Name="CfgTplHost"/>
    </ScrollViewer>
    <Button x:Name="CfgTplAdd" Grid.Row="8" Content="＋ 新增模板" Width="110" Height="26" Margin="0,6,0,0" HorizontalAlignment="Left" FontSize="12.5"/>
    <StackPanel Grid.Row="9" Margin="0,12,0,0">
      <StackPanel Orientation="Horizontal">
        <TextBlock Text="发言限流: 每" VerticalAlignment="Center" FontSize="13"/>
        <TextBox x:Name="CfgSec" Width="56" Height="26" Margin="5,0" TextAlignment="Center" VerticalContentAlignment="Center"/>
        <TextBlock Text="秒最多" VerticalAlignment="Center" FontSize="13"/>
        <TextBox x:Name="CfgMax" Width="56" Height="26" Margin="5,0" TextAlignment="Center" VerticalContentAlignment="Center"/>
        <TextBlock Text="条 (0 = 不限)" VerticalAlignment="Center" FontSize="13"/>
      </StackPanel>
      <StackPanel Orientation="Horizontal" Margin="0,8,0,0">
        <TextBlock Text="同一人重复: 每" VerticalAlignment="Center" FontSize="13"/>
        <TextBox x:Name="CfgDupMin" Width="56" Height="26" Margin="5,0" TextAlignment="Center" VerticalContentAlignment="Center"/>
        <TextBlock Text="分钟内, 入场与点赞只欢迎一次 (0 = 不限制)" VerticalAlignment="Center" FontSize="13"/>
      </StackPanel>
    </StackPanel>
    <CheckBox x:Name="CfgWOnly" Grid.Row="10" Content="仅限制入场感谢 (开启后: 模板与点赞/送礼/关注/粉丝团/推荐/会员感谢不受限流; 入场人数爆发时自动改发群发感谢)" FontSize="12.5" Margin="0,10,0,0" VerticalAlignment="Center"/>
    <Grid Grid.Row="11" Margin="18,8,0,0">
      <Grid.ColumnDefinitions>
        <ColumnDefinition Width="Auto"/>
        <ColumnDefinition Width="50"/>
        <ColumnDefinition Width="Auto"/>
        <ColumnDefinition Width="50"/>
        <ColumnDefinition Width="Auto"/>
        <ColumnDefinition Width="*"/>
      </Grid.ColumnDefinitions>
      <TextBlock Grid.Column="0" Text="入场合并: 每" VerticalAlignment="Center" FontSize="13"/>
      <TextBox x:Name="CfgFloodSec" Grid.Column="1" Height="26" Margin="5,0" TextAlignment="Center" VerticalContentAlignment="Center"/>
      <TextBlock Grid.Column="2" Text="秒入场超过" VerticalAlignment="Center" FontSize="13"/>
      <TextBox x:Name="CfgFloodMax" Grid.Column="3" Height="26" Margin="5,0" TextAlignment="Center" VerticalContentAlignment="Center"/>
      <TextBlock Grid.Column="4" Text="人时, 改发:" VerticalAlignment="Center" FontSize="13"/>
      <TextBox x:Name="CfgFloodMsg" Grid.Column="5" Height="26" Margin="5,0,0,0" FontSize="12.5" VerticalContentAlignment="Center"
               ToolTip="入场人数爆发时发送的群发感谢语, 支持 {时间}; 宽度随窗口自适应"/>
    </Grid>
    <StackPanel Grid.Row="12" Margin="0,12,0,0">
      <Border Background="#EEF3FB" BorderBrush="#C9D8F0" BorderThickness="1" CornerRadius="5" Padding="10,8">
        <StackPanel>
          <TextBlock Text="话术里可以写这些关键词 (发送时自动替换成实际内容):" FontSize="12.5" FontWeight="SemiBold" Foreground="#1A73E8"/>
          <TextBlock Margin="0,5,0,0" FontSize="12" Foreground="#3C4043" TextWrapping="Wrap">
· {昵称} 观众昵称   · {礼物} 礼物名   · {数量} 礼物个数   · {主播} 收礼主播
          </TextBlock>
          <TextBlock Margin="0,3,0,0" FontSize="11.5" Foreground="#5F6368" TextWrapping="Wrap">
同义写法: {个数} 等同 {数量}; {主播名}、{收礼主播} 等同 {主播}。播报里没读到数量或收礼人时, 会自动跳过带该关键词的那几条话术; 若全都被跳过(例如只播报"送出了 人气票"), 礼物不会漏谢——程序会自动用内置保底语「感谢{昵称}送的{礼物}~」补上一条, 日志里标注为"保底"。也可以自己留一条只写 {昵称} {礼物} 的话术。
          </TextBlock>
        </StackPanel>
      </Border>
      <TextBlock Margin="0,12,0,0" Text="观众称呼 (每行一条, 格式: 抖音昵称 = 想叫的称呼; 命中后感谢语里的 {昵称} 换成称呼, 语音厅里给熟客用):" FontSize="13" TextWrapping="Wrap"/>
      <TextBox x:Name="CfgAlias" Height="76" Margin="0,4,0,0" AcceptsReturn="True" TextWrapping="Wrap"
               VerticalScrollBarVisibility="Auto" FontSize="12.5"
               ToolTip="例: 一边等风一边想你 = 张老师    |    想取消某条就删掉那一行; 只影响感谢语, 日志里仍显示原昵称"/>
    </StackPanel>
    <Grid Grid.Row="13" Margin="0,14,0,0">
      <Button x:Name="CfgOpenDir" Content="打开配置目录" HorizontalAlignment="Left" Height="32" Padding="12,0" FontSize="13"
              ToolTip="在资源管理器中打开配置文件所在目录"/>
      <StackPanel Orientation="Horizontal" HorizontalAlignment="Right">
        <Button x:Name="CfgReset" Content="恢复默认" Width="92" Height="32" FontSize="14" Foreground="#993C1D"/>
        <Button x:Name="CfgSave" Content="保存" Width="92" Height="32" Margin="10,0,0,0" Background="#1A73E8" Foreground="White" FontSize="14"/>
        <Button x:Name="CfgCancel" Content="取消" Width="92" Height="32" Margin="10,0,0,0" FontSize="14"/>
      </StackPanel>
    </Grid>
    <TextBlock x:Name="CfgPathHint" Grid.Row="14" Margin="0,8,0,0" FontSize="11" Foreground="#80868B" TextWrapping="Wrap"
               Text="配置保存后立即生效(无需重启捕获)。模板中还可以用 {昵称}(最近发言用户) {时间} {房间} 自动替换; 感谢语里可用 {礼物} {数量} {主播}; 空缺内容不填则跳过; 发送时会自动吞掉占位符两侧的空格。"/>
    </Grid>
  </ScrollViewer>
</Window>
'@
  $cr = New-Object System.Xml.XmlNodeReader $cx
  $cw = [Windows.Markup.XamlReader]::Load($cr)
  $f = @{}
  foreach ($n in 'CfgWelcome','CfgLike','CfgGift','CfgFollow','CfgFansClub','CfgShare','CfgMember','CfgTplHost','CfgTplAdd','CfgMax','CfgSec','CfgDupMin','CfgWOnly','CfgFloodSec','CfgFloodMax','CfgFloodMsg','CfgAlias','CfgSave','CfgCancel','CfgReset','CfgOpenDir','CfgPathHint') { $f[$n] = $cw.FindName($n) }
  # 把真实配置文件路径写在提示行末尾, 便于用户直接找到/备份配置
  try { $f.CfgPathHint.Text = "配置文件: $script:configPath" + "`n" + $f.CfgPathHint.Text } catch {}
  # 打开配置目录(只读目录下配置在 %LOCALAPPDATA%, 用户不容易找到, 给个直达入口)
  try {
    $f.CfgOpenDir.Add_Click({
      try {
        if (Test-Path $script:configPath) { Start-Process explorer.exe "/select,`"$script:configPath`"" }
        else { Start-Process explorer.exe "`"$script:dataDir`"" }
      } catch {}
    })
  } catch {}
  $f.CfgWelcome.Text = (@($cfg.welcome) -join "`n")
  $f.CfgLike.Text    = (@($cfg.like) -join "`n")
  $f.CfgGift.Text    = (@($cfg.gift) -join "`n")
  $f.CfgFollow.Text  = (@($cfg.follow) -join "`n")
  # 老配置文件没有 fansclub 字段时, 输入框回填默认的"感谢{昵称}加入粉丝团", 而不是空着
  $fcList = @($cfg.fansclub | Where-Object { "$($_)".Trim() })
  if ($fcList.Count -eq 0) { $fcList = @('感谢{昵称}加入粉丝团') }
  $f.CfgFansClub.Text = ($fcList -join "`n")
  # 老配置文件没有 share 字段时同样回填默认值
  $shList = @($cfg.share | Where-Object { "$($_)".Trim() })
  if ($shList.Count -eq 0) { $shList = @('感谢{昵称}的推荐') }
  $f.CfgShare.Text = ($shList -join "`n")
  # 老配置文件没有 member 字段时同样回填默认值
  $mbList = @($cfg.member | Where-Object { "$($_)".Trim() })
  if ($mbList.Count -eq 0) { $mbList = @('感谢{昵称}开通月度会员') }
  $f.CfgMember.Text = ($mbList -join "`n")
  # 观众称呼回填: 把 nickAlias 摊成"昵称 = 称呼"每行一条, 用户直接改文本即可
  try {
    $al = @()
    $na = $cfg.nickAlias
    if ($na) {
      if ($na -is [System.Collections.IDictionary]) {
        foreach ($k in @($na.Keys)) { if ("$k".Trim()) { $al += ("$k".Trim() + ' = ' + "$($na[$k])".Trim()) } }
      } else {
        foreach ($p in $na.PSObject.Properties) { if ("$($p.Name)".Trim()) { $al += ("$($p.Name)".Trim() + ' = ' + "$($p.Value)".Trim()) } }
      }
    }
    $f.CfgAlias.Text = ($al -join "`n")
  } catch {}
  # 模板行按当前配置动态生成
  $script:cfgTplHost = $f.CfgTplHost
  $script:cfgTplRows.Clear()
  $script:cfgTplHost.Children.Clear()
  foreach ($t in (Get-Tpls)) { Add-CfgTplRow ([string]$t) }
  $f.CfgWOnly.IsChecked = $true
  if ($null -ne $cfg.limitWelcomeOnly) { $f.CfgWOnly.IsChecked = [bool]$cfg.limitWelcomeOnly }
  $fs = 10; $fm = 4
  if ($cfg.floodSeconds) { [void][int]::TryParse("$($cfg.floodSeconds)", [ref]$fs) }
  if ($cfg.floodMax)     { [void][int]::TryParse("$($cfg.floodMax)", [ref]$fm) }
  if ($fs -le 0) { $fs = 10 }
  if ($fm -le 0) { $fm = 4 }
  $f.CfgFloodSec.Text = "$fs"
  $f.CfgFloodMax.Text = "$fm"
  $f.CfgFloodMsg.Text = if ([string]$cfg.floodMsg) { [string]$cfg.floodMsg } else { '感谢各位新来的老师' }
  $f.CfgMax.Text = "$($cfg.limitMax)"
  $f.CfgSec.Text = "$($cfg.limitSeconds)"
  $dm = 5
  $tmpDm = 0
  if ([int]::TryParse("$($cfg.dupMinutes)", [ref]$tmpDm)) { $dm = $tmpDm }
  if ($dm -lt 0) { $dm = 0 }
  $f.CfgDupMin.Text = "$dm"
  $f.CfgSave.Add_Click({
    try {
      $split = { param($tb) @($tb.Text -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ }) }
      $mx = 0; $sc = 0
      [void][int]::TryParse($f.CfgMax.Text.Trim(), [ref]$mx)
      [void][int]::TryParse($f.CfgSec.Text.Trim(), [ref]$sc)
      $fs = 10; $fm = 4
      [void][int]::TryParse($f.CfgFloodSec.Text.Trim(), [ref]$fs)
      [void][int]::TryParse($f.CfgFloodMax.Text.Trim(), [ref]$fm)
      if ($fs -le 0) { $fs = 10 }
      if ($fm -le 0) { $fm = 4 }
      $fmsg = $f.CfgFloodMsg.Text.Trim()
      if (-not $fmsg) { $fmsg = '感谢各位新来的老师' }
      $dm = 5
      $rawDm = $f.CfgDupMin.Text.Trim()
      if ($rawDm) { $tmpDm = 0; if ([int]::TryParse($rawDm, [ref]$tmpDm)) { $dm = $tmpDm } }
      if ($dm -lt 0) { $dm = 0 }
      # 送礼/关注的秒级去重窗口沿用配置文件里的值, 界面不改它
      $eds = 120
      $tmpE = 0
      if ([int]::TryParse("$($sync.ReplyConfig.eventDedupSeconds)", [ref]$tmpE)) { $eds = $tmpE }
      if ($eds -le 0) { $eds = 120 }
      $tplArr = @()
      foreach ($e in $script:cfgTplRows) {
        $v = $e.Box.Text.Trim()
        if ($v) { $tplArr += $v }
      }
      if ($tplArr.Count -lt 2) {
        [System.Windows.MessageBox]::Show('模板至少需要两个, 请补充后再保存', '提示') | Out-Null
        return
      }
      # 观众称呼: 每行"昵称 = 称呼", 也接受全角＝和冒号分隔; 只收两边都非空的行
      $aliasMap = @{}
      foreach ($ln in @($f.CfgAlias.Text -split "`r?`n")) {
        $s = "$ln".Trim()
        if (-not $s) { continue }
        if ($s -match '^(.+?)\s*[=＝:：]\s*(.+)$') {
          $ak = $Matches[1].Trim(); $av = $Matches[2].Trim()
          if ($ak -and $av) { $aliasMap[$ak] = $av }
        }
      }
      $new = @{
        welcome = @(& $split $f.CfgWelcome)
        like    = @(& $split $f.CfgLike)
        gift    = @(& $split $f.CfgGift)
        follow  = @(& $split $f.CfgFollow)
        fansclub = @(& $split $f.CfgFansClub)
        share   = @(& $split $f.CfgShare)
        member  = @(& $split $f.CfgMember)
        tpls    = $tplArr
        tpl1    = $tplArr[0]
        tpl2    = $tplArr[1]
        limitWelcomeOnly = [bool]$f.CfgWOnly.IsChecked
        floodSeconds = $fs
        floodMax = $fm
        floodMsg = $fmsg
        limitMax = $mx
        limitSeconds = $sc
        dupMinutes = $dm
        eventDedupSeconds = $eds
        nickAlias = $aliasMap
        # 直播间历史不归这个窗口管, 原样带回去(含每个直播间存cfg专属配置), 否则一保存配置历史就没了
        roomHistory = @($script:roomHistory | ForEach-Object {
          $o = @{ url = [string]$_.url; note = [string]$_.note; anchor = [string]$_.anchor; last = [string]$_.last; count = [int]$_.count }
          if ($_.cfg) { $o.cfg = $_.cfg }
          $o
        })
      }
      $new | ConvertTo-Json -Depth 5 | Set-Content -Path $script:configPath -Encoding UTF8
      $sync.ReplyConfig = (Get-Content $script:configPath -Raw -Encoding UTF8 | ConvertFrom-Json)
      # 称呼表要同步给采集线程, 否则改了称呼要重启捕获才生效
      $sync.NickAlias = Get-NickAliasTable
      # 配置文件刚被整体重写, 历史列表跟着重新读一次, 保持两边一致
      $script:roomHistory = Get-RoomHistoryList
      # 输入框里是记忆过的直播间, 就把刚保存的这套配置记成它的专属配置
      try { Save-RoomCfgSnapshot "$($ctl.RoomBox.Text)" } catch {}
      Refresh-TplRows
      $tkq = 0
      foreach ($t in $tplArr) { $tkq += (($t -split '\{\}').Count - 1) }
      $wtxt = if ($sync.ReplyConfig.limitWelcomeOnly) { '仅限入场' } else { '全部发言' }
      Add-Log "[$(Format-Ts)] 配置已保存 (欢迎$(@($sync.ReplyConfig.welcome).Count)/点赞$(@($sync.ReplyConfig.like).Count)/送礼$(@($sync.ReplyConfig.gift).Count)/关注$(@($sync.ReplyConfig.follow).Count)/粉丝团$(@($sync.ReplyConfig.fansclub).Count)/推荐$(@($sync.ReplyConfig.share).Count)/会员$(@($sync.ReplyConfig.member).Count)条, 模板$($tplArr.Count)个/空缺共${tkq}个, 称呼$($aliasMap.Count)条, 限流$wtxt $($sync.ReplyConfig.limitMax)条/$($sync.ReplyConfig.limitSeconds)秒, 入场合并$($sync.ReplyConfig.floodMax)人/$($sync.ReplyConfig.floodSeconds)秒, 同一人${dm}分钟内只欢迎一次入场/点赞)"
      $cw.Close()
    } catch {
      [System.Windows.MessageBox]::Show("保存失败: $($_.Exception.Message)", '错误') | Out-Null
    }
  })
  # --- 恢复默认配置 ---
  $f.CfgReset.Add_Click({
    $r = [System.Windows.MessageBox]::Show('确定恢复全部默认配置吗? 当前的话术/模板/限流设置将被覆盖。', '恢复默认', 'YesNo', 'Warning')
    if ($r -ne 'Yes') { return }
    try {
      $def = Get-DefaultConfig
      # 恢复默认只清话术/模板/限流, 直播间历史(含每间cfg专属配置)保留
      $def.roomHistory = @($script:roomHistory | ForEach-Object {
        $o = @{ url = [string]$_.url; note = [string]$_.note; anchor = [string]$_.anchor; last = [string]$_.last; count = [int]$_.count }
        if ($_.cfg) { $o.cfg = $_.cfg }
        $o
      })
      $def | ConvertTo-Json -Depth 5 | Set-Content -Path $script:configPath -Encoding UTF8
      $sync.ReplyConfig = (Get-Content $script:configPath -Raw -Encoding UTF8 | ConvertFrom-Json)
      $sync.NickAlias = Get-NickAliasTable
      $script:roomHistory = Get-RoomHistoryList
      # 恢复默认也记成当前直播间的专属配置, 不然下次切回来又会套回旧话术
      try { Save-RoomCfgSnapshot "$($ctl.RoomBox.Text)" } catch {}
      $f.CfgWelcome.Text = (@($sync.ReplyConfig.welcome) -join "`n")
      $f.CfgLike.Text    = (@($sync.ReplyConfig.like) -join "`n")
      $f.CfgGift.Text    = (@($sync.ReplyConfig.gift) -join "`n")
      $f.CfgFollow.Text  = (@($sync.ReplyConfig.follow) -join "`n")
      $f.CfgFansClub.Text = (@($sync.ReplyConfig.fansclub) -join "`n")
      $f.CfgShare.Text    = (@($sync.ReplyConfig.share) -join "`n")
      $f.CfgMember.Text   = (@($sync.ReplyConfig.member) -join "`n")
      $f.CfgAlias.Text    = ''
      $f.CfgWOnly.IsChecked = [bool]$sync.ReplyConfig.limitWelcomeOnly
      $f.CfgFloodSec.Text = "$($sync.ReplyConfig.floodSeconds)"
      $f.CfgFloodMax.Text = "$($sync.ReplyConfig.floodMax)"
      $f.CfgFloodMsg.Text = [string]$sync.ReplyConfig.floodMsg
      $f.CfgMax.Text = "$($sync.ReplyConfig.limitMax)"
      $f.CfgSec.Text = "$($sync.ReplyConfig.limitSeconds)"
      $f.CfgDupMin.Text = "$($sync.ReplyConfig.dupMinutes)"
      # 模板行恢复为默认的两个
      $script:cfgTplRows.Clear()
      $script:cfgTplHost.Children.Clear()
      foreach ($t in @($sync.ReplyConfig.tpls)) { Add-CfgTplRow ([string]$t) }
      Refresh-TplRows
      Add-Log "[$(Format-Ts)] 已恢复默认配置并写入配置文件 (话术/模板/限流全部重置)"
    } catch {
      [System.Windows.MessageBox]::Show("恢复默认失败: $($_.Exception.Message)", '错误') | Out-Null
    }
  })
  $f.CfgCancel.Add_Click({ $cw.Close() })
  # --- 新增模板行 ---
  $f.CfgTplAdd.Add_Click({
    try {
      Add-CfgTplRow '感谢{}的{}'
    } catch {
      [System.Windows.MessageBox]::Show("新增模板失败: $($_.Exception.Message)", '错误') | Out-Null
    }
  })
  $cw.Owner = $window
  [void]$cw.ShowDialog()
})

# --- 模板(空缺拼接式) ---
# 模板在配置窗口定义, 用 {} 标出空缺处, 段数不限; 主界面按空缺动态生成输入框, 只需填空缺即可发送
# --- 模板1 定时发送 (DispatcherTimer 跑在界面线程上, 到点按当前填写的空缺发送模板1) ---
function Stop-Tpl1Timer {
  if ($script:tpl1Timer) { try { $script:tpl1Timer.Stop() } catch { }; $script:tpl1Timer = $null }
  $script:tpl1TimerOn = $false
}

# 定时浮动幅度(秒): 取间隔的 10%, 最少 60 秒
#   <=10 分钟 -> ±60 秒(10 分钟的 10% 正好 1 分钟, 与下限衔接)
#   30 分钟   -> ±180 秒(±3 分钟)
#   60 分钟   -> ±360 秒(±6 分钟)
function Get-Tpl1JitterSeconds([int]$minutes) {
  if ($minutes -lt 1) { $minutes = 1 }
  $span = [int][math]::Round(($minutes * 60) * 0.1)
  if ($span -lt 60) { $span = 60 }
  return $span
}

# 下一次发送间隔(秒) = 基准分钟数*60 + 随机浮动(±span, 两端都取到)
# 每次发完重新抽一次, 所以不会越漂越远
function Get-Tpl1NextDelay([int]$minutes) {
  if ($minutes -lt 1) { $minutes = 1 }
  $base = $minutes * 60
  $span = Get-Tpl1JitterSeconds $minutes
  $off  = Get-Random -Minimum (-$span) -Maximum ($span + 1)
  $sec  = $base + [int]$off
  if ($sec -lt 5) { $sec = 5 }
  return [int]$sec
}

function Start-Tpl1Timer([int]$minutes) {
  Stop-Tpl1Timer
  if ($minutes -lt 1) { $minutes = 1 }
  $script:tpl1TimerMinutes = $minutes

  $tm = New-Object System.Windows.Threading.DispatcherTimer
  $script:tpl1Timer = $tm
  $script:tpl1TimerOn = $true

  $tm.Add_Tick({
    $t = $script:tpl1Timer
    if (-not $t) { return }
    $t.Stop()
    try {
      if (-not $sync.Running) {
        Add-Log "[$(Format-Ts)] [定时] 捕获未运行, 本次跳过(先点[开始捕获])"
      } else {
        $fields = @()
        if ($script:tplState.Count -gt 0) { $fields = @($script:tplState[0]) }
        Send-TplFilled 0 $fields
      }
    } catch {
      Add-Log ("[{0}] [定时] 本次执行异常: {1}" -f (Format-Ts), $_.Exception.Message)
    }
    # 发完立刻抽下一次的浮动并重设间隔(一次性计时, 不累计误差)
    if ($script:tpl1TimerOn -and $script:tpl1Timer) {
      $delay = Get-Tpl1NextDelay $script:tpl1TimerMinutes
      $script:tpl1NextAt = (Get-Date).AddSeconds($delay)
      $script:tpl1Timer.Interval = [TimeSpan]::FromSeconds($delay)
      $script:tpl1Timer.Start()
      Add-Log ([string]::Format("[{0}] [定时] 下次发送 {1}(间隔 {2} 分 {3} 秒)", (Format-Ts), $script:tpl1NextAt.ToString('HH:mm:ss'), [int][math]::Floor($delay / 60), ($delay % 60)))
    }
  })

  $delay = Get-Tpl1NextDelay $minutes
  $script:tpl1NextAt = (Get-Date).AddSeconds($delay)
  $tm.Interval = [TimeSpan]::FromSeconds($delay)
  $tm.Start()
  $span = Get-Tpl1JitterSeconds $minutes
  Add-Log ([string]::Format("[{0}] [定时] 已开启: 基准每 {1} 分钟, 每次前后浮动 ±{2} 秒(±{3} 分钟), 首次 {4}", (Format-Ts), $minutes, $span, [math]::Round($span / 60.0, 1), $script:tpl1NextAt.ToString('HH:mm:ss')))
}


function New-TplRow([int]$idx) {
  $tpls = Get-Tpls
  if ($idx -ge $tpls.Count) { $idx = $tpls.Count - 1 }
  $tpl = [string]$tpls[$idx]
  if (-not $tpl) { $tpl = '感谢{}的{}' }
  # 用 Grid 布局: 固定文字列按内容自适应(过长省略号截断), 空缺列均分剩余宽度并随窗口缩放
  $grid = New-Object System.Windows.Controls.Grid
  $grid.VerticalAlignment = 'Center'
  $segs = $tpl -split '\{\}'
  $fields = @()
  $col = 0
  $cdl = New-Object System.Windows.Controls.ColumnDefinition
  $cdl.Width = [System.Windows.GridLength]::Auto
  $grid.ColumnDefinitions.Add($cdl)
  $lbl = New-Object System.Windows.Controls.TextBlock
  $lbl.Text = "模板$($idx+1):"
  $lbl.VerticalAlignment = 'Center'
  $lbl.FontSize = 13
  $lbl.Margin = '0,0,6,0'
  [System.Windows.Controls.Grid]::SetColumn($lbl, $col)
  [void]$grid.Children.Add($lbl)
  $col++
  for ($i = 0; $i -lt $segs.Count; $i++) {
    if ($i -gt 0) {
      $cd = New-Object System.Windows.Controls.ColumnDefinition
      $cd.Width = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
      $cd.MinWidth = 60
      $grid.ColumnDefinitions.Add($cd)
      $tb = New-Object System.Windows.Controls.TextBox
      $tb.Height = 26
      $tb.FontSize = 12.5
      $tb.VerticalContentAlignment = 'Center'
      $tb.Margin = '4,0'
      $tb.ToolTip = "空缺$($i): 发送时填入, 宽度自适应"
      [System.Windows.Controls.Grid]::SetColumn($tb, $col)
      [void]$grid.Children.Add($tb)
      $fields += $tb
      $col++
    }
    if ($segs[$i].Trim()) {
      $cd2 = New-Object System.Windows.Controls.ColumnDefinition
      $cd2.Width = [System.Windows.GridLength]::Auto
      $grid.ColumnDefinitions.Add($cd2)
      $tx = New-Object System.Windows.Controls.TextBlock
      $tx.Text = $segs[$i]
      $tx.VerticalAlignment = 'Center'
      $tx.FontSize = 12.5
      $tx.MaxWidth = 240
      $tx.TextTrimming = 'CharacterEllipsis'
      $tx.ToolTip = $segs[$i]
      [System.Windows.Controls.Grid]::SetColumn($tx, $col)
      [void]$grid.Children.Add($tx)
      $col++
    }
  }
  $cdb = New-Object System.Windows.Controls.ColumnDefinition
  $cdb.Width = [System.Windows.GridLength]::Auto
  $grid.ColumnDefinitions.Add($cdb)
  $btn = New-Object System.Windows.Controls.Button
  $btn.Content = "发送$($idx+1)"
  $btn.Width = 64; $btn.Height = 26; $btn.Margin = '6,0,0,0'; $btn.FontSize = 12
  $btn.ToolTip = "按模板$($idx+1) 拼接空缺后发送"
  $btn.Tag = @{ Idx = $idx; Fields = $fields }
  $btn.Add_Click({
    $d = $this.Tag
    Send-TplFilled $d.Idx $d.Fields
  })
  [System.Windows.Controls.Grid]::SetColumn($btn, $col)
  [void]$grid.Children.Add($btn)

  # 只有模板1 带"定时发送": [定时] 勾选框 + 分钟数 + "分"
  if ($idx -eq 0) {
    $col++
    $cdc = New-Object System.Windows.Controls.ColumnDefinition
    $cdc.Width = [System.Windows.GridLength]::Auto
    $grid.ColumnDefinitions.Add($cdc)
    $chk = New-Object System.Windows.Controls.CheckBox
    $chk.Content = '定时'
    $chk.FontSize = 12
    $chk.VerticalAlignment = 'Center'
    $chk.Margin = '10,0,2,0'
    $chk.ToolTip = '勾选后每隔指定分钟数自动发送一次模板1, 每次时间前后随机浮动(需先开始捕获); 默认关闭'
    $chk.IsChecked = [bool]$script:tpl1TimerOn
    [System.Windows.Controls.Grid]::SetColumn($chk, $col)
    [void]$grid.Children.Add($chk)

    $col++
    $cdm = New-Object System.Windows.Controls.ColumnDefinition
    $cdm.Width = [System.Windows.GridLength]::Auto
    $grid.ColumnDefinitions.Add($cdm)
    $minBox = New-Object System.Windows.Controls.TextBox
    $minBox.Width = 42; $minBox.Height = 24; $minBox.FontSize = 12
    $minBox.TextAlignment = 'Center'
    $minBox.VerticalContentAlignment = 'Center'
    $minBox.Text = [string]$script:tpl1TimerMinutes
    $minBox.ToolTip = '每隔多少分钟发送一次(1~1440)'
    [System.Windows.Controls.Grid]::SetColumn($minBox, $col)
    [void]$grid.Children.Add($minBox)

    $col++
    $cdl2 = New-Object System.Windows.Controls.ColumnDefinition
    $cdl2.Width = [System.Windows.GridLength]::Auto
    $grid.ColumnDefinitions.Add($cdl2)
    $lblMin = New-Object System.Windows.Controls.TextBlock
    $lblMin.Text = '分'
    $lblMin.FontSize = 12
    $lblMin.VerticalAlignment = 'Center'
    $lblMin.Margin = '2,0,0,0'
    [System.Windows.Controls.Grid]::SetColumn($lblMin, $col)
    [void]$grid.Children.Add($lblMin)

    $chk.Tag = @{ Min = $minBox }
    $chk.Add_Click({
      $d = $this.Tag
      if ($this.IsChecked -ne $true) {
        Stop-Tpl1Timer
        Add-Log "[$(Format-Ts)] [定时] 已关闭模板1定时发送"
        return
      }
      $mv = 0
      $txt = "$($d.Min.Text)".Trim()
      if (-not [int]::TryParse($txt, [ref]$mv) -or $mv -lt 1 -or $mv -gt 1440) {
        $this.IsChecked = $false
        [void][System.Windows.MessageBox]::Show('定时分钟数请填 1~1440 之间的整数。', '定时发送', 'OK', 'Warning')
        return
      }
      $spanSec = Get-Tpl1JitterSeconds ([int]$mv)
      $spanMin = [math]::Round($spanSec / 60.0, 1)
      $ans = [System.Windows.MessageBox]::Show("确认每 $mv 分钟自动发送一次模板1？`n`n· 每次实际间隔随机浮动 ±$spanMin 分钟(±$spanSec 秒)`n· 需要先点[开始捕获]才会真正发送`n· 随时取消勾选即可停止", '定时发送确认', 'YesNo', 'Question')
      if ($ans -ne [System.Windows.MessageBoxResult]::Yes) { $this.IsChecked = $false; return }
      $script:tpl1TimerMinutes = [int]$mv
      Start-Tpl1Timer ([int]$mv)
    })
  }
  return @{ Panel = $grid; Fields = $fields }
}

function Refresh-TplRows {
  # 重建全部模板行(数量随配置), 并尽量保留已填写的空缺内容
  # 注意: 必须先取出每个输入框的"文字内容", 不能保留控件对象引用(否则重建后会把控件转成字符串显示出来)
  $oldTexts = @()
  foreach ($row in @($script:tplState)) {
    $rt = @()
    foreach ($bx in @($row)) { $rt += [string]$bx.Text }
    $oldTexts += ,$rt
  }
  $tpls = Get-Tpls
  $ctl.TplHost.Children.Clear()
  $script:tplState = @()
  for ($i = 0; $i -lt $tpls.Count; $i++) {
    $r = New-TplRow $i
    $r.Panel.Margin = '0,0,0,5'
    [void]$ctl.TplHost.Children.Add($r.Panel)
    $script:tplState += ,@($r.Fields)
  }
  # 按行按格恢复旧填写内容(纯文字)
  for ($r = 0; $r -lt [Math]::Min($oldTexts.Count, $script:tplState.Count); $r++) {
    $of = @($oldTexts[$r]); $nf = @($script:tplState[$r])
    for ($j = 0; $j -lt [Math]::Min($of.Count, $nf.Count); $j++) {
      $v = [string]$of[$j]
      # 过滤掉之前误写入的控件字符串垃圾
      if ($v -like 'System.Windows.Controls.TextBox*') { $v = '' }
      $nf[$j].Text = $v
    }
  }
}

function Send-TplFilled([int]$idx, $fields) {
  if (-not $sync.Running) { Add-Log "[$(Format-Ts)] [模板] 请先开始捕获, 再发送模板"; return }
  $tpls = Get-Tpls
  if ($idx -ge $tpls.Count) { $idx = $tpls.Count - 1 }
  $tpl = [string]$tpls[$idx]
  if (-not $tpl) { $tpl = '感谢{}的{}' }
  $segs = $tpl -split '\{\}'
  $sb = New-Object System.Text.StringBuilder
  for ($i = 0; $i -lt $segs.Count; $i++) {
    [void]$sb.Append($segs[$i])
    if ($i -lt $segs.Count - 1) {
      $v = ''
      if ($i -lt $fields.Count) { $v = $fields[$i].Text.Trim() }
      [void]$sb.Append($v)
    }
  }
  $msg = $sb.ToString().Trim()
  if (-not $msg) { Add-Log "[$(Format-Ts)] [模板] 拼接结果为空"; return }
  # 仍支持特殊占位符: {昵称}=最近发言用户(替换时吞掉两侧空格) {时间}=当前时间 {房间}=直播间
  $nick = if ($sync.LastNick) { $sync.LastNick } else { '朋友' }
  $nick = $nick -replace '\s', ''
  $msg = $msg -replace '\s*\{昵称\}\s*', $nick -replace '\{时间\}', (Get-Date -Format 'HH:mm') -replace '\{房间\}', ("$($ctl.RoomBox.Text)").Trim()
  $sync.SendQueue.Enqueue($msg)
  Add-Log "[$(Format-Ts)] [模板] 已请求发送: $msg"
}

# --- 配置窗口里的模板行管理 (可新增/删除, 模板1、2为默认不可删除) ---
$script:cfgTplRows = New-Object System.Collections.Generic.List[object]
$script:cfgTplHost = $null

function Add-CfgTplRow([string]$text) {
  if (-not $script:cfgTplHost) { return }
  $grid = New-Object System.Windows.Controls.Grid
  $grid.Margin = '0,3,0,0'
  $c0 = New-Object System.Windows.Controls.ColumnDefinition; $c0.Width = [System.Windows.GridLength]::Auto
  $c1 = New-Object System.Windows.Controls.ColumnDefinition; $c1.Width = New-Object System.Windows.GridLength(1, [System.Windows.GridUnitType]::Star)
  $c2 = New-Object System.Windows.Controls.ColumnDefinition; $c2.Width = [System.Windows.GridLength]::Auto
  [void]$grid.ColumnDefinitions.Add($c0)
  [void]$grid.ColumnDefinitions.Add($c1)
  [void]$grid.ColumnDefinitions.Add($c2)
  $lbl = New-Object System.Windows.Controls.TextBlock
  $lbl.Text = "模板$($script:cfgTplRows.Count + 1):"
  $lbl.VerticalAlignment = 'Center'; $lbl.FontSize = 12.5; $lbl.Margin = '0,0,6,0'
  [System.Windows.Controls.Grid]::SetColumn($lbl, 0)
  [void]$grid.Children.Add($lbl)
  $tb = New-Object System.Windows.Controls.TextBox
  $tb.Height = 26; $tb.FontSize = 12.5; $tb.VerticalContentAlignment = 'Center'
  $tb.Text = $text
  $tb.ToolTip = '固定文字直接写, 空缺处用 {} 标出; 发送时会自动吞掉 {} 两侧空格'
  [System.Windows.Controls.Grid]::SetColumn($tb, 1)
  [void]$grid.Children.Add($tb)
  $del = New-Object System.Windows.Controls.Button
  $del.Content = '删除'
  $del.Width = 44; $del.Height = 26; $del.Margin = '6,0,0,0'; $del.FontSize = 12
  $entry = @{ Row = $grid; Label = $lbl; Box = $tb; Del = $del }
  $del.Tag = $entry
  $del.Add_Click({
    if ($script:cfgTplRows.Count -le 2) { [System.Windows.MessageBox]::Show('至少保留两个模板', '提示') | Out-Null; return }
    $e = $this.Tag
    $idx = $script:cfgTplRows.IndexOf($e)
    if ($idx -lt 0) { return }
    if ($idx -lt 2) { [System.Windows.MessageBox]::Show('模板1、2为默认模板, 不可删除', '提示') | Out-Null; return }
    [void]$script:cfgTplHost.Children.Remove($e.Row)
    $script:cfgTplRows.RemoveAt($idx)
    for ($i = 0; $i -lt $script:cfgTplRows.Count; $i++) {
      $script:cfgTplRows[$i].Label.Text = "模板$($i+1):"
      $script:cfgTplRows[$i].Del.IsEnabled = ($i -ge 2)
    }
  })
  [System.Windows.Controls.Grid]::SetColumn($del, 2)
  [void]$grid.Children.Add($del)
  [void]$script:cfgTplHost.Children.Add($grid)
  $script:cfgTplRows.Add($entry)
  for ($i = 0; $i -lt $script:cfgTplRows.Count; $i++) {
    $script:cfgTplRows[$i].Del.IsEnabled = ($i -ge 2)
  }
}

# ============ 直播间历史窗口 ============
function Show-RoomHistoryWindow {
  $h = New-Object System.Windows.Window
  $h.Title = '直播间历史'
  $h.Width = 760
  $h.Height = 480
  $h.MinWidth = 560
  $h.MinHeight = 320
  $h.WindowStartupLocation = 'CenterOwner'
  $h.Owner = $window
  $h.Background = '#F5F6F8'
  $h.FontFamily = 'Microsoft YaHei UI'

  $dock = New-Object System.Windows.Controls.DockPanel
  $h.Content = $dock

  $hint = New-Object System.Windows.Controls.TextBlock
  $hint.Text = '开始捕获过的直播间会自动记在这里; 备注默认是自动读到的主播昵称, 可直接改成自己的说法, 离开输入框即保存。点「填入」把链接放回主界面。'
  $hint.FontSize = 12
  $hint.Foreground = '#5F6368'
  $hint.Margin = '14,12,14,0'
  $hint.TextWrapping = 'Wrap'
  [System.Windows.Controls.DockPanel]::SetDock($hint, 'Top')
  [void]$dock.Children.Add($hint)

  $bar = New-Object System.Windows.Controls.StackPanel
  $bar.Orientation = 'Horizontal'
  $bar.HorizontalAlignment = 'Right'
  $bar.Margin = '14,8,14,12'
  [System.Windows.Controls.DockPanel]::SetDock($bar, 'Bottom')
  [void]$dock.Children.Add($bar)

  $sv = New-Object System.Windows.Controls.ScrollViewer
  $sv.VerticalScrollBarVisibility = 'Auto'
  $sv.Margin = '14,8,14,0'
  $list = New-Object System.Windows.Controls.StackPanel
  $sv.Content = $list
  [void]$dock.Children.Add($sv)

  $render = {
    $list.Children.Clear()
    if ($script:roomHistory.Count -eq 0) {
      $t = New-Object System.Windows.Controls.TextBlock
      $t.Text = '还没有记录。填好直播间链接点一次「开始捕获」, 这里就会出现。'
      $t.FontSize = 12.5
      $t.Foreground = '#80868B'
      $t.Margin = '2,6,0,0'
      [void]$list.Children.Add($t)
      return
    }
    foreach ($e in @($script:roomHistory)) {
      $card = New-Object System.Windows.Controls.Border
      $card.Background = '#FFFFFF'
      $card.BorderBrush = '#DADCE0'
      $card.BorderThickness = '1'
      $card.CornerRadius = '6'
      $card.Padding = '10,7'
      $card.Margin = '0,0,0,6'

      $dp = New-Object System.Windows.Controls.DockPanel

      $del = New-Object System.Windows.Controls.Button
      $del.Content = '删'
      $del.Width = 40
      $del.Height = 26
      $del.Margin = '6,0,0,0'
      $del.ToolTip = '从历史里删掉这一条'
      $del.Tag = $e
      [System.Windows.Controls.DockPanel]::SetDock($del, 'Right')
      [void]$dp.Children.Add($del)

      $use = New-Object System.Windows.Controls.Button
      $use.Content = '填入'
      $use.Width = 60
      $use.Height = 26
      $use.Margin = '8,0,0,0'
      $use.ToolTip = '把这个链接填回主界面'
      $use.Tag = $e
      [System.Windows.Controls.DockPanel]::SetDock($use, 'Right')
      [void]$dp.Children.Add($use)

      $note = New-Object System.Windows.Controls.TextBox
      $note.Width = 200
      $note.Height = 26
      $note.FontSize = 12.5
      $note.VerticalContentAlignment = 'Center'
      # 备注空着时显示自动读到的主播昵称(默认备注), 用户改过就显示自己的写法
      $noteShow = if ("$($e.note)".Trim()) { [string]$e.note } else { "$($e.anchor)".Trim() }
      $note.Text = $noteShow
      $note.Tag = $e
      if (-not "$($e.note)".Trim() -and "$($e.anchor)".Trim()) {
        $note.ToolTip = '自动读到的主播昵称, 点这里可直接改成自己的备注'
      } elseif ($e.note) {
        $note.ToolTip = '备注 (改完离开输入框即保存)'
      } else {
        $note.ToolTip = '点这里写备注, 例如「某主播的厅 - 周四晚场」'
      }
      [System.Windows.Controls.DockPanel]::SetDock($note, 'Left')
      [void]$dp.Children.Add($note)

      $url = New-Object System.Windows.Controls.TextBlock
      $url.Text = [string]$e.url
      $url.FontSize = 12.5
      $url.Foreground = '#3C4043'
      $url.VerticalAlignment = 'Center'
      $url.Margin = '12,0,0,0'
      $url.TextTrimming = 'CharacterEllipsis'
      $url.ToolTip = "最近使用 $($e.last) , 共 $($e.count) 次"
      [void]$dp.Children.Add($url)

      $card.Child = $dp
      [void]$list.Children.Add($card)

      $use.Add_Click({
        param($s, $ea)
        $ctl.RoomBox.Text = [string]$s.Tag.url
        $h.Close()
      })
      $del.Add_Click({
        param($s, $ea)
        [void]$script:roomHistory.Remove($s.Tag)
        Save-RoomHistory
        & $render
      })
      $note.Add_GotFocus({ param($s, $ea) $script:histEditing = $true })
      $note.Add_LostFocus({
        param($s, $ea)
        $script:histEditing = $false
        $en = $s.Tag
        $v = "$($s.Text)".Trim()
        if ([string]$en.note -ne $v) { $en.note = $v; Save-RoomHistory }
      })
    }
  }

  # 存一份闭包给主界面定时器用: 捕获到主播昵称后自动刷新列表(不用重开窗口)
  $script:histRender = $render.GetNewClosure()

  $btnAdd = New-Object System.Windows.Controls.Button
  $btnAdd.Content = '把当前输入框的链接加进来'
  $btnAdd.Height = 28
  $btnAdd.Padding = '10,0'
  $btnAdd.Margin = '0,0,8,0'
  $btnAdd.ToolTip = '不用先开始捕获, 也能先把链接存下来写备注'
  [void]$bar.Children.Add($btnAdd)

  $btnClear = New-Object System.Windows.Controls.Button
  $btnClear.Content = '清空历史'
  $btnClear.Height = 28
  $btnClear.Padding = '10,0'
  $btnClear.Margin = '0,0,8,0'
  [void]$bar.Children.Add($btnClear)

  $btnClose = New-Object System.Windows.Controls.Button
  $btnClose.Content = '关闭'
  $btnClose.Height = 28
  $btnClose.Padding = '14,0'
  [void]$bar.Children.Add($btnClose)

  $btnAdd.Add_Click({
    $roomTxt = "$($ctl.RoomBox.Text)".Trim()
    if (-not $roomTxt) {
      [System.Windows.MessageBox]::Show('上面还没填直播间链接或房间号', '提示') | Out-Null
      return
    }
    [void](Add-RoomHistory $roomTxt)
    & $render
  })
  $btnClear.Add_Click({
    if ($script:roomHistory.Count -eq 0) { return }
    $r = [System.Windows.MessageBox]::Show('清空全部直播间历史(含备注)?', '清空历史', 'YesNo', 'Warning')
    if ($r -ne 'Yes') { return }
    $script:roomHistory.Clear()
    Save-RoomHistory
    & $render
  })
  $btnClose.Add_Click({ $h.Close() })
  # 窗口关掉后不能再让定时器去调它的重画函数(控件已销毁)
  $h.Add_Closed({ $script:histRender = $null; $script:histEditing = $false })

  & $render
  [void]$h.ShowDialog()
}

# --- 开始 ---
function script:Start-Capture {
  if ($sync.Running) { return }
  $room = ("$($ctl.RoomBox.Text)").Trim()
  if (-not $room) { $ctl.StatusText.Text = '请先填写直播间链接或房间号'; return }
  # 记进历史(同一条只更新时间与次数, 备注保留), 下次可从「历史」里直接点回来
  [void](Add-RoomHistory $room)
  # 把当前的整套感谢语配置记成这个直播间的专属配置(下次切回来自动套用)
  try { Save-RoomCfgSnapshot $room | Out-Null } catch {}
  # 上一场的主播昵称不能带过来, 否则会把新直播间备注写成旧主播
  $sync.AnchorName = ''; $sync.AnchorRoom = ''; $script:lastAnchorTag = ''

  $out = $ctl.OutBox.Text.Trim()
  if (-not $out) { $out = Join-Path $script:dataDir "douyin_chat_$(Get-Date -Format yyyyMMdd_HHmmss).txt"; $ctl.OutBox.Text = $out }
  # 后台runspace的磁盘目录与界面不同, 输出路径必须转绝对路径
  if (-not [System.IO.Path]::IsPathRooted($out)) {
    $out = [System.IO.Path]::GetFullPath((Join-Path (Get-Location).Path $out))
    $ctl.OutBox.Text = $out
  }
  $mins = 0
  [void][int]::TryParse($ctl.MinBox.Text.Trim(), [ref]$mins)

  $sync.Stop = $false; $sync.Total = 0; $sync.SentTotal = 0
  $sync.Out = $out
  $sync.Queue.Clear() | Out-Null
  $sync.SendQueue.Clear() | Out-Null
  $sync.EventSeen = @{}    # 每次启动重新计时(重复欢迎窗口从本次启动算起)
  $script:logLines.Clear()
  $script:logInited = $false
  $ctl.LogBox.Text = ''
  Scroll-LogToEnd
  Add-Log "[$((Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))] 目标: $room"
  Add-Log "[$((Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))] 输出: $out"
  $flags = @()
  if ($sync.AutoWelcome) { $flags += '欢迎' }
  if ($sync.AutoLike) { $flags += '点赞' }
  if ($sync.AutoGift) { $flags += '送礼' }
  if ($sync.AutoFollow) { $flags += '关注/粉丝团/推荐/会员' }
  if ($flags.Count -gt 0) { Add-Log "[$((Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))] 自动感谢已开启: $($flags -join '/')" }

  $runspace = [runspacefactory]::CreateRunspace()
  $runspace.ApartmentState = 'STA'
  $runspace.Open()
  $ps = [powershell]::Create()
  $ps.Runspace = $runspace
  [void]$ps.AddScript($captureScript).AddArgument($sync).AddArgument($room).AddArgument($out).AddArgument($mins)
  $script:psHandle = $ps
  $script:runspace = $runspace
  [void]$ps.BeginInvoke()

  $ctl.StartBtn.IsEnabled = $false
  $ctl.StopBtn.IsEnabled = $true
  $ctl.Dot.Fill = 'Green'
}

$ctl.StartBtn.Add_Click({ Start-Capture })
$ctl.HistoryBtn.Add_Click({ Show-RoomHistoryWindow })

# --- 输入框内嵌的历史下拉: 展开时按最新记录重建列表, 选中就把链接填回输入框 ---
# 每项显示"链接 + 浅色备注"; 备注默认为主播昵称, 也可以是自己写的说法。
function Reset-RoomDropDown {
  $items = @()
  foreach ($e in (Get-RoomHistoryList)) {
    $items += [pscustomobject]@{
      Url  = [string]$e.url
      Note = ("$($e.note)").Trim()
    }
  }
  $ctl.RoomBox.ItemsSource = $items
}
$ctl.RoomBox.Add_DropDownOpened({
  # 重建 ItemsSource 会把编辑框里的文字清掉, 先存后补
  $keep = "$($ctl.RoomBox.Text)"
  try { Reset-RoomDropDown } catch {}
  if ($keep) { $ctl.RoomBox.Text = $keep }
})
# 切到记忆过的直播间时自动套用它上次的专属配置并弹 toast; 已经套用过的不再重复触发
function Try-ApplyRoomCfgOnSwitch([string]$roomTxt, [bool]$force) {
  $nu = Get-NormRoom $roomTxt
  if (-not $nu) { return }
  if (-not $force -and $nu -eq (Get-NormRoom "$script:lastRoomCfgLoaded")) { return }
  $nm = Apply-RoomStoredCfg $roomTxt
  if ($nm) {
    $script:lastRoomCfgLoaded = $nu
    Show-AppToast '已套用该直播间的感谢语配置' "当前话术已换成「$nm」上次使用的配置"
    Add-Log "[$(Format-Ts)] [配置] 已自动套用「$nm」的专属感谢语配置"
  }
}
$ctl.RoomBox.Add_DropDownClosed({
  $sel = $ctl.RoomBox.SelectedItem
  if ($sel -and $sel.Url) {
    $u = [string]$sel.Url
    # 先清选中项再写文字, 免得 ComboBox 用选中项回填时把我们写的内容盖掉
    $ctl.RoomBox.SelectedItem = $null
    # 标记成"正在切到这个房间", 让紧接着的 TextChanged 不重复套用
    $script:lastRoomCfgLoaded = (Get-NormRoom $u)
    $ctl.RoomBox.Text = $u
    # 从下拉选了记忆过的直播间: 套用它的专属配置并弹通知
    try { Try-ApplyRoomCfgOnSwitch $u $true } catch {}
  }
})
# 手动输入/粘贴记忆过的链接时, 同样自动套用该直播间的专属配置。
# 注意: RoomBox 是 ComboBox, 没有 TextChanged 事件; 挂在内层可编辑 TextBox 上, 输入/粘贴都会触发。
$script:roomEditBox = $null
try {
  $null = $ctl.RoomBox.ApplyTemplate()
  $script:roomEditBox = $ctl.RoomBox.Template.FindName('PART_EditableTextBox', $ctl.RoomBox)
} catch {}
if ($script:roomEditBox) {
  $script:roomEditBox.Add_TextChanged({ try { Try-ApplyRoomCfgOnSwitch "$($ctl.RoomBox.Text)" $false } catch {} })
} else {
  # 兜底: 直接监听 ComboBox.Text 依赖属性变化
  try {
    $dpd = [System.ComponentModel.DependencyPropertyDescriptor]::FromProperty([System.Windows.Controls.ComboBox]::TextProperty, [System.Windows.Controls.ComboBox])
    $dpd.AddValueChanged($ctl.RoomBox, { try { Try-ApplyRoomCfgOnSwitch "$($ctl.RoomBox.Text)" $false } catch {} })
  } catch {}
}
# 启动时先按现有历史铺一遍, 首屏点开就能看到
try { Reset-RoomDropDown } catch {}

# --- 停止 ---
$ctl.StopBtn.Add_Click({
  $sync.Stop = $true
  $ctl.StopBtn.IsEnabled = $false
})

# --- 定时器: 刷新日志/状态 ---
$timer = New-Object System.Windows.Threading.DispatcherTimer
$timer.Interval = [TimeSpan]::FromMilliseconds(250)
$timer.Add_Tick({
  $drained = $false
  while ($sync.Queue.Count -gt 0) {
    $line = $sync.Queue.Dequeue()
    Add-Log $line -NoScroll
    $drained = $true
  }
  # 一批日志写完后统一滚到底部(只滚一次), 保证最新一条始终在窗口里可见
  if ($drained) { Scroll-LogToEnd }
  # 采集侧读到主播昵称 -> 记进历史, 备注空着的自动填成主播昵称
  if ($sync.AnchorName -and $sync.AnchorRoom) {
    $tag = "$($sync.AnchorRoom)|$($sync.AnchorName)"
    if ($tag -ne $script:lastAnchorTag) {
      $script:lastAnchorTag = $tag
      if (Set-RoomHistoryAnchor $sync.AnchorRoom $sync.AnchorName) {
        # 历史窗口开着就顺手刷新; 正在改备注时不打断输入, 等改完下次再刷
        if ($script:histRender -and -not $script:histEditing) {
          try { & $script:histRender } catch {}
        }
      }
    }
  }
  $ctl.CountText.Text = "已捕获: $($sync.Total) 条 | 已发送: $($sync.SentTotal)"
  # 每 1 秒把真实捕获状态写到文件, 供外部读取(ps2exe -noConsole 下无任何输出)
  $nowTick = Get-Date
  if (-not $script:lastStatusTick -or ($nowTick - $script:lastStatusTick).TotalSeconds -ge 1) {
    $script:lastStatusTick = $nowTick
    try {
      $rf = if ($sync.Running) { '1' } else { '0' }
      $st = "$($sync.Total)|$($sync.SentTotal)|$rf|$($sync.Status)|$($nowTick.ToString('HH:mm:ss'))|DBG title=[$($sync.DbgTitle)] room=$($sync.DbgIsRoom) total=$($sync.DbgTotal) sec=$($sync.DbgSec)"
      [System.IO.File]::WriteAllText($script:statusPath, $st, [System.Text.Encoding]::GetEncoding(936))
    } catch {}
  }
  if ($sync.Status) { $ctl.StatusText.Text = $sync.Status }
  if (-not $sync.Running -and $ctl.StartBtn.IsEnabled -eq $false -and $sync.Status -match '已停止|结束|不存在|失败|出错|未找到') {
    $ctl.StartBtn.IsEnabled = $true
    $ctl.Dot.Fill = '#9AA0A6'
  }
})
$timer.Start()

# 窗口大小变化后, 日志框高度也变了, 重新贴到底部
$window.Add_SizeChanged({ Scroll-LogToEnd })

# --- 关窗时: 自动保存本次配置, 再停止捕获 ---
$window.Add_Closing({
  try {
    $tplVals = @()
    foreach ($row in $script:tplState) { foreach ($bx in @($row)) { $tplVals += $bx.Text } }
    $state = @{
      room       = $ctl.RoomBox.Text
      out        = $ctl.OutBox.Text
      mins       = $ctl.MinBox.Text
      chkWelcome = [bool]$ctl.ChkWelcome.IsChecked
      chkLike    = [bool]$ctl.ChkLike.IsChecked
      chkGift    = [bool]$ctl.ChkGift.IsChecked
      chkFollow  = [bool]$ctl.ChkFollow.IsChecked
      tplValues  = $tplVals
      tplTimerMins = $script:tpl1TimerMinutes
    }
    $state | ConvertTo-Json -Depth 4 | Set-Content -Path $script:statePath -Encoding UTF8
  } catch {}
  Stop-Tpl1Timer
  $sync.Stop = $true
  Start-Sleep -Milliseconds 300
  try {
    if ($script:psHandle) { $script:psHandle.Stop() }
    if ($script:runspace) { $script:runspace.Close() }
  } catch {}
})

# 启动时: 按配置生成模板空缺输入框, 并恢复上次退出时保存的界面配置
$st = $null
if (Test-Path $script:statePath) { try { $st = Get-Content $script:statePath -Raw -Encoding UTF8 | ConvertFrom-Json } catch {} }
# 定时分钟数要在建模板行之前恢复(勾选框固定从"关闭"开始, 默认关闭)
if ($st -and "$($st.tplTimerMins)" -ne '') {
  $mv0 = 0
  if ([int]::TryParse("$($st.tplTimerMins)", [ref]$mv0) -and $mv0 -ge 1 -and $mv0 -le 1440) { $script:tpl1TimerMinutes = $mv0 }
}
Refresh-TplRows
if ($st) {
  if ($st.room) { $ctl.RoomBox.Text = [string]$st.room }
  if ($st.out)  {
    $ov = [string]$st.out
    # 旧状态里保存的输出路径可能落在只读的安装目录(MSIX 包体在 WindowsApps 下):
    # 这种路径必然写不进去, 启动时重定向到可写的数据目录, 保留原文件名
    if (-not $script:portable -and $ov) {
      try {
        $ovFull = [System.IO.Path]::GetFullPath($ov)
        $appFull = [System.IO.Path]::GetFullPath($script:appDir).TrimEnd('\') + '\'
        if ($ovFull.StartsWith($appFull, [StringComparison]::OrdinalIgnoreCase)) {
          $ov = Join-Path $script:dataDir ([System.IO.Path]::GetFileName($ov))
        }
      } catch {}
    }
    $ctl.OutBox.Text = $ov
  }
  if ("$($st.mins)" -ne '') { $ctl.MinBox.Text = "$($st.mins)" }
  $ctl.ChkWelcome.IsChecked = [bool]$st.chkWelcome; $sync.AutoWelcome = [bool]$st.chkWelcome
  $ctl.ChkLike.IsChecked    = [bool]$st.chkLike;    $sync.AutoLike    = [bool]$st.chkLike
  $ctl.ChkGift.IsChecked    = [bool]$st.chkGift;    $sync.AutoGift    = [bool]$st.chkGift
  $ctl.ChkFollow.IsChecked  = [bool]$st.chkFollow;  $sync.AutoFollow  = [bool]$st.chkFollow
  # 模板空缺填写值按"行顺序+格顺序"依次恢复
  $tv = @($st.tplValues); $cur = 0
  foreach ($row in $script:tplState) {
    foreach ($bx in @($row)) {
      if ($cur -lt $tv.Count) { $bx.Text = [string]$tv[$cur]; $cur++ }
    }
  }
  Add-Log "[$((Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))] 已恢复上次退出时的配置。"
}

Add-Log "[$((Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))] 就绪。粘贴直播间链接后点击[开始捕获]; 自动感谢请先勾选开关并配置感谢语。"

# 命令行预填 + 自动开始
if ($AutoWelcome -or $AutoLike -or $AutoGift -or $AutoFollow) {
  $ctl.ChkWelcome.IsChecked = [bool]$AutoWelcome
  $ctl.ChkLike.IsChecked    = [bool]$AutoLike
  $ctl.ChkGift.IsChecked    = [bool]$AutoGift
  $ctl.ChkFollow.IsChecked  = [bool]$AutoFollow
  $sync.AutoWelcome = [bool]$AutoWelcome
  $sync.AutoLike    = [bool]$AutoLike
  $sync.AutoGift    = [bool]$AutoGift
  $sync.AutoFollow  = [bool]$AutoFollow
}
if ($Room) {
  $ctl.RoomBox.Text = $Room
  if ($Out) { $ctl.OutBox.Text = $Out }
  $ctl.MinBox.Text = "$Mins"
  Add-Log "[$((Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))] 检测到启动参数, 自动开始捕获..."
  Start-Capture
}

[void]$window.ShowDialog()
