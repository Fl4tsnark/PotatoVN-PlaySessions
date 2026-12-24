using GalgameManager.Models;
using GalgameManager.WinApp.Base.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using PotatoVN.PlaySessions.Models;
using PotatoVN.PlaySessions.Storage;
using Windows.UI;

namespace PotatoVN.PlaySessions.UI;

internal sealed class PlayedTimePageEnhancer
{
    private const string WrapperTag = "PotatoVN-PlaySessions-SegmentBarWrapper";
    private const string CommandButtonTag = "PotatoVN-PlaySessions-SessionsButton";
    private const string TargetPageTypeName = "PlayedTimePage";
    private const string TargetFrameName = "NavigationFrame";
    private const double BarHeight = 24.0;
    private const double DefaultSegmentGap = 2.0;
    private const double RemainderMinSeconds = 60.0;

    private static readonly TimeSpan WindowPollInterval = TimeSpan.FromSeconds(2);
    private static readonly Color FallbackAccentColor = Color.FromArgb(255, 0, 120, 212);

    private readonly IPotatoVnApi _hostApi;
    private readonly PlaySessionStore _store;
    private readonly Action<InfoBarSeverity, string> _log;

    private readonly object _pollLock = new();
    private Timer? _windowPollTimer;
    private int _pollDispatchPending;
    private volatile bool _disposed;

    // UI-thread-only state
    private Window? _attachedWindow;
    private FrameworkElement? _pendingWindowContent;
    private Frame? _attachedFrame;

    private Page? _activePage;
    private Galgame? _activeGame;
    private ItemsRepeater? _activeRepeater;
    private CommandBar? _activeCommandBar;
    private AppBarButton? _sessionsCommandButton;
    private Dictionary<DateOnly, List<DailySessionSlice>> _activeSlicesByDate = new();
    private readonly Dictionary<UIElement, RowHookState> _rowStates = new();
    private readonly Dictionary<UIElement, (UIElement Target, TappedEventHandler Handler)> _rowTapHooks = new();

    private sealed class RowHookState
    {
        public required Rectangle OriginalRect { get; init; }
        public required StackPanel OverlayPanel { get; init; }
        public required long WidthCallbackToken { get; init; }
    }

    public PlayedTimePageEnhancer(
        IPotatoVnApi hostApi,
        PlaySessionStore store,
        Action<InfoBarSeverity, string> log)
    {
        _hostApi = hostApi;
        _store = store;
        _log = log;
    }

    public void Start()
    {
        if (_disposed) return;

        Window? window = SafeGetMainWindow();
        if (window is not null)
        {
            DispatchAttachWindow(window);
        }
        else
        {
            // During `/r` tray restart, MainWindow is null until restored.
            StartWindowPollTimer();
        }
    }

    public void NotifyPossibleWindowWake()
    {
        if (_disposed) return;

        Window? window = SafeGetMainWindow();
        if (window is not null)
        {
            DispatchAttachWindow(window);
        }
        else
        {
            StartWindowPollTimer();
        }
    }

    public void Stop()
    {
        _disposed = true;
        StopWindowPollTimer();

        SafeInvokeOnMainThread(() =>
        {
            DetachPageOnUiThread(restoreVisuals: true);
            DetachFrameAndWindowOnUiThread();
        });
    }

    private void StartWindowPollTimer()
    {
        lock (_pollLock)
        {
            if (_disposed || _windowPollTimer is not null) return;
            _windowPollTimer = new Timer(OnWindowPollTick, null, WindowPollInterval, WindowPollInterval);
        }
    }

    private void StopWindowPollTimer()
    {
        lock (_pollLock)
        {
            if (_windowPollTimer is not null)
            {
                try
                {
                    _windowPollTimer.Dispose();
                }
                catch
                {
                    // Ignore dispose errors.
                }
                _windowPollTimer = null;
            }
        }
    }

