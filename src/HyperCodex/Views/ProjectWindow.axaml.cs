using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HyperCodex.Core;
using static HyperCodex.Core.ProjectShelf;

namespace HyperCodex.Views;

public partial class ProjectWindow : Window
{
    readonly string home, preferences;
    readonly Action<Uri> launch;
    readonly HashSet<string> collapsed = new();
    string selected;
    bool loading;
    bool opened;
    static readonly IBrush Accent = Brush.Parse("#71DDB5");
    static readonly IBrush Muted = Brush.Parse("#A5B7C5");

    public ProjectWindow() : this(Environment.GetEnvironmentVariable("CODEX_HOME")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        uri => Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })) { }

    internal ProjectWindow(string directory, string local, Action<Uri> open)
    {
        InitializeComponent();
        home = Path.GetFullPath(directory);
        preferences = Path.Combine(local, "HyperCodex", "projects", Fingerprint(home));
        launch = open;
        Opened += async (_, _) =>
        {
            opened = true;
            Guide.IsVisible = !File.Exists(Path.Combine(preferences, "guided"));
            await Refresh();
        };
        Activated += async (_, _) => { if (opened) await Refresh(); };
        Reload.Click += async (_, _) => await Refresh();
        Help.Click += (_, _) => { Guide.IsVisible = true; ShowStep(); };
        Skip.Click += (_, _) => EndGuide();
        Search.TextChanged += (_, _) => { Scroller.Offset = Vector.Zero; RenderRows(); };
        Profiles.SelectionChanged += (_, _) =>
        {
            if (loading || Profiles.SelectedItem is not Layout choice) return;
            selected = choice.Key;
            Scroller.Offset = Vector.Zero;
            collapsed.Clear();
            RenderRows();
            Remember("source", selected);
        };
    }

    async Task Refresh()
    {
        if (loading) return;
        loading = true;
        Reload.IsEnabled = Profiles.IsEnabled = false;
        Summary.Text = "正在读取本机项目…";
        try
        {
            var chosen = Path.Combine(preferences, "source");
            if (selected == null && File.Exists(chosen)) selected = File.ReadAllText(chosen).Trim();
            var layouts = await Task.Run(() => ProjectShelf.Load(home));
            var choice = layouts.FirstOrDefault(l => l.Key == selected);
            bool same = layouts.All(layouts[0].SameView);
            if (choice == null && string.IsNullOrEmpty(selected) && same) choice = layouts[0];
            Profiles.ItemsSource = layouts;
            Profiles.SelectedItem = choice;
            Picker.IsVisible = !same || choice == null;
            RenderRows();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        {
            Summary.Text = "无法刷新。请确认 Codex 已登记本机项目，再点「刷新」。";
        }
        finally { loading = false; Reload.IsEnabled = Profiles.IsEnabled = true; }
    }

    void Remember(string key, string value)
    {
        try
        {
            Directory.CreateDirectory(preferences);
            File.WriteAllText(Path.Combine(preferences, key), value);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Summary.Text = "无法保存这次选择，下次打开时可重新选择。"; }
    }

    void ShowStep()
    {
        bool choose = Profiles.SelectedItem is not Layout;
        bool search = !choose && string.IsNullOrWhiteSpace(Search.Text);
        Hint.Text = choose ? "请选择要沿用的分区。切换登录方式后，这里仍使用你的选择。"
            : search ? "在搜索框输入项目名，或直接点下方的项目。"
            : "点项目在 Codex 新建对话。路径显示在项目名下方。";
        Profiles.BorderBrush = Guide.IsVisible && choose ? Accent : Muted;
        Search.BorderBrush = Guide.IsVisible && search ? Accent : Muted;
    }

    void EndGuide()
    {
        Guide.IsVisible = false;
        ShowStep();
        Remember("guided", "1");
    }

    void RenderRows()
    {
        Rows.Children.Clear();
        ShowStep();
        if (Profiles.SelectedItem is not Layout model)
        {
            Summary.Text = "选择一个本机布局即可查看项目。";
            return;
        }
        string query = (Search.Text ?? "").Trim();
        bool Matches(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
        int count = 0, missing = 0;
        foreach (var group in model.Groups.Append(new Group("其他本机项目", model.Other)))
        {
            var hits = group.Projects.Where(p => Matches(group.Name) || Matches(p.Name) || p.Roots.Any(Matches)).ToArray();
            if (hits.Length == 0 && (query.Length > 0 || group.Projects == model.Other)) continue;
            count += hits.Length;
            bool folded = query.Length == 0 && collapsed.Contains(group.Name);
            var header = new Button {
                Content = $"{(folded ? "▸" : "▾")}   {group.Name}    {hits.Length}",
                Background = Brushes.Transparent, BorderBrush = Brushes.Transparent, Foreground = Accent,
                FontWeight = FontWeight.SemiBold, FontSize = 14,
                Padding = new Thickness(2, 10, 4, 6), HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left, IsEnabled = hits.Length != 0 && query.Length == 0
            };
            header.Click += (_, _) =>
            {
                if (!collapsed.Remove(group.Name)) collapsed.Add(group.Name);
                RenderRows();
            };
            Rows.Children.Add(header);
            foreach (var project in hits)
                foreach (string path in project.Roots)
                {
                    bool exists = Directory.Exists(path);
                    if (!exists) missing++;
                    if (!folded) Rows.Children.Add(MakeRow(project, path, exists));
                }
        }
        Summary.Text = count == 0 ? (query.Length > 0 ? "没有匹配的项目，试试文件夹名称。" : "请先在 Codex 中添加本机项目。")
            : $"{count} 个项目  ·  点项目在 Codex 新建对话" + (missing > 0 ? $"  ·  {missing} 个路径不可用" : "");
    }

    Button MakeRow(Project project, string path, bool exists)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var lines = new StackPanel { Spacing = 3 };
        lines.Children.Add(new TextBlock { Text = project.Name, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Brushes.White, FontWeight = FontWeight.Medium });
        lines.Children.Add(new TextBlock { Text = path, FontSize = 12, Foreground = Muted,
            TextTrimming = TextTrimming.CharacterEllipsis });
        row.Children.Add(lines);
        var action = new TextBlock { Text = !exists ? "路径不存在" : project.Unread ? "未读  ↗" : "新对话  ↗",
            VerticalAlignment = VerticalAlignment.Center, Foreground = project.Unread ? Accent : Muted,
            FontSize = 12, Margin = new Thickness(8, 0, 0, 0) };
        Grid.SetColumn(action, 1);
        row.Children.Add(action);
        var button = new Button { Content = row, IsEnabled = exists };
        button.Classes.Add("project");
        ToolTip.SetTip(button, path);
        button.Click += (_, _) =>
        {
            try
            {
                launch(NewChat(path));
                if (Guide.IsVisible) EndGuide();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception or InvalidOperationException)
            { Summary.Text = "无法打开，请检查文件夹和 Codex 桌面应用。"; }
        };
        return button;
    }
}
