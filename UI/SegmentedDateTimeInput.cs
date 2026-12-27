using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace PotatoVN.PlaySessions.UI;

/// <summary>
/// Compact WinUI-native segmented date-time input (YYYY/MM/DD HH:mm) with click-to-select pill,
/// direct numeric typing, arrow/wheel stepping, and a subtle calendar flyout trigger.
/// </summary>
internal sealed class SegmentedDateTimeInput : UserControl
{
    private enum SegmentKind
    {
        Year = 0,
        Month = 1,
        Day = 2,
        Hour = 3,
        Minute = 4
    }

    private sealed class SegmentSlot
    {
        public required SegmentKind Kind { get; init; }
        public required int Digits { get; init; }
        public required ContentControl Host { get; init; }
        public required Border Pill { get; init; }
        public required TextBlock Label { get; init; }
    }

    private readonly Border _outerBorder;
    private readonly SegmentSlot[] _segments;
    private readonly DatePickerFlyout _datePickerFlyout;

    private int _year;
    private int _month;
    private int _day;
    private int _hour;
    private int _minute;

    private int _focusedIndex = -1;
    private string _typingBuffer = string.Empty;

    public bool FocusFirstSegment() => _segments[0].Host.Focus(FocusState.Programmatic);

    public SegmentedDateTimeInput()
    {
        DateTime now = DateTime.Now;
        _year = now.Year;
        _month = now.Month;
        _day = now.Day;
        _hour = now.Hour;
        _minute = now.Minute;

        _segments =
        [
            CreateSegment(SegmentKind.Year, 4),
            CreateSegment(SegmentKind.Month, 2),
            CreateSegment(SegmentKind.Day, 2),
            CreateSegment(SegmentKind.Hour, 2),
            CreateSegment(SegmentKind.Minute, 2)
        ];

        var segmentsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        segmentsRow.Children.Add(_segments[0].Host);
        segmentsRow.Children.Add(CreateSeparator("/"));
        segmentsRow.Children.Add(_segments[1].Host);
        segmentsRow.Children.Add(CreateSeparator("/"));
        segmentsRow.Children.Add(_segments[2].Host);
        segmentsRow.Children.Add(new Border { Width = 7 });
        segmentsRow.Children.Add(_segments[3].Host);
        segmentsRow.Children.Add(CreateSeparator(":"));
        segmentsRow.Children.Add(_segments[4].Host);

        _datePickerFlyout = new DatePickerFlyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedRight
        };
        _datePickerFlyout.Opening += (_, _) => SyncDatePickerFlyout();
        _datePickerFlyout.DatePicked += OnDatePickerFlyoutPicked;

        var calendarButton = new Button
        {
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.75,
            Content = new FontIcon
            {
                Glyph = "\uE787",
                FontSize = 14
            },
            Flyout = _datePickerFlyout
        };
        ToolTipService.SetToolTip(calendarButton, "选择日期");

        var spacer = new Border
        {
            Background = new SolidColorBrush(Colors.Transparent)
        };
        spacer.PointerPressed += (_, e) =>
        {
            _segments[0].Host.Focus(FocusState.Pointer);
            e.Handled = true;
        };

        var layoutGrid = new Grid();
        layoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(segmentsRow, 0);
        Grid.SetColumn(spacer, 1);
        Grid.SetColumn(calendarButton, 2);

        layoutGrid.Children.Add(segmentsRow);
        layoutGrid.Children.Add(spacer);
        layoutGrid.Children.Add(calendarButton);

