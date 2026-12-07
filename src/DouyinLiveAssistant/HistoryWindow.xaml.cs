using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using DouyinLiveAssistant.Models;
using DouyinLiveAssistant.Services;

namespace DouyinLiveAssistant;

public sealed partial class HistoryWindow : Window
{
    private readonly ConfigService _cfgSvc;
    private AppConfig _cfg;
    public event Action<string>? PickRoom;

    public HistoryWindow(AppConfig cfg, ConfigService cfgSvc)
    {
        InitializeComponent();
        _cfg = cfg;
        _cfgSvc = cfgSvc;
        Render();

        CloseBtn.Click += (_, _) => Close();
        AddCurrentBtn.Click += (_, _) =>
        {
            _cfgSvc.AddRoom(_cfg, "https://live.douyin.com/");
            Render();
        };
        ClearBtn.Click += async (_, _) =>
        {
            var dlg = new ContentDialog { Title = "清空历史", Content = "确定清空全部直播间历史吗? 此操作不可撤销。",
                                          PrimaryButtonText = "清空", CloseButtonText = "取消", XamlRoot = Content.XamlRoot };
            if (await dlg.ShowAsync() == ContentDialogResult.Primary)
            {
                _cfg.RoomHistory.Clear();
                _cfgSvc.SaveConfig(_cfg);
                Render();
            }
        };
    }

    private void Render()
    {
        HistHost.Children.Clear();
        if (_cfg.RoomHistory.Count == 0)
        {
            HistHost.Children.Add(new TextBlock { Text = "还没有记录。开始捕获一个直播间后会自动记在这里。",
                                                  FontSize = 13, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Gray) });
            return;
        }
        foreach (var entry in _cfg.RoomHistory)
        {
            var border = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10, 12, 10),
                Background = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"]
            };
            var grid = new Grid { ColumnDefinitions = { new ColumnDefinition { Width = new GridLength(190) },
                                                        new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                                                        new ColumnDefinition { Width = GridLength.Auto },
                                                        new ColumnDefinition { Width = GridLength.Auto } }, ColumnSpacing = 10 };
            var note = new TextBox { Text = string.IsNullOrWhiteSpace(entry.Note) ? entry.Anchor : entry.Note, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
            note.LostFocus += (_, _) =>
            {
                var v = note.Text.Trim();
                if (v != entry.Note) { entry.Note = v; _cfgSvc.SaveConfig(_cfg); }
            };
            var urlStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            urlStack.Children.Add(new TextBlock { Text = entry.Url, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
                                                  Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });
            urlStack.Children.Add(new TextBlock { Text = $"最近 {entry.Last} · 共 {entry.Count} 次", FontSize = 11,
                                                  Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorTertiaryBrush"] });
            var pick = new Button { Content = "填入", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            var captured = entry;
            pick.Click += (_, _) => { PickRoom?.Invoke(captured.Url); Close(); };
            var del = new Button { Content = "删", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            del.Click += (_, _) => { _cfg.RoomHistory.Remove(captured); _cfgSvc.SaveConfig(_cfg); Render(); };
            Grid.SetColumn(note, 0); Grid.SetColumn(urlStack, 1); Grid.SetColumn(pick, 2); Grid.SetColumn(del, 3);
            grid.Children.Add(note); grid.Children.Add(urlStack); grid.Children.Add(pick); grid.Children.Add(del);
            border.Child = grid;
            HistHost.Children.Add(border);
        }
    }
}
