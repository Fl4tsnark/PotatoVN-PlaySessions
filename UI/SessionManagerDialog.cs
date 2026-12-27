using System.Numerics;
using GalgameManager.Models;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using PotatoVN.PlaySessions.Models;
using PotatoVN.PlaySessions.Storage;
using Windows.System;
using Windows.UI;

namespace PotatoVN.PlaySessions.UI;

/// <summary>
/// Minimalist native PotatoVN-style session manager modeled directly after EditPlayTimeDialog:
/// native ListView selection + compact summary + bottom [+] [Edit] [Delete] bar.
/// Adding/editing opens a separate floating modal popup on top of the session list
/// without replacing the underlying dialog content.
/// </summary>
internal static class SessionManagerDialog
{
    private static bool _isOpen;

    public static async Task ShowAsync(
        FrameworkElement hostElement,
        Galgame game,
        PlaySessionStore store,
        DateOnly? initialDate,
        Action onDataChanged,
        Action<InfoBarSeverity, string> log,
        Func<PlaySessionRecord?>? getActiveSession = null)
    {
        if (_isOpen || hostElement.XamlRoot is null)
        {
            return;
        }

        _isOpen = true;
        try
        {
            DateOnly? filterDate = initialDate;
            bool hasChanges = false;
            Popup? activeEditorPopup = null;
            Action? closeActivePopup = null;

            List<PlaySessionRecord> workingRecords = store
                .ReadSessionsForGame(game.Uuid)
                .Where(record => record.EndReason != SessionEndReasons.Active)
                .Select(CloneRecord)
                .ToList();
            var originalIds = workingRecords.Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
            workingRecords.Sort(static (a, b) => a.Start.CompareTo(b.Start));

            var dialog = new ContentDialog
            {
                XamlRoot = hostElement.XamlRoot,
                RequestedTheme = hostElement.ActualTheme,
                Title = "游玩时段",
                PrimaryButtonText = "确定",
                SecondaryButtonText = "取消",
                DefaultButton = ContentDialogButton.None
            };

            if (Application.Current?.Resources?.TryGetValue("DefaultContentDialogStyle", out object? dialogStyleObj) == true
                && dialogStyleObj is Style dialogStyle)
            {
                dialog.Style = dialogStyle;
            }

            var listModeGrid = new Grid
            {
                Width = 340,
                MaxHeight = 300
            };
            listModeGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Optional date filter bar
            listModeGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Native ListView
            listModeGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Summary line
            listModeGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Bottom [+ / Edit / Delete] bar

            // Row 0: Optional single-date filter bar (hidden when viewing all)
            var filterBar = new Grid
            {
                Margin = new Thickness(8, 0, 4, 2),
                Visibility = Visibility.Collapsed
            };
            filterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            filterBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var filterDateText = new TextBlock
            {
                FontSize = 13,
                Opacity = 0.68,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(filterDateText, 0);
            filterBar.Children.Add(filterDateText);

            var showAllButton = new Button
            {
                Content = "查看全部",
                FontSize = 12.5,
                Padding = new Thickness(8, 2, 8, 2),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0)
            };
            Grid.SetColumn(showAllButton, 1);
            filterBar.Children.Add(showAllButton);

            Grid.SetRow(filterBar, 0);
            listModeGrid.Children.Add(filterBar);

            // Row 1: Native ListView (compact height, clean WinUI selection indicator)
            var listView = new ListView
            {
                SelectionMode = ListViewSelectionMode.Single,
                MaxHeight = 210,
                MinHeight = 40
            };

            var emptyHint = new TextBlock
            {
                FontSize = 13.5,
                Opacity = 0.55,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 16, 8, 16),
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed
            };

            var listArea = new Grid();
            listArea.Children.Add(listView);
            listArea.Children.Add(emptyHint);
            Grid.SetRow(listArea, 1);
            listModeGrid.Children.Add(listArea);

            // Row 2: Compact summary line (same placement as "游玩次数" in EditPlayTimeDialog)
            var summaryText = new TextBlock
            {
                FontSize = 14,
                Opacity = 0.75,
                Margin = new Thickness(8, 6, 8, 4)
            };
            Grid.SetRow(summaryText, 2);
            listModeGrid.Children.Add(summaryText);

            // Row 3: Native bottom action buttons ([+] [Edit] [Delete])
            var addBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Content = new FontIcon { Glyph = "\uE710", FontSize = 14 }
            };
            ToolTipService.SetToolTip(addBtn, "补录时段");

