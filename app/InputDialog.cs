using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace KZManager;

/// <summary>轻量的单行 / 多行输入对话框，样式与暗色标题栏跟主界面一致。</summary>
public static class InputDialog
{
    public static string? Ask(Window owner, string title, string prompt, string initial)
    {
        var win = new Window
        {
            Title = title,
            Width = 520,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            ResizeMode = ResizeMode.NoResize,
            Background = (Brush)Application.Current.Resources["B_Bg"],
            FontFamily = (FontFamily)Application.Current.Resources["F_Ui"],
            Foreground = (Brush)Application.Current.Resources["B_Text"],
            WindowStyle = WindowStyle.ToolWindow
        };
        win.SourceInitialized += (_, _) => Theme.ApplyWindowTitleBar(win);

        var root = new Grid { Margin = new Thickness(20) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var lbl = new TextBlock
        {
            Text = prompt,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["B_TextDim"],
            Margin = new Thickness(0, 0, 0, 10)
        };
        Grid.SetRow(lbl, 0);
        root.Children.Add(lbl);

        var tb = new TextBox
        {
            Text = initial,
            Style = (Style)Application.Current.Resources["Input"],
            AcceptsReturn = prompt.Contains('\n')
        };
        if (prompt.Contains('\n'))
        {
            tb.AcceptsReturn = true;
            tb.TextWrapping = TextWrapping.Wrap;
            tb.Height = 96;
            tb.VerticalContentAlignment = VerticalAlignment.Top;
            tb.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
        Grid.SetRow(tb, 1);
        root.Children.Add(tb);

        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        var cancel = new Button
        {
            Content = "取消",
            Style = (Style)Application.Current.Resources["BtnSubtle"],
            MinWidth = 80,
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        var ok = new Button
        {
            Content = "确定",
            Style = (Style)Application.Current.Resources["BtnPrimary"],
            MinWidth = 80,
            IsDefault = true
        };
        ok.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        bar.Children.Add(cancel);
        bar.Children.Add(ok);
        Grid.SetRow(bar, 2);
        root.Children.Add(bar);

        win.Content = root;
        win.Loaded += (_, _) =>
        {
            tb.Focus();
            if (!prompt.Contains('\n')) tb.SelectAll();
        };

        return win.ShowDialog() == true ? tb.Text : null;
    }

    /// <summary>宽敞的多行粘贴对话框（用于批量导入代理、节点链接、Cookie 或 RPA JSON）。</summary>
    public static string? AskMultiline(Window owner, string title, string prompt, string initial = "")
    {
        var win = new Window
        {
            Title = title,
            Width = 640,
            Height = 400,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = owner,
            ResizeMode = ResizeMode.CanResize,
            Background = (Brush)Application.Current.Resources["B_Bg"],
            FontFamily = (FontFamily)Application.Current.Resources["F_Ui"],
            Foreground = (Brush)Application.Current.Resources["B_Text"]
        };
        win.SourceInitialized += (_, _) => Theme.ApplyWindowTitleBar(win);

        var root = new Grid { Margin = new Thickness(20) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var lbl = new TextBlock
        {
            Text = prompt,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["B_TextDim"],
            Margin = new Thickness(0, 0, 0, 10)
        };
        Grid.SetRow(lbl, 0);
        root.Children.Add(lbl);

        var tb = new TextBox
        {
            Text = initial,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = (FontFamily)Application.Current.Resources["F_Mono"],
            FontSize = 12,
            Padding = new Thickness(10),
            Background = (Brush)Application.Current.Resources["B_Card"],
            Foreground = (Brush)Application.Current.Resources["B_Text"],
            BorderBrush = (Brush)Application.Current.Resources["B_Line"],
            CaretBrush = (Brush)Application.Current.Resources["B_Accent"]
        };
        Grid.SetRow(tb, 1);
        root.Children.Add(tb);

        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };
        var cancel = new Button
        {
            Content = "取消",
            Style = (Style)Application.Current.Resources["BtnSubtle"],
            MinWidth = 84,
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        var ok = new Button
        {
            Content = "确定导入",
            Style = (Style)Application.Current.Resources["BtnPrimary"],
            MinWidth = 96
        };
        ok.Click += (_, _) => { win.DialogResult = true; win.Close(); };
        bar.Children.Add(cancel);
        bar.Children.Add(ok);
        Grid.SetRow(bar, 2);
        root.Children.Add(bar);

        win.Content = root;
        win.Loaded += (_, _) => tb.Focus();
        return win.ShowDialog() == true ? tb.Text : null;
    }
}
