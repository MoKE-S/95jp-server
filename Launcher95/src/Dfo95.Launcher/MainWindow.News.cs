using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Dfo95.Launcher;

public partial class MainWindow
{
    private IReadOnlyList<LauncherNewsItem95> _news = [];
    private int _featuredIndex;
    private string _newsCategory = "综合";
    private void LoadNews()
    {
        string newsPath = Path.Combine(_userDataDirectory, "launcher-news.json");
        try
        {
            Directory.CreateDirectory(_userDataDirectory);
            if (!File.Exists(newsPath)) File.Copy(Path.Combine(AppContext.BaseDirectory, "launcher-news.json"), newsPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.WriteLine("Announcement preferences unavailable: " + ex.GetType().Name); newsPath = Path.Combine(AppContext.BaseDirectory, "launcher-news.json"); }
        var report = LauncherNews95.Read(newsPath);
        _news = report.Items; _featuredIndex = 0; NewsMessage.Text = report.Message;
        RenderNews();
    }
    private void RenderNews()
    {
        var featured = _news.Count == 0 ? null : _news[_featuredIndex % _news.Count];
        FeaturedTitle.Text = featured?.Title ?? "魔界大战公告";
        FeaturedSummary.Text = featured?.Summary ?? "公告暂不可用，稍后可重新读取。";
        FeaturedPosition.Text = _news.Count == 0 ? "—" : $"{_featuredIndex % _news.Count + 1:00} / {_news.Count:00}";
        FeaturedNewsButton.IsEnabled = featured is not null;
        NewsListPanel.Children.Clear();
        foreach (var item in _news.Where(n => _newsCategory == "综合" || n.Category == _newsCategory).Take(2))
        {
            var button = new Button { Style = (Style)Application.Current.Resources["PlainButton"], HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 3, 0, 5) };
            var row = new Grid(); row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = $"[{item.Category}]  {item.Title.Replace("\n", " ")}", FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 12, 0) });
            var date = new TextBlock { Text = item.Date, Foreground = Res("MutedBrush"), FontSize = 10 }; Grid.SetColumn(date, 1); row.Children.Add(date);
            button.Content = row; button.Click += (_, _) => CreateNewsWindow(item).ShowDialog(); NewsListPanel.Children.Add(button);
        }
        if (_news.Count > 0) NewsMessage.Text = NewsListPanel.Children.Count == 0 ? "此分类暂无公告" : "";
        var tabs = new[] { NewsAllTab, NewsUpdateTab, NewsGuideTab };
        for (int i = 0; i < tabs.Length; i++)
        {
            bool selected = new[] { "综合", "更新", "指南" }[i] == _newsCategory;
            tabs[i].Foreground = Res(selected ? "GoldBrush" : "MutedBrush");
            tabs[i].BorderBrush = selected ? Res("GoldBrush") : Brushes.Transparent;
        }
    }
    private void NewsAllClick(object sender, RoutedEventArgs e) { _newsCategory = "综合"; RenderNews(); }
    private void NewsUpdateClick(object sender, RoutedEventArgs e) { _newsCategory = "更新"; RenderNews(); }
    private void NewsGuideClick(object sender, RoutedEventArgs e) { _newsCategory = "指南"; RenderNews(); }
    private void PreviousNewsClick(object sender, RoutedEventArgs e) { if (_news.Count > 0) _featuredIndex = (_featuredIndex + _news.Count - 1) % _news.Count; RenderNews(); }
    private void NextNewsClick(object sender, RoutedEventArgs e) { if (_news.Count > 0) _featuredIndex = (_featuredIndex + 1) % _news.Count; RenderNews(); }
    private void FeaturedNewsClick(object sender, RoutedEventArgs e) { if (_news.Count > 0) CreateNewsWindow(_news[_featuredIndex % _news.Count]).ShowDialog(); }
    private void NewsCenterClick(object sender, RoutedEventArgs e) => CreateNewsWindow(null).ShowDialog();
    private void HelpClick(object sender, RoutedEventArgs e) => CreateNewsWindow(_news.FirstOrDefault(n => n.Category == "指南")).ShowDialog();
    private Window CreateNewsWindow(LauncherNewsItem95? selected)
    {
        var window = new Window { Title = selected?.Title.Replace("\n", " ") ?? "魔界大战 · 公告中心", Width = 680, Height = 520, MinWidth = 420, MinHeight = 320,
            Background = Res("BgBrush"), Foreground = Res("TextBrush"), WindowStartupLocation = WindowStartupLocation.CenterOwner };
        if (IsLoaded) window.Owner = this;
        var root = new DockPanel { Margin = new Thickness(24) };
        var reload = new Button { Content = "重新读取公告", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 0, 14) };
        DockPanel.SetDock(reload, Dock.Top); root.Children.Add(reload);
        var content = new StackPanel(); var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = content }; root.Children.Add(scroll);
        void Populate(LauncherNewsItem95? item)
        {
            content.Children.Clear();
            if (item is not null)
            {
                content.Children.Add(new TextBlock { Text = item.Title, FontSize = 25, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                content.Children.Add(new TextBlock { Text = item.Category + (string.IsNullOrWhiteSpace(item.Date) ? "" : " · " + item.Date), Foreground = Res("GoldBrush"), Margin = new Thickness(0, 9, 0, 20) });
                content.Children.Add(new TextBlock { Text = item.Body, FontSize = 14, TextWrapping = TextWrapping.Wrap, LineHeight = 25 });
                var back = new Button { Content = "查看全部公告", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 24, 0, 0) };
                back.Click += (_, _) => Populate(null); content.Children.Add(back);
            }
            else if (_news.Count == 0) content.Children.Add(new TextBlock { Text = NewsMessage.Text, TextWrapping = TextWrapping.Wrap });
            else foreach (var news in _news)
            {
                var button = new Button { Content = $"[{news.Category}]  {news.Title.Replace("\n", " ")}", HorizontalContentAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10) };
                button.Click += (_, _) => Populate(news); content.Children.Add(button);
            }
        }
        reload.Click += (_, _) => { LoadNews(); Populate(null); }; Populate(selected);
        window.Content = root; return window;
    }
}
