using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PartitionTW.App;

public sealed class PromptWindow : Window
{
    public PromptWindow(Window owner, string message, string action)
    {
        Owner = owner; Title = L.T("執行前確認"); Width = 680; Height = 250;
        ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brushes.White;
        var root = new DockPanel { Margin = new(20) };
        Content = root;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(buttons, Dock.Bottom); root.Children.Add(buttons);
        var cancel = new Button { Content = L.T("取消"), FontSize = 16, IsCancel = true, IsDefault = true, Padding = new(14, 6, 14, 6), Margin = new(0, 0, 10, 0) };
        cancel.Click += (_, _) => DialogResult = false; buttons.Children.Add(cancel);
        var proceed = new Button { Content = action, FontSize = 16, Padding = new(14, 6, 14, 6) };
        proceed.Click += (_, _) => DialogResult = true; buttons.Children.Add(proceed);
        root.Children.Add(new TextBlock { Text = message, FontSize = 18, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(139, 30, 45)), TextWrapping = TextWrapping.Wrap });
        Loaded += (_, _) => cancel.Focus();
    }
}