        _outerBorder = new Border
        {
            Height = 34,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 0, 4, 0),
            Background = ResolveThemeBrush("TextControlBackground", Color.FromArgb(18, 255, 255, 255)),
            BorderBrush = ResolveThemeBrush("TextControlBorderBrush", Color.FromArgb(55, 255, 255, 255)),
            Child = layoutGrid
        };

        Content = _outerBorder;
        RefreshAllLabels();
    }

    public DateTimeOffset Value
    {
        get
        {
            CommitPendingBuffer();
            int safeDay = Math.Clamp(_day, 1, DateTime.DaysInMonth(_year, _month));
            var localDt = new DateTime(_year, _month, safeDay, _hour, _minute, 0, DateTimeKind.Local);
            return new DateTimeOffset(localDt);
        }
        set
        {
            DateTimeOffset local = value.ToLocalTime();
            _year = Math.Clamp(local.Year, 1970, 2099);
            _month = Math.Clamp(local.Month, 1, 12);
            _day = Math.Clamp(local.Day, 1, DateTime.DaysInMonth(_year, _month));
            _hour = Math.Clamp(local.Hour, 0, 23);
            _minute = Math.Clamp(local.Minute, 0, 59);
            _typingBuffer = string.Empty;
            RefreshAllLabels();
        }
    }

    private SegmentSlot CreateSegment(SegmentKind kind, int digits)
    {
        var label = new TextBlock
        {
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var pill = new Border
        {
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(1, 1, 1, 1),
            Background = new SolidColorBrush(Colors.Transparent),
            Child = label
        };

        var host = new ContentControl
        {
            IsTabStop = true,
            UseSystemFocusVisuals = false,
            VerticalAlignment = VerticalAlignment.Center,
            Content = pill
        };

        var slot = new SegmentSlot
        {
            Kind = kind,
            Digits = digits,
            Host = host,
            Pill = pill,
            Label = label
        };

        int index = (int)kind;

        host.PointerEntered += (_, _) =>
        {
            if (_focusedIndex != index)
            {
                pill.Background = ResolveThemeBrush("SubtleFillColorSecondaryBrush", Color.FromArgb(24, 255, 255, 255));
            }
        };

        host.PointerExited += (_, _) =>
        {
            if (_focusedIndex != index)
            {
                pill.Background = new SolidColorBrush(Colors.Transparent);
            }
        };

        host.PointerPressed += (_, e) =>
        {
            host.Focus(FocusState.Pointer);
            e.Handled = true;
        };

        host.PointerWheelChanged += (_, e) =>
        {
            if (_focusedIndex != index) return;
            int delta = e.GetCurrentPoint(host).Properties.MouseWheelDelta;
            if (delta != 0)
            {
                StepSegment(index, delta > 0 ? 1 : -1);
                e.Handled = true;
            }
        };

        host.GotFocus += (_, _) =>
        {
            if (_focusedIndex >= 0 && _focusedIndex != index)
            {
                CommitPendingBuffer();
            }

            _focusedIndex = index;
            _typingBuffer = string.Empty;
            UpdateVisualStates();
        };

        host.LostFocus += (_, _) =>
        {
            if (_focusedIndex == index)
            {
                CommitPendingBuffer();
                _focusedIndex = -1;
                UpdateVisualStates();
            }
        };

        host.KeyDown += (_, e) => HandleSegmentKeyDown(index, e);

        return slot;
    }

    private void HandleSegmentKeyDown(int index, KeyRoutedEventArgs e)
    {
        if (IsModifierDown(VirtualKey.Control) || IsModifierDown(VirtualKey.Menu))
        {
            return;
        }

        if (TryGetDigit(e.Key, out char digit))
        {
            HandleDigitInput(index, digit);
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.Up:
                StepSegment(index, 1);
                e.Handled = true;
                break;

            case VirtualKey.Down:
                StepSegment(index, -1);
                e.Handled = true;
                break;

            case VirtualKey.Left:
                if (index > 0)
                {
                    CommitPendingBuffer();
                    _segments[index - 1].Host.Focus(FocusState.Keyboard);
                }
                e.Handled = true;
                break;

            case VirtualKey.Right:
                if (index < _segments.Length - 1)
                {
                    CommitPendingBuffer();
                    _segments[index + 1].Host.Focus(FocusState.Keyboard);
                }
                e.Handled = true;
                break;

            case VirtualKey.Back:
            case VirtualKey.Delete:
                if (_typingBuffer.Length > 1)
                {
                    _typingBuffer = _typingBuffer[..^1];
                }
                else
                {
                    _typingBuffer = "0";
                }
                DisplayBufferPreview(index);
                e.Handled = true;
                break;
        }
    }

    private void HandleDigitInput(int index, char digit)
    {
        SegmentSlot slot = _segments[index];

        if (_typingBuffer == "0" || _typingBuffer.Length >= slot.Digits)
        {
            _typingBuffer = digit.ToString();
        }
        else
        {
            _typingBuffer += digit;
        }

        bool shouldAutoCommit = slot.Kind switch
        {
            SegmentKind.Year => _typingBuffer.Length >= 4,
            SegmentKind.Month => _typingBuffer.Length >= 2 || (_typingBuffer.Length == 1 && digit > '1'),
            SegmentKind.Day => _typingBuffer.Length >= 2 || (_typingBuffer.Length == 1 && digit > '3'),
            SegmentKind.Hour => _typingBuffer.Length >= 2 || (_typingBuffer.Length == 1 && digit > '2'),
            SegmentKind.Minute => _typingBuffer.Length >= 2 || (_typingBuffer.Length == 1 && digit > '5'),
            _ => false
        };

        if (shouldAutoCommit)
        {
            CommitPendingBuffer();
            if (index < _segments.Length - 1)
            {
                _segments[index + 1].Host.Focus(FocusState.Keyboard);
            }
        }
        else
        {
            DisplayBufferPreview(index);
        }
    }

    private void DisplayBufferPreview(int index)
    {
        SegmentSlot slot = _segments[index];
        if (int.TryParse(_typingBuffer, out int val))
        {
            slot.Label.Text = val.ToString(slot.Digits == 4 ? "D4" : "D2");
        }
    }

    private void CommitPendingBuffer()
    {
        if (_focusedIndex < 0 || string.IsNullOrEmpty(_typingBuffer))
        {
            return;
        }

        if (int.TryParse(_typingBuffer, out int parsed))
        {
            switch ((SegmentKind)_focusedIndex)
            {
                case SegmentKind.Year:
                    if (parsed is >= 1970 and <= 2099)
                    {
                        _year = parsed;
                    }
                    else if (parsed is >= 0 and <= 99)
                    {
                        _year = 2000 + parsed;
                    }
                    else
                    {
                        _year = Math.Clamp(parsed, 1970, 2099);
                    }
                    ClampDayToMonth();
                    break;

                case SegmentKind.Month:
                    _month = Math.Clamp(parsed, 1, 12);
                    ClampDayToMonth();
                    break;

                case SegmentKind.Day:
                    _day = Math.Clamp(parsed, 1, DateTime.DaysInMonth(_year, _month));
                    break;

                case SegmentKind.Hour:
                    _hour = Math.Clamp(parsed, 0, 23);
                    break;

                case SegmentKind.Minute:
                    _minute = Math.Clamp(parsed, 0, 59);
                    break;
            }
        }

        _typingBuffer = string.Empty;
        RefreshAllLabels();
    }

    private void StepSegment(int index, int delta)
    {
        CommitPendingBuffer();

        switch ((SegmentKind)index)
        {
            case SegmentKind.Year:
                _year = Math.Clamp(_year + delta, 1970, 2099);
                ClampDayToMonth();
                break;

            case SegmentKind.Month:
                _month = ((_month - 1 + delta) % 12 + 12) % 12 + 1;
                ClampDayToMonth();
                break;

            case SegmentKind.Day:
                int daysInMonth = DateTime.DaysInMonth(_year, _month);
                _day = ((_day - 1 + delta) % daysInMonth + daysInMonth) % daysInMonth + 1;
                break;

            case SegmentKind.Hour:
                _hour = ((_hour + delta) % 24 + 24) % 24;
                break;

            case SegmentKind.Minute:
                _minute = ((_minute + delta) % 60 + 60) % 60;
                break;
        }

        RefreshAllLabels();
    }

    private void ClampDayToMonth()
    {
        int maxDay = DateTime.DaysInMonth(_year, _month);
        if (_day > maxDay)
        {
            _day = maxDay;
        }
    }

    private void SyncDatePickerFlyout()
    {
        CommitPendingBuffer();
        int safeDay = Math.Clamp(_day, 1, DateTime.DaysInMonth(_year, _month));
        _datePickerFlyout.Date = new DateTimeOffset(new DateTime(_year, _month, safeDay, 0, 0, 0, DateTimeKind.Local));
    }

    private void OnDatePickerFlyoutPicked(DatePickerFlyout sender, DatePickedEventArgs args)
    {
        DateTimeOffset picked = args.NewDate.ToLocalTime();
        _year = Math.Clamp(picked.Year, 1970, 2099);
        _month = picked.Month;
        _day = picked.Day;
        _typingBuffer = string.Empty;
        RefreshAllLabels();
    }

    private void RefreshAllLabels()
    {
        _segments[0].Label.Text = _year.ToString("D4");
        _segments[1].Label.Text = _month.ToString("D2");
        _segments[2].Label.Text = _day.ToString("D2");
        _segments[3].Label.Text = _hour.ToString("D2");
        _segments[4].Label.Text = _minute.ToString("D2");
    }

    private void UpdateVisualStates()
    {
        Brush accentBrush = ResolveThemeBrush("SystemControlHighlightAccentBrush", Color.FromArgb(255, 0, 120, 215));
        Brush defaultFg = ResolveThemeBrush("TextControlForeground", Colors.White);
        Brush selectedFg = new SolidColorBrush(Colors.White);

        for (int i = 0; i < _segments.Length; i++)
        {
            bool active = i == _focusedIndex;
            _segments[i].Pill.Background = active ? accentBrush : new SolidColorBrush(Colors.Transparent);
            _segments[i].Label.Foreground = active ? selectedFg : defaultFg;
        }

        _outerBorder.BorderBrush = _focusedIndex >= 0
            ? accentBrush
            : ResolveThemeBrush("TextControlBorderBrush", Color.FromArgb(55, 255, 255, 255));
    }

    private static TextBlock CreateSeparator(string text)
    {
        return new TextBlock
        {
            Text = text,
            FontSize = 14,
            Opacity = 0.55,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private static bool TryGetDigit(VirtualKey key, out char digit)
    {
        if (key is >= VirtualKey.Number0 and <= VirtualKey.Number9)
        {
            digit = (char)('0' + (key - VirtualKey.Number0));
            return true;
        }

        if (key is >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9)
        {
            digit = (char)('0' + (key - VirtualKey.NumberPad0));
            return true;
        }

        digit = '\0';
        return false;
    }

    private static bool IsModifierDown(VirtualKey key)
    {
        return (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;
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
