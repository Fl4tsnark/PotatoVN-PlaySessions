using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PotatoVN.PlaySessions.Storage;
using Windows.UI;

namespace PotatoVN.PlaySessions.UI;

internal static class SettingsPanelFactory
{
    public static FrameworkElement Create(
        PlaySessionStore store,
        Action<InfoBarSeverity, string> log)
    {
        var root = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(0, 0, 0, 6)
        };

        string resolvedDir = store.ResolveExplorerDirectory();

        var openFolderButton = new Button
        {
            Content = "打开目录"
        };
        openFolderButton.Click += (_, _) =>
        {
            try
            {
                string folderToOpen = store.ResolveExplorerDirectory();
                Process.Start(new ProcessStartInfo
                {
                    FileName = folderToOpen,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                log(InfoBarSeverity.Warning, $"打开数据目录失败: {ex.Message}");
            }
        };

        root.Children.Add(CreateSettingCard(
            title: "数据目录",
            description: resolvedDir,
            rightControl: openFolderButton,
            selectableDescription: true));

        return root;
    }

    /// <summary>
    /// Matches PotatoVN's native Views/Control/Panel + Views/Control/Setting card style
    /// (CornerRadius=5, LayerFillColorDefaultBrush, CardStrokeColorDefaultBrush, Padding="15,10,50,10").
    /// </summary>
    private static Border CreateSettingCard(
        string title,
        string description,
        FrameworkElement rightControl,
        bool selectableDescription = false)
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var textStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center
        };
        textStack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap
        });
        textStack.Children.Add(new TextBlock
        {
            Text = description,
            FontSize = 12,
            Opacity = 0.6,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = selectableDescription
        });
        Grid.SetColumn(textStack, 0);
        grid.Children.Add(textStack);

        rightControl.VerticalAlignment = VerticalAlignment.Center;
        rightControl.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(rightControl, 1);
        grid.Children.Add(rightControl);

        return new Border
        {
            CornerRadius = new CornerRadius(5),
            Background = ResolveThemeBrush("LayerFillColorDefaultBrush", Color.FromArgb(20, 128, 128, 128)),
            BorderBrush = ResolveThemeBrush("CardStrokeColorDefaultBrush", Color.FromArgb(40, 128, 128, 128)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(15, 12, 50, 12),
            Child = grid
        };
    }

    private static Brush ResolveThemeBrush(string resourceKey, Color fallbackColor)
    {
        try
        {
            if (Application.Current?.Resources is { } resources && resources.TryGetValue(resourceKey, out object? raw))
            {
                if (raw is Brush brush) return brush;
                if (raw is Color color) return new SolidColorBrush(color);
            }
        }
        catch
        {
            // Ignore resource lookup failures.
        }

        return new SolidColorBrush(fallbackColor);
    }
}