            var editBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsEnabled = false,
                Content = new FontIcon { Glyph = "\uE70F", FontSize = 14 }
            };
            ToolTipService.SetToolTip(editBtn, "编辑选中时段");

            var deleteBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsEnabled = false,
                Content = new FontIcon { Glyph = "\uE74D", FontSize = 14 }
            };
            ToolTipService.SetToolTip(deleteBtn, "删除选中时段");

            var bottomActions = new Grid
            {
                ColumnSpacing = 8,
                Margin = new Thickness(0, 2, 0, -12)
            };
            bottomActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bottomActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bottomActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(addBtn, 0);
            Grid.SetColumn(editBtn, 1);
            Grid.SetColumn(deleteBtn, 2);
            bottomActions.Children.Add(addBtn);
            bottomActions.Children.Add(editBtn);
            bottomActions.Children.Add(deleteBtn);

            Grid.SetRow(bottomActions, 3);
            listModeGrid.Children.Add(bottomActions);

            dialog.Content = listModeGrid;

            PlaySessionRecord? GetSelectedRecord()
            {
                return (listView.SelectedItem as FrameworkElement)?.Tag as PlaySessionRecord;
            }

            void UpdateSelectionButtons()
            {
                bool hasSelection = GetSelectedRecord() is not null;
                editBtn.IsEnabled = hasSelection;
                deleteBtn.IsEnabled = hasSelection;
            }

            void RefreshList(string? selectSessionId = null)
            {
                workingRecords.Sort(static (a, b) => a.Start.CompareTo(b.Start));
                listView.Items.Clear();

                var indexed = new List<(int Index, PlaySessionRecord Record)>(workingRecords.Count);
                for (int i = 0; i < workingRecords.Count; i++)
                {
                    indexed.Add((i + 1, workingRecords[i]));
                }

                List<(int Index, PlaySessionRecord Record)> visible;
                if (filterDate is { } targetDate)
                {
                    filterBar.Visibility = Visibility.Visible;
                    filterDateText.Text = $"{targetDate:yyyy/MM/dd} 时段";
                    visible = indexed.Where(item => OverlapsLocalDate(item.Record, targetDate)).ToList();
                }
                else
                {
                    filterBar.Visibility = Visibility.Collapsed;
                    visible = indexed;
                }

                PlaySessionRecord? activeSession = getActiveSession?.Invoke();
                bool showActive = activeSession is not null
                    && (filterDate is null || OverlapsLocalDate(activeSession, filterDate.Value));
                if (showActive)
                {
                    visible.Add((0, activeSession!));
                }

                if (visible.Count == 0)
                {
                    listView.Visibility = Visibility.Collapsed;
                    emptyHint.Visibility = Visibility.Visible;
                    emptyHint.Text = filterDate is not null
                        ? "当天暂无时段记录，可点击下方「+」补录"
                        : "暂无时段记录";
                }
                else
                {
                    listView.Visibility = Visibility.Visible;
                    emptyHint.Visibility = Visibility.Collapsed;

                    ListViewItem? itemToSelect = null;

                    foreach ((int index, PlaySessionRecord record) in visible)
                    {
                        bool isActive = ReferenceEquals(record, activeSession);
                        DateTimeOffset localStart = record.Start.ToLocalTime();
                        DateTimeOffset localEnd = record.End.ToLocalTime();
                        TimeSpan duration = localEnd - localStart;

                        var rowGrid = new Grid
                        {
                            ColumnSpacing = 6
                        };
                        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
                        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                        Brush? activeBrush = null;
                        string timeDisplay;
                        if (isActive)
                        {
                            activeBrush = ResolveThemeBrush(
                                "AccentTextFillColorPrimaryBrush",
                                hostElement.ActualTheme == ElementTheme.Dark
                                    ? Color.FromArgb(255, 0x99, 0xEB, 0xFF)
                                    : Color.FromArgb(255, 0x00, 0x5A, 0x9E));
                            rowGrid.Children.Add(new Ellipse
                            {
                                Width = 6,
                                Height = 6,
                                Fill = activeBrush,
                                HorizontalAlignment = HorizontalAlignment.Left,
                                Margin = new Thickness(4, 0, 0, 0),
                                VerticalAlignment = VerticalAlignment.Center
                            });
                            timeDisplay = localStart.Date == DateTime.Now.Date
                                ? $"{localStart:yyyy/MM/dd} {localStart:HH:mm}~进行中"
                                : $"{localStart:MM/dd HH:mm}~进行中";
                        }
                        else
                        {
                            rowGrid.Children.Add(new TextBlock
                            {
                                Text = $"#{index}",
                                FontSize = 13,
                                Opacity = 0.45,
                                VerticalAlignment = VerticalAlignment.Center
                            });
                            timeDisplay = localStart.Date == localEnd.Date
                                ? $"{localStart:yyyy/MM/dd} {localStart:HH:mm}~{localEnd:HH:mm}"
                                : $"{localStart:MM/dd HH:mm}~{localEnd:MM/dd HH:mm}";
                        }

                        var timeBlock = new TextBlock
                        {
                            Text = timeDisplay,
                            FontSize = 14,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        Grid.SetColumn(timeBlock, 1);
                        rowGrid.Children.Add(timeBlock);

                        string reason = isActive ? "游玩中" : FormatShortReason(record.EndReason);
                        string meta = string.IsNullOrEmpty(reason)
                            ? FormatDuration(duration)
                            : $"{FormatDuration(duration)} · {reason}";

                        var metaBlock = new TextBlock
                        {
                            Text = meta,
                            FontSize = 13,
                            Opacity = isActive ? 1.0 : 0.6,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        if (activeBrush is not null) metaBlock.Foreground = activeBrush;
                        Grid.SetColumn(metaBlock, 2);
                        rowGrid.Children.Add(metaBlock);

                        var listItem = new ListViewItem
                        {
                            MinHeight = 34,
                            Padding = new Thickness(8, 2, 8, 2),
                            HorizontalContentAlignment = HorizontalAlignment.Stretch,
                            Content = rowGrid,
                            Tag = isActive ? null : record
                        };
                        listView.Items.Add(listItem);

                        if (!isActive && selectSessionId is not null && string.Equals(record.Id, selectSessionId, StringComparison.Ordinal))
                        {
                            itemToSelect = listItem;
                        }
                    }

                    if (itemToSelect is not null)
                    {
                        listView.SelectedItem = itemToSelect;
                        listView.ScrollIntoView(itemToSelect);
                    }
                }

                double totalSeconds = visible.Sum(item => Math.Max(0, (item.Record.End - item.Record.Start).TotalSeconds));
                string suffix = !showActive ? string.Empty : visible.Count == 1 ? "（游玩中）" : "（含游玩中）";
                summaryText.Text = visible.Count > 0
                    ? $"共 {visible.Count} 条 · 合计 {FormatDuration(TimeSpan.FromSeconds(totalSeconds))}{suffix}"
                    : "共 0 条记录";

                UpdateSelectionButtons();
            }

            void ShowEditorPopup(PlaySessionRecord? editingRecord)
            {
                if (activeEditorPopup is not null || hostElement.XamlRoot is null)
                {
                    return;
                }

                XamlRoot xamlRoot = hostElement.XamlRoot;
                string title;
                DateTimeOffset initialStart;
                DateTimeOffset initialEnd;

                if (editingRecord is null)
                {
                    title = "补录时段";
                    DateTime nowLocal = DateTime.Now;
                    DateTime defaultTime = filterDate is { } d
                        ? new DateTime(d.Year, d.Month, d.Day, nowLocal.Hour, nowLocal.Minute, 0, DateTimeKind.Local)
                        : new DateTime(nowLocal.Year, nowLocal.Month, nowLocal.Day, nowLocal.Hour, nowLocal.Minute, 0, DateTimeKind.Local);
                    initialStart = new DateTimeOffset(defaultTime);
                    initialEnd = initialStart;
                }
                else
                {
                    int idx = workingRecords.FindIndex(r => string.Equals(r.Id, editingRecord.Id, StringComparison.Ordinal));
                    title = idx >= 0 ? $"编辑时段 #{idx + 1}" : "编辑时段";
                    initialStart = editingRecord.Start.ToLocalTime();
                    initialEnd = editingRecord.End.ToLocalTime();
                }

                var startInput = new SegmentedDateTimeInput { Value = initialStart };
                var endInput = new SegmentedDateTimeInput { Value = initialEnd };

                var errorText = new TextBlock
                {
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 118, 118)),
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Visibility = Visibility.Collapsed
                };

                var titleRow = new Grid();
                titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var titleBlock = new TextBlock
                {
                    Text = title,
                    FontSize = 16,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(titleBlock, 0);
                titleRow.Children.Add(titleBlock);

                var closeIconBtn = new Button
                {
                    Width = 28,
                    Height = 28,
                    Padding = new Thickness(0),
                    Background = new SolidColorBrush(Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Opacity = 0.72,
                    Content = new FontIcon { Glyph = "\uE711", FontSize = 12 }
                };
                Grid.SetColumn(closeIconBtn, 1);
                titleRow.Children.Add(closeIconBtn);

                var startBlock = new StackPanel { Spacing = 5 };
                startBlock.Children.Add(new TextBlock { Text = "开始时间", FontSize = 13, Opacity = 0.85 });
                startBlock.Children.Add(startInput);

                var endBlock = new StackPanel { Spacing = 5 };
                endBlock.Children.Add(new TextBlock { Text = "结束时间", FontSize = 13, Opacity = 0.85 });
                endBlock.Children.Add(endInput);

                var bodyStack = new StackPanel
                {
                    Spacing = 10,
                    Padding = new Thickness(18, 14, 18, 14)
                };
                bodyStack.Children.Add(titleRow);
                bodyStack.Children.Add(startBlock);
                bodyStack.Children.Add(endBlock);
                bodyStack.Children.Add(errorText);

                var saveBtn = new Button
                {
                    Content = "保存",
                    FontSize = 13.5,
                    Height = 32,
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };
                if (Application.Current?.Resources?.TryGetValue("AccentButtonStyle", out object? accentObj) == true
                    && accentObj is Style accentStyle)
                {
                    saveBtn.Style = accentStyle;
                }

                var cancelBtn = new Button
                {
                    Content = "取消",
                    FontSize = 13.5,
                    Height = 32,
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };

                var footerButtons = new Grid { ColumnSpacing = 8 };
                footerButtons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                footerButtons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetColumn(saveBtn, 0);
                Grid.SetColumn(cancelBtn, 1);
                footerButtons.Children.Add(saveBtn);
                footerButtons.Children.Add(cancelBtn);

                var footerBorder = new Border
                {
                    Padding = new Thickness(18, 12, 18, 12),
                    BorderThickness = new Thickness(0, 1, 0, 0),
                    BorderBrush = ResolveThemeBrush("CardStrokeColorDefaultBrush", Color.FromArgb(40, 128, 128, 128)),
                    Background = ResolveThemeBrush("LayerOnMicaBaseAltFillColorDefaultBrush", Color.FromArgb(30, 0, 0, 0)),
                    Child = footerButtons
                };

                var cardContent = new StackPanel();
                cardContent.Children.Add(bodyStack);
                cardContent.Children.Add(footerBorder);

                var modalCard = new Border
                {
                    Width = 328,
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1),
                    Background = ResolveThemeBrush("ContentDialogBackground", Color.FromArgb(255, 43, 43, 43)),
                    BorderBrush = ResolveThemeBrush("ContentDialogBorderBrush", Color.FromArgb(65, 255, 255, 255)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TabFocusNavigation = KeyboardNavigationMode.Cycle,
                    Child = cardContent
                };
                try
                {
                    modalCard.Shadow = new ThemeShadow();
                    modalCard.Translation = new Vector3(0, 0, 48);
                }
                catch
                {
                    // Ignore shadow setup failures on older systems.
                }

                var backdrop = new Grid
                {
                    Width = xamlRoot.Size.Width,
                    Height = xamlRoot.Size.Height,
                    RequestedTheme = hostElement.ActualTheme,
                    Background = new SolidColorBrush(Color.FromArgb(96, 0, 0, 0))
                };
                backdrop.Children.Add(modalCard);

                var popup = new Popup
                {
                    XamlRoot = xamlRoot,
                    IsLightDismissEnabled = false,
                    Child = backdrop
                };

                void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
                {
                    backdrop.Width = sender.Size.Width;
                    backdrop.Height = sender.Size.Height;
                }

                void FocusEditor()
                {
                    if (!startInput.FocusFirstSegment())
                    {
                        cancelBtn.Focus(FocusState.Programmatic);
                    }
                }

                void OnBackdropLoaded(object sender, RoutedEventArgs e)
                {
                    backdrop.Loaded -= OnBackdropLoaded;
                    FocusEditor();
                }

                void OnBackdropPreviewKeyDown(object sender, KeyRoutedEventArgs e)
                {
                    if (e.Key == VirtualKey.Escape)
                    {
                        e.Handled = true;
                        ClosePopup();
                    }
                }

                void OnBackdropKeyDown(object sender, KeyRoutedEventArgs e)
                {
                    if (e.Key == VirtualKey.Escape)
                    {
                        e.Handled = true;
                        ClosePopup();
                    }
                }

                void ClosePopup()
                {
                    xamlRoot.Changed -= OnXamlRootChanged;
                    backdrop.Loaded -= OnBackdropLoaded;
                    backdrop.PreviewKeyDown -= OnBackdropPreviewKeyDown;
                    backdrop.KeyDown -= OnBackdropKeyDown;
                    popup.IsOpen = false;
                    if (ReferenceEquals(activeEditorPopup, popup))
                    {
                        activeEditorPopup = null;
                        closeActivePopup = null;
                    }

                    try
                    {
                        addBtn.Focus(FocusState.Programmatic);
                    }
                    catch
                    {
                        // Ignore focus restore failures during dialog teardown.
                    }
                }

                backdrop.Loaded += OnBackdropLoaded;
                backdrop.PreviewKeyDown += OnBackdropPreviewKeyDown;
                backdrop.KeyDown += OnBackdropKeyDown;

                closeIconBtn.Click += (_, _) => ClosePopup();
                cancelBtn.Click += (_, _) => ClosePopup();

                saveBtn.Click += (_, _) =>
                {
                    DateTimeOffset parsedStart = startInput.Value;
                    DateTimeOffset parsedEnd = endInput.Value;
                    if (parsedEnd <= parsedStart)
                    {
                        errorText.Text = "结束时间必须晚于开始时间。";
                        errorText.Visibility = Visibility.Visible;
                        return;
                    }

                    string focusId;
                    if (editingRecord is null)
                    {
                        var added = new PlaySessionRecord
                        {
                            Version = 1,
                            Id = Guid.NewGuid().ToString("N"),
                            GameUuid = game.Uuid.ToString("D"),
                            Start = PlaySessionStore.TrimToSeconds(parsedStart),
                            End = PlaySessionStore.TrimToSeconds(parsedEnd),
                            EndReason = SessionEndReasons.Manual
                        };
                        workingRecords.Add(added);
                        focusId = added.Id;
                    }
                    else
                    {
                        PlaySessionRecord? existing = workingRecords.FirstOrDefault(
                            r => string.Equals(r.Id, editingRecord.Id, StringComparison.Ordinal));
                        if (existing is not null)
                        {
                            existing.Start = PlaySessionStore.TrimToSeconds(parsedStart);
                            existing.End = PlaySessionStore.TrimToSeconds(parsedEnd);
                        }
                        focusId = editingRecord.Id;
                    }

                    hasChanges = true;
                    ClosePopup();
                    RefreshList(focusId);
                };

                xamlRoot.Changed += OnXamlRootChanged;
                activeEditorPopup = popup;
                closeActivePopup = ClosePopup;
                popup.IsOpen = true;
                FocusEditor();
            }

            // Events
            listView.SelectionChanged += (_, _) => UpdateSelectionButtons();

            listView.DoubleTapped += (_, _) =>
            {
                if (GetSelectedRecord() is { } selected)
                {
                    ShowEditorPopup(selected);
                }
            };

            showAllButton.Click += (_, _) =>
            {
                filterDate = null;
                RefreshList();
            };

            addBtn.Click += (_, _) => ShowEditorPopup(null);

            editBtn.Click += (_, _) =>
            {
                if (GetSelectedRecord() is { } selected)
                {
                    ShowEditorPopup(selected);
                }
            };

            deleteBtn.Click += (_, _) =>
            {
                if (GetSelectedRecord() is not { } selected) return;
                int removed = workingRecords.RemoveAll(r => string.Equals(r.Id, selected.Id, StringComparison.Ordinal));
                if (removed > 0)
                {
                    hasChanges = true;
                    RefreshList();
                }
            };

            dialog.PrimaryButtonClick += (_, _) =>
            {
                closeActivePopup?.Invoke();
                if (hasChanges)
                {
                    try
                    {
                        store.ReplaceSessionsForGame(game.Uuid, workingRecords, originalIds);
                        onDataChanged();
                    }
                    catch (Exception ex)
                    {
                        log(InfoBarSeverity.Warning, $"保存游玩时段失败: {ex.Message}");
                    }
                }
            };

            dialog.Closing += (_, args) =>
            {
                if (activeEditorPopup is not null && args.Result == ContentDialogResult.None)
                {
                    args.Cancel = true;
                    closeActivePopup?.Invoke();
                }
            };

            dialog.Closed += (_, _) => closeActivePopup?.Invoke();

            RefreshList();
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            log(InfoBarSeverity.Warning, $"打开时段明细弹窗失败: {ex.Message}");
        }
        finally
        {
            _isOpen = false;
        }
    }

    private static PlaySessionRecord CloneRecord(PlaySessionRecord src) => new()
    {
        Version = src.Version,
        Id = src.Id,
        GameUuid = src.GameUuid,
        Start = src.Start,
        End = src.End,
        EndReason = src.EndReason
    };

    private static bool OverlapsLocalDate(PlaySessionRecord record, DateOnly targetDate)
    {
        DateTimeOffset localStart = record.Start.ToLocalTime();
        DateTimeOffset localEnd = record.End.ToLocalTime();
        if (localEnd <= localStart) return false;

        DateOnly startDate = DateOnly.FromDateTime(localStart.DateTime);
        DateOnly endDate = DateOnly.FromDateTime(localEnd.DateTime);
        if (localEnd.TimeOfDay == TimeSpan.Zero && endDate > startDate)
        {
            endDate = endDate.AddDays(-1);
        }

        return targetDate >= startDate && targetDate <= endDate;
    }

    private static string FormatShortReason(string? endReason) => endReason switch
    {
        SessionEndReasons.Recovered => "恢复",
        SessionEndReasons.SleepSplit => "休眠",
        SessionEndReasons.Manual => "手动",
        _ => string.Empty
    };

    private static string FormatDuration(TimeSpan duration)
    {
        int totalMinutes = (int)Math.Round(Math.Max(0, duration.TotalMinutes), MidpointRounding.AwayFromZero);
        if (totalMinutes <= 0)
        {
            return "< 1m";
        }

        int hours = totalMinutes / 60;
        int minutes = totalMinutes % 60;
        if (hours > 0)
        {
            return minutes > 0 ? $"{hours}h{minutes}m" : $"{hours}h";
        }

        return $"{minutes}m";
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
