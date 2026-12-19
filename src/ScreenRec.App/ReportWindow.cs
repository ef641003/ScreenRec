using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ScreenRec.App;

/// <summary>動作チェックの結果などの長い文章を見せる画面。</summary>
internal sealed class ReportWindow : Window
{
    public ReportWindow(string title, string text, string? filePath)
    {
        Title = title;
        Width = 760;
        Height = 560;
        MinWidth = 480;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = new SolidColorBrush(Color.FromRgb(0xF3, 0xF4, 0xF6));
        FontFamily = new FontFamily("Yu Gothic UI, Meiryo UI, Segoe UI");
        FontSize = 13;

        var box = new TextBox
        {
            Text = text,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("BIZ UDGothic, MS Gothic, Consolas"),
            FontSize = 12.5,
            Padding = new Thickness(8),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xD1, 0xD5, 0xDB)),
        };

        var copy = new Button { Content = "コピー", Padding = new Thickness(14, 4, 14, 4), MinHeight = 28, Margin = new Thickness(0, 0, 8, 0) };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(text); } catch { /* ほかのアプリが使用中 */ }
        };
        var open = new Button { Content = "保存先を開く", Padding = new Thickness(14, 4, 14, 4), MinHeight = 28, Margin = new Thickness(0, 0, 8, 0), IsEnabled = filePath != null && File.Exists(filePath) };
        open.Click += (_, _) =>
        {
            try { Process.Start("explorer.exe", "/select,\"" + filePath + "\""); } catch { /* 無視 */ }
        };
        var close = new Button { Content = "閉じる", Padding = new Thickness(14, 4, 14, 4), MinHeight = 28, IsDefault = true, IsCancel = true };
        close.Click += (_, _) => Close();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        buttons.Children.Add(copy);
        buttons.Children.Add(open);
        buttons.Children.Add(close);

        var root = new DockPanel { Margin = new Thickness(12) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(box);
        Content = root;
    }
}