    private void OnWindowPollTick(object? _)
    {
        if (_disposed)
        {
            StopWindowPollTimer();
            return;
        }

        Window? window = SafeGetMainWindow();
        if (window is null)
        {
            return;
        }

        DispatchAttachWindow(window);
    }

    private void DispatchAttachWindow(Window window)
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _pollDispatchPending, 1) == 1) return;

        SafeInvokeOnMainThread(() =>
        {
            try
            {
                if (_disposed) return;
                TryAttachWindowOnUiThread(window);
            }
            finally
            {
                Interlocked.Exchange(ref _pollDispatchPending, 0);
            }
        });
    }

    private void TryAttachWindowOnUiThread(Window window)
    {
        if (ReferenceEquals(_attachedWindow, window) && _attachedFrame is not null)
        {
            StopWindowPollTimer();
            return;
        }

        if (!ReferenceEquals(_attachedWindow, window))
        {
            DetachPageOnUiThread();
            DetachFrameAndWindowOnUiThread();

            _attachedWindow = window;
            try
            {
                _attachedWindow.Closed += OnMainWindowClosed;
            }
            catch
            {
                _attachedWindow = null;
                StartWindowPollTimer();
                return;
            }
        }

        if (TryBindNavigationFrameOnUiThread(window))
        {
            StopWindowPollTimer();
            return;
        }

        if (window.Content is FrameworkElement root && !ReferenceEquals(_pendingWindowContent, root))
        {
            if (_pendingWindowContent is not null)
            {
                _pendingWindowContent.Loaded -= OnWindowContentLoaded;
            }
            _pendingWindowContent = root;
            _pendingWindowContent.Loaded += OnWindowContentLoaded;
        }

        // Keep lightweight background poll until NavigationFrame becomes available.
        StartWindowPollTimer();
    }

    private void OnWindowContentLoaded(object sender, RoutedEventArgs e)
    {
        if (_pendingWindowContent is not null)
        {
            _pendingWindowContent.Loaded -= OnWindowContentLoaded;
            _pendingWindowContent = null;
        }

        if (_disposed || _attachedWindow is null) return;

        if (TryBindNavigationFrameOnUiThread(_attachedWindow))
        {
            StopWindowPollTimer();
        }
    }

    private bool TryBindNavigationFrameOnUiThread(Window window)
    {
        if (_attachedFrame is not null)
        {
            return true;
        }

        Frame? frame = FindNavigationFrame(window.Content);
        if (frame is null)
        {
            return false;
        }

        _attachedFrame = frame;
        _attachedFrame.Navigated += OnFrameNavigated;
        return true;
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        DetachPageOnUiThread();
        DetachFrameAndWindowOnUiThread();

        if (!_disposed)
        {
            StartWindowPollTimer();
        }
    }

    private void DetachFrameAndWindowOnUiThread()
    {
        if (_attachedFrame is not null)
        {
            try
            {
                _attachedFrame.Navigated -= OnFrameNavigated;
            }
            catch
            {
                // Ignore COM disconnect during window close.
            }
            _attachedFrame = null;
        }

        if (_pendingWindowContent is not null)
        {
            try
            {
                _pendingWindowContent.Loaded -= OnWindowContentLoaded;
            }
            catch
            {
                // Ignore COM disconnect during window close.
            }
            _pendingWindowContent = null;
        }

        if (_attachedWindow is not null)
        {
            try
            {
                _attachedWindow.Closed -= OnMainWindowClosed;
            }
            catch
            {
                // Ignore COM disconnect during window close.
            }
            _attachedWindow = null;
        }
    }

    private void OnFrameNavigated(object sender, NavigationEventArgs e)
    {
        // Keep exiting page visuals intact during navigation transition to avoid flashing back to solid bars.
        DetachPageOnUiThread(restoreVisuals: false);

        if (_disposed)
        {
            return;
        }

        if (e.Parameter is not Galgame game) return;
        if (e.Content is not Page page) return;
        if (!string.Equals(page.GetType().Name, TargetPageTypeName, StringComparison.Ordinal)) return;

        AttachToPlayedTimePageOnUiThread(page, game);
    }

    private void AttachToPlayedTimePageOnUiThread(Page page, Galgame game)
    {
        _activePage = page;
        _activeGame = game;
        _activeSlicesByDate = _store.ReadDailySlicesForGame(game.Uuid);

        _activePage.Unloaded += OnPlayedTimePageUnloaded;

        EnsureCommandButtonOnUiThread(page);

        // Logical-tree search works right inside Frame.Navigated before initial layout realizes rows.
        ItemsRepeater? repeater = FindItemsRepeater(page.Content);
        if (repeater is not null)
        {
            BindRepeaterOnUiThread(repeater);
        }

        _activePage.Loaded += OnPlayedTimePageLoaded;
    }

    private void OnPlayedTimePageLoaded(object sender, RoutedEventArgs e)
    {
        if (_disposed || _activePage is null || _activeGame is null) return;

        EnsureCommandButtonOnUiThread(_activePage);

        if (_activeRepeater is null)
        {
            ItemsRepeater? repeater = FindItemsRepeater(_activePage.Content);
            if (repeater is not null)
            {
                BindRepeaterOnUiThread(repeater);
            }
        }

        if (_activeRepeater is not null)
        {
            RefreshRealizedRowsOnUiThread(_activeRepeater);
        }
    }

    private void OnPlayedTimePageUnloaded(object sender, RoutedEventArgs e)
    {
        DetachPageOnUiThread(restoreVisuals: false);
    }

    private void BindRepeaterOnUiThread(ItemsRepeater repeater)
    {
        if (ReferenceEquals(_activeRepeater, repeater)) return;

        if (_activeRepeater is not null)
        {
            _activeRepeater.ElementPrepared -= OnRepeaterElementPrepared;
            _activeRepeater.ElementClearing -= OnRepeaterElementClearing;
        }

        _activeRepeater = repeater;
        _activeRepeater.ElementPrepared += OnRepeaterElementPrepared;
        _activeRepeater.ElementClearing += OnRepeaterElementClearing;
    }

    private void DetachPageOnUiThread(bool restoreVisuals = true)
    {
        ClearAllRowHooksOnUiThread(restoreVisuals);
        DetachCommandButtonOnUiThread(removeFromBar: restoreVisuals);

        if (_activeRepeater is not null)
        {
            try
            {
                _activeRepeater.ElementPrepared -= OnRepeaterElementPrepared;
                _activeRepeater.ElementClearing -= OnRepeaterElementClearing;
            }
            catch
            {
                // Ignore teardown errors.
            }
            _activeRepeater = null;
        }

        if (_activePage is not null)
        {
            try
            {
                _activePage.Loaded -= OnPlayedTimePageLoaded;
                _activePage.Unloaded -= OnPlayedTimePageUnloaded;
            }
            catch
            {
                // Ignore teardown errors.
            }
            _activePage = null;
        }

        _activeGame = null;
        _activeSlicesByDate = new Dictionary<DateOnly, List<DailySessionSlice>>();
    }

    private void RefreshRealizedRowsOnUiThread(ItemsRepeater repeater)
    {
        try
        {
            int count = VisualTreeHelper.GetChildrenCount(repeater);
            for (int i = 0; i < count; i++)
            {
                if (VisualTreeHelper.GetChild(repeater, i) is UIElement child)
                {
                    EnhanceRowElementOnUiThread(child);
                }
            }
        }
        catch
        {
            // Ignore visual tree enumeration errors.
        }
    }

    private void OnRepeaterElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (_disposed || _activeGame is null)
        {
            return;
        }

        try
        {
            EnhanceRowElementOnUiThread(args.Element);
        }
        catch (Exception ex)
        {
            _log(InfoBarSeverity.Warning, $"渲染分段柱状图行失败: {ex.Message}");
        }
    }

    private void OnRepeaterElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        ClearRowHookOnUiThread(args.Element);
    }

    private void EnhanceRowElementOnUiThread(UIElement element)
    {
        ClearRowHookOnUiThread(element);

        if (_activeGame is null) return;

        // Strictly validate row structure:
        // [TextBlock(Date), Rectangle(Bar) | TaggedWrapperGrid, TextBlock(Time)]
        // Silently skip if the host page structure changes in a future update (e.g., PR #726).
        if (!TryMatchRowStructure(
                element,
                out StackPanel? rowPanel,
                out TextBlock? dateBlock,
                out Rectangle? origRect,
                out StackPanel? overlayPanel))
        {
            return;
        }

        string dateText = dateBlock!.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(dateText))
        {
            // `{x:Bind Date}` may populate right after ElementPrepared on recycled/new containers.
            Page? expectedPage = _activePage;
            Galgame? expectedGame = _activeGame;
            element.DispatcherQueue?.TryEnqueue(() =>
            {
                if (_disposed || !ReferenceEquals(_activePage, expectedPage) || !ReferenceEquals(_activeGame, expectedGame))
                {
                    return;
                }
                if (!string.IsNullOrWhiteSpace(dateBlock.Text))
                {
                    EnhanceRowElementOnUiThread(element);
                }
            });
            return;
        }

        DateOnly? parsedDate = PlaySessionStore.TryParseHostDate(dateText);
        if (parsedDate is null || !_activeSlicesByDate.TryGetValue(parsedDate.Value, out List<DailySessionSlice>? slices) || slices.Count == 0)
        {
            // Historical date without recorded sessions: keep original blue bar untouched,
            // but allow clicking the bar to inspect/backfill sessions for that date.
            if (overlayPanel is not null)
            {
                overlayPanel.Children.Clear();
            }
            origRect!.Opacity = 1.0;
            origRect.IsHitTestVisible = true;
            if (parsedDate is { } emptyDay)
            {
                AttachRowTapHookOnUiThread(rowPanel!, origRect, emptyDay);
            }
            return;
        }

        // Wrap original Rectangle in-place on first enhancement while preserving its x:Bind Width binding.
        if (overlayPanel is null)
        {
            overlayPanel = WrapOriginalRectangle(rowPanel!, origRect!);
        }

        origRect!.Opacity = 0.0;
        origRect.IsHitTestVisible = false;

        int hostMinutes = ResolveHostDayMinutes(_activeGame, dateText, parsedDate.Value);
        List<DailySessionSlice> capturedSlices = slices;
        Rectangle capturedRect = origRect;
        StackPanel capturedOverlay = overlayPanel;

        long token = capturedRect.RegisterPropertyChangedCallback(
            FrameworkElement.WidthProperty,
            (_, _) => RenderSegmentsOnUiThread(capturedRect, capturedOverlay, capturedSlices, hostMinutes));

        _rowStates[rowPanel!] = new RowHookState
        {
            OriginalRect = capturedRect,
            OverlayPanel = capturedOverlay,
            WidthCallbackToken = token
        };

        AttachRowTapHookOnUiThread(rowPanel!, capturedOverlay, parsedDate.Value);
        RenderSegmentsOnUiThread(capturedRect, capturedOverlay, capturedSlices, hostMinutes);
    }

    private void AttachRowTapHookOnUiThread(UIElement rowKey, UIElement target, DateOnly date)
    {
        DetachRowTapHookOnUiThread(rowKey);

        TappedEventHandler handler = (_, args) =>
        {
            args.Handled = true;
            OpenSessionManagerDialogOnUiThread(date);
        };

        target.Tapped += handler;
        _rowTapHooks[rowKey] = (target, handler);
    }

    private void DetachRowTapHookOnUiThread(UIElement rowKey)
    {
        if (_rowTapHooks.Remove(rowKey, out (UIElement Target, TappedEventHandler Handler) hook))
        {
            try
            {
                hook.Target.Tapped -= hook.Handler;
            }
            catch
            {
                // Ignore teardown errors.
            }
        }
    }

    private void EnsureCommandButtonOnUiThread(Page page)
    {
        if (_sessionsCommandButton is not null) return;

        CommandBar? commandBar = FindDescendant<CommandBar>(page.Content, static _ => true);
        if (commandBar is null) return;

        // Avoid duplicate injection if a tagged button already exists.
        foreach (ICommandBarElement existing in commandBar.PrimaryCommands)
        {
            if (existing is AppBarButton existingBtn && Equals(existingBtn.Tag, CommandButtonTag))
            {
                _activeCommandBar = commandBar;
                _sessionsCommandButton = existingBtn;
                _sessionsCommandButton.Click -= OnSessionsCommandButtonClick;
                _sessionsCommandButton.Click += OnSessionsCommandButtonClick;
                return;
            }
        }

        var button = new AppBarButton
        {
            Tag = CommandButtonTag,
            Label = "时段",
            AllowFocusOnInteraction = true,
            Icon = new FontIcon
            {
                FontFamily = new FontFamily("Segoe Fluent Icons"),
                Glyph = "\uE823"
            }
        };
        ToolTipService.SetToolTip(button, "查看或管理逐次游玩时段记录");
        button.Click += OnSessionsCommandButtonClick;

        commandBar.PrimaryCommands.Add(button);
        _activeCommandBar = commandBar;
        _sessionsCommandButton = button;
    }

    private void DetachCommandButtonOnUiThread(bool removeFromBar)
    {
        if (_sessionsCommandButton is not null)
        {
            try
            {
                _sessionsCommandButton.Click -= OnSessionsCommandButtonClick;
            }
            catch
            {
                // Ignore teardown errors.
            }

            if (removeFromBar && _activeCommandBar is not null)
            {
                try
                {
                    _activeCommandBar.PrimaryCommands.Remove(_sessionsCommandButton);
                }
                catch
                {
                    // Ignore teardown errors.
                }
            }

            _sessionsCommandButton = null;
        }

        _activeCommandBar = null;
    }

    private void OnSessionsCommandButtonClick(object sender, RoutedEventArgs e)
    {
        OpenSessionManagerDialogOnUiThread(initialDate: null);
    }

    private void OpenSessionManagerDialogOnUiThread(DateOnly? initialDate)
    {
        if (_disposed || _activePage is null || _activeGame is null)
        {
            return;
        }

        Page page = _activePage;
        Galgame game = _activeGame;
        _ = SessionManagerDialog.ShowAsync(
            page,
            game,
            _store,
            initialDate,
            ReloadActivePageSlicesOnUiThread,
            _log);
    }

    private void ReloadActivePageSlicesOnUiThread()
    {
        if (_disposed || _activeGame is null || _activeRepeater is null)
        {
            return;
        }

        _activeSlicesByDate = _store.ReadDailySlicesForGame(_activeGame.Uuid);
        RefreshRealizedRowsOnUiThread(_activeRepeater);
    }

    private static bool TryMatchRowStructure(
        UIElement element,
        out StackPanel? rowPanel,
        out TextBlock? dateBlock,
        out Rectangle? origRect,
        out StackPanel? existingOverlay)
    {
        rowPanel = null;
        dateBlock = null;
        origRect = null;
        existingOverlay = null;

        if (element is not StackPanel panel) return false;
        if (panel.Orientation != Orientation.Horizontal) return false;
        if (panel.Children.Count != 3) return false;
        if (panel.Children[0] is not TextBlock leftDate) return false;
        if (panel.Children[2] is not TextBlock) return false;

        UIElement middle = panel.Children[1];
        if (middle is Rectangle rawRect)
        {
            rowPanel = panel;
            dateBlock = leftDate;
            origRect = rawRect;
            existingOverlay = null;
            return true;
        }

        if (middle is Grid wrapper
            && Equals(wrapper.Tag, WrapperTag)
            && wrapper.Children.Count == 2
            && wrapper.Children[0] is Rectangle wrappedRect
            && wrapper.Children[1] is StackPanel overlay)
        {
            rowPanel = panel;
            dateBlock = leftDate;
            origRect = wrappedRect;
            existingOverlay = overlay;
            return true;
        }

        return false;
    }

    private static StackPanel WrapOriginalRectangle(StackPanel rowPanel, Rectangle origRect)
    {
        var wrapperGrid = new Grid
        {
            Tag = WrapperTag,
            Height = double.IsNaN(origRect.Height) || origRect.Height <= 0 ? BarHeight : origRect.Height,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };

        var overlayPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Height = wrapperGrid.Height,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };

        rowPanel.Children.RemoveAt(1);
        wrapperGrid.Children.Add(origRect);
        wrapperGrid.Children.Add(overlayPanel);
        rowPanel.Children.Insert(1, wrapperGrid);

        return overlayPanel;
    }

    private void ClearRowHookOnUiThread(UIElement element, bool restoreVisuals = true)
    {
        DetachRowTapHookOnUiThread(element);

        if (_rowStates.Remove(element, out RowHookState? state))
        {
            try
            {
                state.OriginalRect.UnregisterPropertyChangedCallback(FrameworkElement.WidthProperty, state.WidthCallbackToken);
            }
            catch
            {
                // Ignore callback unregister failure on torn-down controls.
            }

            if (restoreVisuals)
            {
                try
                {
                    state.OverlayPanel.Children.Clear();
                    state.OriginalRect.Opacity = 1.0;
                    state.OriginalRect.IsHitTestVisible = true;
                }
                catch
                {
                    // Ignore teardown errors.
                }
            }
        }
        else if (restoreVisuals
            && TryMatchRowStructure(element, out _, out _, out Rectangle? origRect, out StackPanel? overlay)
            && overlay is not null)
        {
            try
            {
                overlay.Children.Clear();
                origRect!.Opacity = 1.0;
                origRect.IsHitTestVisible = true;
            }
            catch
            {
                // Ignore teardown errors.
            }
        }
    }

    private void ClearAllRowHooksOnUiThread(bool restoreVisuals = true)
    {
        if (_rowTapHooks.Count > 0)
        {
            foreach (UIElement key in _rowTapHooks.Keys.ToList())
            {
                DetachRowTapHookOnUiThread(key);
            }
        }

        if (_rowStates.Count == 0) return;

        List<UIElement> keys = _rowStates.Keys.ToList();
        foreach (UIElement key in keys)
        {
            ClearRowHookOnUiThread(key, restoreVisuals);
        }
    }

    private static void RenderSegmentsOnUiThread(
        Rectangle origRect,
        StackPanel overlayPanel,
        IReadOnlyList<DailySessionSlice> slices,
        int hostMinutes)
    {
        overlayPanel.Children.Clear();

        double totalWidth = origRect.Width;
        if (double.IsNaN(totalWidth) || totalWidth <= 0.5 || slices.Count == 0)
        {
            return;
        }

        double barHeight = double.IsNaN(origRect.Height) || origRect.Height <= 0 ? BarHeight : origRect.Height;
        overlayPanel.Width = totalWidth;
        overlayPanel.Height = barHeight;

        double recordedSeconds = 0;
        foreach (DailySessionSlice s in slices)
        {
            recordedSeconds += Math.Max(0, s.Duration.TotalSeconds);
        }

        if (recordedSeconds <= 0)
        {
            return;
        }

        double hostSeconds = Math.Max(0, hostMinutes) * 60.0;
        double remainderSeconds = Math.Max(0, hostSeconds - recordedSeconds);
        bool includeRemainder = remainderSeconds >= RemainderMinSeconds;
        double denominatorSeconds = recordedSeconds + (includeRemainder ? remainderSeconds : 0);

        int segmentCount = slices.Count + (includeRemainder ? 1 : 0);
        double gap = segmentCount > 1 ? DefaultSegmentGap : 0.0;
        if (segmentCount > 1 && gap * (segmentCount - 1) > totalWidth * 0.4)
        {
            gap = Math.Max(0, Math.Floor(totalWidth * 0.4 / (segmentCount - 1)));
        }

        overlayPanel.Spacing = gap;
        double availableWidth = Math.Max(0, totalWidth - gap * (segmentCount - 1));
        if (availableWidth <= 0)
        {
            return;
        }

        var durations = new double[segmentCount];
        for (int i = 0; i < slices.Count; i++)
        {
            durations[i] = Math.Max(0, slices[i].Duration.TotalSeconds);
        }
        if (includeRemainder)
        {
            durations[segmentCount - 1] = remainderSeconds;
        }

        double[] widths = ComputeSegmentWidths(durations, denominatorSeconds, availableWidth);
        Color accentColor = ResolveAccentColor();

        for (int i = 0; i < slices.Count; i++)
        {
            double segWidth = widths[i];
            if (segWidth <= 0) continue;

            DailySessionSlice slice = slices[i];

            var bar = new Border
            {
                Width = segWidth,
                Height = barHeight,
                CornerRadius = new CornerRadius(0),
                Background = new SolidColorBrush(accentColor)
            };

            ToolTipService.SetToolTip(bar, FormatSessionTooltip(slice));
            overlayPanel.Children.Add(bar);
        }

        if (includeRemainder)
        {
            double remWidth = widths[segmentCount - 1];
            if (remWidth > 0)
            {
                var remBar = new Border
                {
                    Width = remWidth,
                    Height = barHeight,
                    CornerRadius = new CornerRadius(0),
                    Background = new SolidColorBrush(accentColor) { Opacity = 0.35 }
                };

                string remTooltip = $"历史/其他汇总 · {FormatDuration(TimeSpan.FromSeconds(remainderSeconds))}";
                ToolTipService.SetToolTip(remBar, remTooltip);
                overlayPanel.Children.Add(remBar);
            }
        }
    }

    private static double[] ComputeSegmentWidths(double[] durations, double totalSeconds, double availableWidth)
    {
        int count = durations.Length;
        var widths = new double[count];
        if (count == 0 || totalSeconds <= 0 || availableWidth <= 0)
        {
            return widths;
        }

        double minBarWidth = availableWidth >= count * 2.0 ? 2.0 : 0.0;
        double distributable = Math.Max(0, availableWidth - minBarWidth * count);
        double used = 0;

        for (int i = 0; i < count; i++)
        {
            double w;
            if (i == count - 1)
            {
                w = Math.Max(0, availableWidth - used);
            }
            else
            {
                w = minBarWidth + distributable * (durations[i] / totalSeconds);
                used += w;
            }
            widths[i] = w;
        }

        return widths;
    }

    private static int ResolveHostDayMinutes(Galgame game, string rawDateText, DateOnly parsedDate)
    {
        if (game.PlayedTime is null || game.PlayedTime.Count == 0)
        {
            return 0;
        }

        if (game.PlayedTime.TryGetValue(rawDateText, out int exactMinutes))
        {
            return exactMinutes;
        }

        int total = 0;
        foreach ((string key, int minutes) in game.PlayedTime)
        {
            if (PlaySessionStore.TryParseHostDate(key) == parsedDate)
            {
                total += minutes;
            }
        }

        return total;
    }

    private static Color ResolveAccentColor()
    {
        try
        {
            if (Application.Current?.Resources is { } resources)
            {
                if (resources.TryGetValue("SystemAccentColor", out object? raw))
                {
                    if (raw is Color color) return color;
                    if (raw is SolidColorBrush brush) return brush.Color;
                }
            }
        }
        catch
        {
            // Fall through to default accent color.
        }

        return FallbackAccentColor;
    }

    private static string FormatSessionTooltip(DailySessionSlice slice)
    {
        string startText = slice.SliceStart.ToString("HH:mm");
        string endText = slice.ContinuesToNextDay && slice.SliceEnd.Hour == 0 && slice.SliceEnd.Minute == 0
            ? "24:00"
            : slice.SliceEnd.ToString("HH:mm");

        string durationText = FormatDuration(slice.Duration);
        string suffix = slice.EndReason switch
        {
            SessionEndReasons.Recovered => "（异常恢复）",
            SessionEndReasons.SleepSplit => "（休眠分段）",
            SessionEndReasons.Manual => "（手动补录）",
            _ => string.Empty
        };

        return $"{startText} ~ {endText} · {durationText}{suffix}";
    }

    private static string FormatDuration(TimeSpan duration)
    {
        int totalMinutes = (int)Math.Round(Math.Max(0, duration.TotalMinutes), MidpointRounding.AwayFromZero);
        if (totalMinutes <= 0)
        {
            return "< 1 分钟";
        }

        int hours = totalMinutes / 60;
        int minutes = totalMinutes % 60;
        if (hours > 0)
        {
            return minutes > 0 ? $"{hours} 小时 {minutes} 分钟" : $"{hours} 小时";
        }

        return $"{minutes} 分钟";
    }

    private static Frame? FindNavigationFrame(UIElement? root)
    {
        if (root is null) return null;

        // First pass: look specifically for Frame named "NavigationFrame".
        Frame? named = FindDescendant<Frame>(root, static f => string.Equals(f.Name, TargetFrameName, StringComparison.Ordinal));
        if (named is not null) return named;

        // Fallback: first Frame inside the shell tree.
        return FindDescendant<Frame>(root, static _ => true);
    }

    private static ItemsRepeater? FindItemsRepeater(UIElement? root)
    {
        return FindDescendant<ItemsRepeater>(root, static _ => true);
    }

    private static T? FindDescendant<T>(DependencyObject? root, Func<T, bool> predicate) where T : DependencyObject
    {
        if (root is null) return null;

        var queue = new Queue<DependencyObject>();
        var visited = new HashSet<DependencyObject>();
        queue.Enqueue(root);
        visited.Add(root);

        while (queue.Count > 0)
        {
            DependencyObject current = queue.Dequeue();
            if (current is T match && predicate(match))
            {
                return match;
            }

            // Enqueue visual children (when loaded).
            try
            {
                int visualCount = VisualTreeHelper.GetChildrenCount(current);
                for (int i = 0; i < visualCount; i++)
                {
                    DependencyObject child = VisualTreeHelper.GetChild(current, i);
                    if (visited.Add(child))
                    {
                        queue.Enqueue(child);
                    }
                }
            }
            catch
            {
                // Ignore if element is not in visual tree yet.
            }

            // Enqueue logical children (works before VisualTree is realized, e.g., inside Frame.Navigated).
            foreach (DependencyObject logical in EnumerateLogicalChildren(current))
            {
                if (visited.Add(logical))
                {
                    queue.Enqueue(logical);
                }
            }
        }

        return null;
    }

    private static IEnumerable<DependencyObject> EnumerateLogicalChildren(DependencyObject parent)
    {
        switch (parent)
        {
            case Panel panel:
                foreach (UIElement child in panel.Children)
                {
                    yield return child;
                }
                break;
            case NavigationView navView when navView.Content is DependencyObject navContent:
                yield return navContent;
                break;
            case ScrollViewer scrollViewer when scrollViewer.Content is DependencyObject scrollContent:
                yield return scrollContent;
                break;
            case Border border when border.Child is not null:
                yield return border.Child;
                break;
            case ContentControl contentControl when contentControl.Content is DependencyObject contentObj:
                yield return contentObj;
                break;
            case UserControl userControl when userControl.Content is not null:
                yield return userControl.Content;
                break;
        }
    }

    private Window? SafeGetMainWindow()
    {
        try
        {
            return _hostApi.GetMainWindow();
        }
        catch
        {
            return null;
        }
    }

    private void SafeInvokeOnMainThread(Action action)
    {
        try
        {
            _hostApi.InvokeOnMainThread(action);
        }
        catch
        {
            // Ignore dispatch failures during app shutdown.
        }
    }
}
