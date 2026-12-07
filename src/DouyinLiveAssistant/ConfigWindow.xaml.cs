using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using DouyinLiveAssistant.Models;
using DouyinLiveAssistant.Services;

namespace DouyinLiveAssistant;

public sealed partial class ConfigWindow : Window
{
    private readonly ConfigService _cfgSvc;
    private AppConfig _working;
    private readonly List<TextBox> _tplBoxes = new();

    public event Action<AppConfig>? ConfigSaved;

    public ConfigWindow(AppConfig cfg, ConfigService cfgSvc)
    {
        InitializeComponent();
        _cfgSvc = cfgSvc;
        _working = cfg;

        FillUI();
        CfgPathHint.Text = "配置文件: " + _cfgSvc.ConfigPath;

        CfgSave.Click += (_, _) => Save();
        CfgCancel.Click += (_, _) => Close();
        CfgReset.Click += (_, _) => Reset();
        CfgTplAdd.Click += (_, _) => { _working.Tpls.Add("感谢{}的{}"); RebuildTplRows(); };
        CfgOpenDir.Click += (_, _) => OpenDir();
    }

    private static string Join(List<string>? list) => list is null ? "" : string.Join("\n", list.Where(s => !string.IsNullOrWhiteSpace(s)));
    private static List<string> Split(string? text) => (text ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                                                            .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();

    private void FillUI()
    {
        CfgWelcome.Text = Join(_working.Welcome);
        CfgLike.Text = Join(_working.Like);
        CfgGift.Text = Join(_working.Gift);
        CfgFollow.Text = Join(_working.Follow);
        CfgFansClub.Text = Join(_working.FansClub.Count > 0 ? _working.FansClub : new() { "感谢{昵称}加入粉丝团" });
        CfgShare.Text = Join(_working.Share.Count > 0 ? _working.Share : new() { "感谢{昵称}的推荐" });
        CfgMember.Text = Join(_working.Member.Count > 0 ? _working.Member : new() { "感谢{昵称}开通月度会员" });
        CfgSec.Text = _working.LimitSeconds.ToString();
        CfgMax.Text = _working.LimitMax.ToString();
        CfgDupMin.Text = _working.DupMinutes.ToString();
        CfgWOnly.IsOn = _working.LimitWelcomeOnly;
        CfgFloodSec.Text = (_working.FloodSeconds <= 0 ? 10 : _working.FloodSeconds).ToString();
        CfgFloodMax.Text = (_working.FloodMax <= 0 ? 4 : _working.FloodMax).ToString();
        CfgFloodMsg.Text = string.IsNullOrWhiteSpace(_working.FloodMsg) ? "感谢各位新来的老师" : _working.FloodMsg;
        CfgAlias.Text = string.Join("\n", _working.NickAlias.Select(kv => $"{kv.Key} = {kv.Value}"));
        RebuildTplRows();
    }

    private void RebuildTplRows()
    {
        CfgTplHost.Children.Clear();
        _tplBoxes.Clear();
        for (int i = 0; i < _working.Tpls.Count; i++)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var label = new TextBlock { Text = $"模板{i + 1}:", VerticalAlignment = VerticalAlignment.Center, FontSize = 13 };
            var box = new TextBox { Text = _working.Tpls[i], FontSize = 13 };
            var del = new Button { Content = "删", FontSize = 12, IsEnabled = i >= 2 && _working.Tpls.Count > 2 };
            int idx = i;
            del.Click += (_, _) => { if (idx >= 2 && _working.Tpls.Count > 2) { _working.Tpls.RemoveAt(idx); RebuildTplRows(); } };
            Grid.SetColumn(label, 0); Grid.SetColumn(box, 1); Grid.SetColumn(del, 2);
            row.Children.Add(label); row.Children.Add(box); row.Children.Add(del);
            _tplBoxes.Add(box);
            CfgTplHost.Children.Add(row);
        }
    }

    private void Save()
    {
        var cfg = _working;
        cfg.Welcome = Split(CfgWelcome.Text);
        cfg.Like = Split(CfgLike.Text);
        cfg.Gift = Split(CfgGift.Text);
        cfg.Follow = Split(CfgFollow.Text);
        cfg.FansClub = Split(CfgFansClub.Text);
        cfg.Share = Split(CfgShare.Text);
        cfg.Member = Split(CfgMember.Text);
        cfg.Tpls = _tplBoxes.Select(b => b.Text.Trim()).Where(t => t.Length > 0).ToList();
        if (cfg.Tpls.Count < 2)
        {
            ShowDialog("模板至少需要两个");
            return;
        }
        cfg.Tpl1 = cfg.Tpls[0]; cfg.Tpl2 = cfg.Tpls[1];
        int.TryParse(CfgSec.Text, out int sec); cfg.LimitSeconds = sec < 0 ? 0 : sec;
        int.TryParse(CfgMax.Text, out int max); cfg.LimitMax = max < 0 ? 0 : max;
        int.TryParse(CfgDupMin.Text, out int dup); cfg.DupMinutes = dup < 0 ? 0 : dup;
        cfg.LimitWelcomeOnly = CfgWOnly.IsOn;
        int.TryParse(CfgFloodSec.Text, out int fsec); cfg.FloodSeconds = fsec <= 0 ? 10 : fsec;
        int.TryParse(CfgFloodMax.Text, out int fmax); cfg.FloodMax = fmax <= 0 ? 4 : fmax;
        cfg.FloodMsg = string.IsNullOrWhiteSpace(CfgFloodMsg.Text) ? "感谢各位新来的老师" : CfgFloodMsg.Text.Trim();
        if (cfg.EventDedupSeconds <= 0) cfg.EventDedupSeconds = 120;

        var alias = new Dictionary<string, string>();
        foreach (var line in Split(CfgAlias.Text))
        {
            var m = System.Text.RegularExpressions.Regex.Match(line, @"^(.+?)\s*[=＝:：]\s*(.+)$");
            if (m.Success)
            {
                var k = m.Groups[1].Value.Trim(); var v = m.Groups[2].Value.Trim();
                if (k.Length > 0 && v.Length > 0) alias[k] = v;
            }
        }
        cfg.NickAlias = alias;
        cfg.FillDefaults();
        _cfgSvc.SaveConfig(cfg);
        ConfigSaved?.Invoke(cfg);
        Close();
    }

    private void Reset()
    {
        var def = new AppConfig { RoomHistory = new List<RoomHistoryEntry>(_working.RoomHistory) };
        _working = def;
        FillUI();
    }

    private void OpenDir()
    {
        try
        {
            System.Diagnostics.Process.Start("explorer.exe", _cfgSvc.DataDir);
        }
        catch { }
    }

    private async void ShowDialog(string msg)
    {
        var dlg = new ContentDialog { Title = "提示", Content = msg, CloseButtonText = "确定", XamlRoot = Content.XamlRoot };
        await dlg.ShowAsync();
    }
}
