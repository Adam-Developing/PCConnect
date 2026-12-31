using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using PCConnect.Companion.ViewModels;

namespace PCConnect.Companion.Views;

public partial class MainWindow : Window
{
    private ItemsControl? _calendarDrag;
    private CompanionPage _lastPage = CompanionPage.ThisPc;
    private CalendarViewMode _lastCalendarViewMode = CalendarViewMode.Days;
    private DateOnly? _lastViewMonth;
    private PCConnect.Companion.Services.CompanionSettings? _settings;
    private ShellViewModel? _subscribedShell;
    private RemindersScrollAnchorSnapshot? _pendingScrollAnchor;
    private bool _isAdjustingRemindersScroll;
    private readonly Dictionary<ScrollViewer, SmoothScrollState> _smoothScrollStates = [];
    private bool _isSmoothScrollHooked;
    private long _lastRenderTimestamp;

    private sealed class SmoothScrollState
    {
        public double CurrentOffset { get; set; }
        public double TargetOffset { get; set; }
        public double LastAppliedOffset { get; set; }
    }

    private sealed record RemindersScrollAnchorSnapshot(
        bool HadNoRows,
        bool WasOffsetZero,
        string? PrimaryKey,
        double PrimaryViewportY,
        string? FallbackKey,
        double FallbackViewportY);

    public MainWindow()
    {
        if (Application.Current is null)
        {
            _ = System.IO.Packaging.PackUriHelper.UriSchemePack;
            Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/PCConnect.Companion;component/Resources/Theme.xaml", UriKind.Absolute),
            });
        }

        InitializeComponent();

        DataContextChanged += (_, _) =>
        {
            if (_subscribedShell is not null)
            {
                _subscribedShell.Reminders.BeforeRowsChanged -= OnBeforeRemindersRowsChanged;
                _subscribedShell.Reminders.AfterRowsChanged -= OnAfterRemindersRowsChanged;
                _subscribedShell.Reminders.EditStarted -= OnReminderEditStarted;
                _subscribedShell.EventDetailOpenRequested -= OpenEventDetailModal;
                _subscribedShell.EventDetailCloseRequested -= CloseEventDetailModal;
                _subscribedShell.PropertyChanged -= OnShellPropertyChanged;
                _subscribedShell.Reminders.PropertyChanged -= OnRemindersPropertyChanged;
                _subscribedShell.Devices.PropertyChanged -= OnDevicesPropertyChanged;
                _subscribedShell = null;
            }

            if (DataContext is ShellViewModel shell)
            {
                _subscribedShell = shell;
                // The step-up prompt is a window, so the view owns it; the view
                // model only knows that something must confirm (ADR-0011).
                shell.Devices.RequestStepUpPassword = RequestStepUpPasswordAsync;
                shell.Reminders.RequestReopenChoice = RequestReopenChoiceAsync;
                shell.Reminders.BeforeRowsChanged += OnBeforeRemindersRowsChanged;
                shell.Reminders.AfterRowsChanged += OnAfterRemindersRowsChanged;
                shell.Reminders.EditStarted += OnReminderEditStarted;
                shell.EventDetailOpenRequested += OpenEventDetailModal;
                shell.EventDetailCloseRequested += CloseEventDetailModal;

                shell.PropertyChanged += OnShellPropertyChanged;
                shell.Reminders.PropertyChanged += OnRemindersPropertyChanged;
                shell.Devices.PropertyChanged += OnDevicesPropertyChanged;
                _lastPage = shell.Page;
                _lastCalendarViewMode = shell.Reminders.ViewMode;
                _lastViewMonth = shell.Reminders.ViewMonth;

                if (shell.Devices.IsLogOpen)
                {
                    OpenDeviceActivityModal();
                }
            }
        };

        Loaded += (_, _) =>
        {
            if (DataContext is ShellViewModel shell)
            {
                UpdateNavPill(shell.Page, animate: false);
            }
        };

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && DataContext is ShellViewModel shell)
            {
                UpdateNavPill(shell.Page, animate: false);
            }
            else if (!IsVisible)
            {
                CancelAllSmoothScrolls();
            }
        };

        Closed += (_, _) => CancelAllSmoothScrolls();

        PreviewKeyDown += (_, e) =>
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (HandlePreviewKey(key, Keyboard.Modifiers, Keyboard.FocusedElement))
            {
                e.Handled = true;
            }
        };

        Activated += (_, _) =>
        {
            if (DataContext is ShellViewModel shell)
            {
                shell.WarmSession();
            }
        };

        Deactivated += (_, _) =>
        {
            EndCalendarDrag();
            if (DataContext is ShellViewModel { IsAccountMenuOpen: true } shell)
            {
                shell.IsAccountMenuOpen = false;
            }
        };

        PreviewMouseDown += OnWindowPreviewMouseDown;
        PreviewMouseWheel += OnWindowPreviewMouseWheel;
    }

    private void OnReminderEditStarted()
    {
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            if (NewBodyBox is { IsVisible: true })
            {
                NewBodyBox.Focus();
                NewBodyBox.CaretIndex = NewBodyBox.Text.Length;
            }
        });
    }

    private void OnOccurrenceEditBoxIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox { IsVisible: true } tb)
        {
            _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
            {
                if (tb.IsVisible)
                {
                    tb.Focus();
                    tb.CaretIndex = tb.Text.Length;
                }
            });
        }
    }

    internal bool HandlePreviewKey(Key key, ModifierKeys modifiers, object? focusedElement)
    {
        if (DataContext is not ShellViewModel shell)
        {
            return false;
        }

        if (key == Key.Z &&
            modifiers == ModifierKeys.Control &&
            focusedElement is not TextBoxBase and not System.Windows.Controls.PasswordBox &&
            shell.IsSignedIn &&
            shell.Reminders.CanUndo)
        {
            shell.Reminders.UndoCommand.Execute(null);
            return true;
        }

        if (key == Key.Return && modifiers == ModifierKeys.Control)
        {
            if (!shell.IsSignedIn)
            {
                FlushFocusedTextBoxBinding(EmailBox);
                SignIn();
                return true;
            }

            if (shell.IsUpdatePromptOpen || shell.Devices.IsLogOpen)
            {
                return true;
            }

            if (EventDetailOverlay.Visibility == Visibility.Visible && !_isEventDetailClosing)
            {
                if (shell.ActiveEventDetail?.Occurrences.FirstOrDefault(static o => o.IsEditing) is { } editingOcc)
                {
                    FlushFocusedTextBoxBinding(focusedElement);
                    shell.SaveEditOccurrenceCommand.Execute(editingOcc);
                }

                return true;
            }

            if (shell.Page == CompanionPage.Reminders)
            {
                if (ReferenceEquals(focusedElement, ReminderSearchBox) &&
                    !shell.Reminders.IsEditing &&
                    string.IsNullOrWhiteSpace(shell.Reminders.NewBody))
                {
                    return true;
                }

                CommitReminderEditorInputs(focusedElement);
                if (!shell.Reminders.IsBusy && shell.Reminders.AddCommand.CanExecute(null))
                {
                    shell.Reminders.AddCommand.Execute(null);
                }

                return true;
            }

            if (shell.Page == CompanionPage.OtherPcs)
            {
                FlushFocusedTextBoxBinding(focusedElement);
                if (shell.Devices.IsRenameChanged && shell.Devices.RenameCommand.CanExecute(null))
                {
                    shell.Devices.RenameCommand.Execute(null);
                }

                return true;
            }

            if (shell.Page == CompanionPage.Settings)
            {
                FlushFocusedTextBoxBinding(focusedElement);
                if (shell.AppSettings.IsPcNameChanged && shell.AppSettings.RenameThisPcCommand.CanExecute(null))
                {
                    shell.AppSettings.RenameThisPcCommand.Execute(null);
                }

                return true;
            }

            // Always swallow Ctrl+Enter so ButtonBase.OnKeyDown never triggers an arbitrary focused button.
            return true;
        }

        if (key == Key.Return && modifiers == ModifierKeys.None)
        {
            if (!shell.IsSignedIn && ReferenceEquals(focusedElement, EmailBox))
            {
                FlushFocusedTextBoxBinding(EmailBox);
                var currentPassword = _isPasswordRevealed ? PasswordRevealBox.Text : PasswordBox.Password;
                if (string.IsNullOrEmpty(currentPassword))
                {
                    if (_isPasswordRevealed)
                    {
                        PasswordRevealBox.Focus();
                    }
                    else
                    {
                        PasswordBox.Focus();
                    }
                }
                else
                {
                    SignIn();
                }

                return true;
            }

            if (EventDetailOverlay.Visibility == Visibility.Visible &&
                !_isEventDetailClosing &&
                focusedElement is TextBox { DataContext: OccurrenceItemViewModel { IsEditing: true } occ } occTb)
            {
                FlushFocusedTextBoxBinding(occTb);
                shell.SaveEditOccurrenceCommand.Execute(occ);
                return true;
            }

            return false;
        }

        if (key == Key.Escape && modifiers == ModifierKeys.None)
        {
            if (shell.IsUpdatePromptOpen && !shell.IsDownloadingUpdate)
            {
                shell.DismissUpdateBannerCommand.Execute(null);
                return true;
            }

            if (EventDetailOverlay.Visibility == Visibility.Visible && !_isEventDetailClosing)
            {
                if (shell.ActiveEventDetail?.Occurrences.FirstOrDefault(static o => o.IsEditing) is { } editingOcc)
                {
                    shell.CancelEditOccurrenceCommand.Execute(editingOcc);
                }
                else
                {
                    CloseEventDetailModal();
                }

                return true;
            }

            if (shell.Devices.IsLogOpen && !_isDeviceActivityClosing)
            {
                shell.Devices.CloseLogCommand.Execute(null);
                return true;
            }

            if (shell.IsAccountMenuOpen)
            {
                shell.IsAccountMenuOpen = false;
                return true;
            }

            if (shell.Page == CompanionPage.Reminders)
            {
                EndCalendarDrag();
                if (shell.Reminders.IsEditing && IsElementOrChildOf(focusedElement as DependencyObject, ReminderEditorCard))
                {
                    shell.Reminders.CancelEditCommand.Execute(null);
                }
                else if (shell.Reminders.HasSearchQuery)
                {
                    shell.Reminders.ClearSearchCommand.Execute(null);
                }
                else if (shell.Reminders.IsSelectionMode || shell.Reminders.HasCheckedRows)
                {
                    shell.Reminders.ExitSelectionModeCommand.Execute(null);
                }
                else if (shell.Reminders.HasSelection)
                {
                    shell.Reminders.ClearSelectionCommand.Execute(null);
                }
                else if (shell.Reminders.IsEditing)
                {
                    shell.Reminders.CancelEditCommand.Execute(null);
                }

                return true;
            }
        }

        return false;
    }

    private void CommitReminderEditorInputs(object? focusedElement)
    {
        if (ReminderEditorCard is not null)
        {
            foreach (var datePicker in FindVisualChildren<DatePickerBox>(ReminderEditorCard))
            {
                datePicker.CommitPendingInput();
            }

            foreach (var timePicker in FindVisualChildren<TimePickerBox>(ReminderEditorCard))
            {
                timePicker.CommitPendingInput();
            }
        }

        FlushFocusedTextBoxBinding(focusedElement);
        FlushFocusedTextBoxBinding(NewBodyBox);
    }

    private static void FlushFocusedTextBoxBinding(object? element)
    {
        if (element is TextBox tb)
        {
            tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        }
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var nested in FindVisualChildren<T>(child))
            {
                yield return nested;
            }
        }
    }

    private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is ShellViewModel { IsAccountMenuOpen: true } shell)
        {
            var source = e.OriginalSource as DependencyObject;
            if (IsElementOrChildOf(source, AccountPopupCard))
            {
                return;
            }

            shell.IsAccountMenuOpen = false;
            if (IsElementOrChildOf(source, AccountButton))
            {
                e.Handled = true;
            }
        }
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.Page) && DataContext is ShellViewModel shell)
        {
            var oldPage = _lastPage;
            var newPage = shell.Page;
            if (oldPage != newPage)
            {
                _lastPage = newPage;
                OnPageChanged(oldPage, newPage);
            }
        }
        else if (e.PropertyName == nameof(ShellViewModel.IsAccountMenuOpen) && DataContext is ShellViewModel shellMenu)
        {
            if (shellMenu.IsAccountMenuOpen)
            {
                OpenAccountMenu();
            }
            else
            {
                CloseAccountMenu();
            }
        }
        else if (e.PropertyName == nameof(ShellViewModel.IsEventDetailOpen) && DataContext is ShellViewModel shellDetail)
        {
            if (shellDetail.IsEventDetailOpen)
            {
                OpenEventDetailModal();
            }
            else
            {
                CloseEventDetailModal();
            }
        }
    }

    private void OnPageChanged(CompanionPage oldPage, CompanionPage newPage)
    {
        UpdateNavPill(newPage, animate: true);

        Grid? targetGrid = newPage switch
        {
            CompanionPage.ThisPc => ThisPcPageGrid,
            CompanionPage.OtherPcs => OtherPcsPageGrid,
            CompanionPage.Reminders => RemindersPageGrid,
            CompanionPage.Settings => SettingsPageGrid,
            _ => null
        };

        if (targetGrid == null) return;

        // Directional spatial continuity:
        // Moving downward in sidebar: incoming page slides up from below (+24 -> 0).
        // Moving upward in sidebar: incoming page slides down from above (-24 -> 0).
        double startY = (newPage > oldPage) ? 24 : -24;

        if (targetGrid.RenderTransform is not TranslateTransform { IsFrozen: false } tt)
        {
            tt = new TranslateTransform();
            targetGrid.RenderTransform = tt;
        }

        var slide = new DoubleAnimation(startY, 0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        tt.BeginAnimation(TranslateTransform.YProperty, slide);
        targetGrid.BeginAnimation(OpacityProperty, fade);
    }

    private void UpdateNavPill(CompanionPage page, bool animate)
    {
        if (NavHighlightPill == null || NavHighlightTransform == null || NavContainer == null) return;

        RadioButton? targetButton = page switch
        {
            CompanionPage.ThisPc => NavThisPc,
            CompanionPage.OtherPcs => NavOtherPcs,
            CompanionPage.Reminders => NavReminders,
            CompanionPage.Settings => NavSettings,
            _ => NavThisPc
        };

        if (targetButton == null) return;

        NavContainer.UpdateLayout();
        double targetY;
        try
        {
            var transform = targetButton.TransformToVisual(NavContainer);
            targetY = transform.Transform(new Point(0, 0)).Y;
        }
        catch
        {
            targetY = (int)page * 42.0;
        }

        if (!animate)
        {
            NavHighlightTransform.Y = targetY;
            NavHighlightPill.Opacity = 1;
            return;
        }

        var moveAnim = new DoubleAnimation(targetY, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
        };
        NavHighlightTransform.BeginAnimation(TranslateTransform.YProperty, moveAnim);

        if (NavHighlightPill.Opacity < 1)
        {
            var fadeIn = new DoubleAnimation(1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            NavHighlightPill.BeginAnimation(OpacityProperty, fadeIn);
        }
    }

    private void OnRemindersPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (DataContext is not ShellViewModel shell) return;

        if (e.PropertyName == nameof(RemindersViewModel.ViewMode))
        {
            var oldMode = _lastCalendarViewMode;
            var newMode = shell.Reminders.ViewMode;
            if (oldMode != newMode)
            {
                _lastCalendarViewMode = newMode;
                OnCalendarViewModeChanged(oldMode, newMode);
            }
        }
        else if (e.PropertyName == nameof(RemindersViewModel.ViewMonth))
        {
            var currentMonth = shell.Reminders.ViewMonth;
            if (_lastViewMonth.HasValue && _lastViewMonth.Value != currentMonth)
            {
                OnMonthNavigationChanged(_lastViewMonth.Value, currentMonth);
            }
            _lastViewMonth = currentMonth;
        }
        else if (e.PropertyName == nameof(RemindersViewModel.IsRefreshing))
        {
            AnimateRefresh(shell.Reminders.IsRefreshing);
        }
    }

    private void AnimateRefresh(bool isRefreshing)
    {
        if (RefreshRotateTransform == null) return;

        if (isRefreshing)
        {
            var anim = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(650))
            {
                RepeatBehavior = RepeatBehavior.Forever
            };
            RefreshRotateTransform.BeginAnimation(RotateTransform.AngleProperty, anim);
        }
        else
        {
            RefreshRotateTransform.BeginAnimation(RotateTransform.AngleProperty, null);
            RefreshRotateTransform.Angle = 0;
        }
    }

    private void OnCalendarViewModeChanged(CalendarViewMode oldMode, CalendarViewMode newMode)
    {
        // Opening menu: Days -> Months, or Months -> Years (comes from middle small and expands outwards)
        if (oldMode == CalendarViewMode.Days && newMode == CalendarViewMode.Months)
        {
            AnimateOpenMenu(CalendarDaysPanel, CalendarMonthsPanel, MonthsScale);
        }
        else if (oldMode == CalendarViewMode.Months && newMode == CalendarViewMode.Years)
        {
            AnimateOpenMenu(CalendarMonthsPanel, CalendarYearsPanel, YearsScale);
        }
        // Closing menu: Years -> Months, or Months/Years -> Days (shrinks smaller into the middle as it closes)
        else if (oldMode == CalendarViewMode.Years && newMode == CalendarViewMode.Months)
        {
            AnimateCloseMenu(CalendarYearsPanel, YearsScale, CalendarMonthsPanel, MonthsScale);
        }
        else if ((oldMode == CalendarViewMode.Months || oldMode == CalendarViewMode.Years) && newMode == CalendarViewMode.Days)
        {
            var outgoing = (oldMode == CalendarViewMode.Years) ? CalendarYearsPanel : CalendarMonthsPanel;
            var outgoingScale = (oldMode == CalendarViewMode.Years) ? YearsScale : MonthsScale;
            AnimateCloseMenu(outgoing, outgoingScale, CalendarDaysPanel, DaysScale);
        }
    }

    private static void AnimateOpenMenu(FrameworkElement outgoing, FrameworkElement incoming, ScaleTransform incomingScale)
    {
        outgoing.Visibility = Visibility.Collapsed;
        incoming.Visibility = Visibility.Visible;

        var scaleAnim = new DoubleAnimation(0.82, 1.0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var fadeAnim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        incomingScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        incomingScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
        incoming.BeginAnimation(OpacityProperty, fadeAnim);
    }

    private static void AnimateCloseMenu(FrameworkElement outgoing, ScaleTransform outgoingScale, FrameworkElement incoming, ScaleTransform incomingScale)
    {
        incoming.Visibility = Visibility.Visible;

        var incomingScaleAnim = new DoubleAnimation(1.05, 1.0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var incomingFadeAnim = new DoubleAnimation(0.2, 1.0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        incomingScale.BeginAnimation(ScaleTransform.ScaleXProperty, incomingScaleAnim);
        incomingScale.BeginAnimation(ScaleTransform.ScaleYProperty, incomingScaleAnim);
        incoming.BeginAnimation(OpacityProperty, incomingFadeAnim);

        // Menu being closed shrinks smaller into center: 1.0 -> 0.82
        var scaleShrink = new DoubleAnimation(1.0, 0.82, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        var fadeOut = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        fadeOut.Completed += (_, _) =>
        {
            outgoing.Visibility = Visibility.Collapsed;
            outgoingScale.ScaleX = 1.0;
            outgoingScale.ScaleY = 1.0;
            outgoing.Opacity = 1.0;
        };
        outgoingScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleShrink);
        outgoingScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleShrink);
        outgoing.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void OnMonthNavigationChanged(DateOnly oldMonth, DateOnly newMonth)
    {
        if (DaysSlideTransform == null || DaysGridContainer == null) return;

        // Moving forward to next month: slides in from right (+32 -> 0).
        // Moving backward to previous month: slides in from left (-32 -> 0).
        double startX = (newMonth > oldMonth) ? 32 : -32;

        var slide = new DoubleAnimation(startX, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var fade = new DoubleAnimation(0.35, 1.0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        DaysSlideTransform.BeginAnimation(TranslateTransform.XProperty, slide);
        DaysGridContainer.BeginAnimation(OpacityProperty, fade);
    }

    private static Button? CalendarDayAt(ItemsControl calendar, Point position)
    {
        var hit = ResolveVisualSource(calendar.InputHitTest(position) as DependencyObject);
        while (hit is not null && hit != calendar)
        {
            if (hit is Button { DataContext: DayCell } button)
            {
                return button;
            }

            hit = VisualTreeHelper.GetParent(hit);
        }

        return null;
    }

    private void OnCalendarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ItemsControl { DataContext: RemindersViewModel reminders } calendar ||
            CalendarDayAt(calendar, e.GetPosition(calendar)) is not { DataContext: DayCell day } button)
        {
            return;
        }

        EndCalendarDrag();
        button.Focus();
        reminders.BeginDaySelection(day.Date,
            Keyboard.Modifiers.HasFlag(ModifierKeys.Shift),
            Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
        _calendarDrag = calendar;
        if (!calendar.CaptureMouse())
        {
            EndCalendarDrag();
        }

        e.Handled = true;
    }

    private void OnCalendarMouseMove(object sender, MouseEventArgs e)
    {
        if (_calendarDrag is not { DataContext: RemindersViewModel reminders } calendar)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndCalendarDrag();
        }
        else if (CalendarDayAt(calendar, e.GetPosition(calendar)) is { DataContext: DayCell day })
        {
            reminders.ExtendDaySelection(day.Date);
        }

        e.Handled = true;
    }

    private void OnCalendarMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_calendarDrag is { DataContext: RemindersViewModel reminders } calendar)
        {
            if (CalendarDayAt(calendar, e.GetPosition(calendar)) is { DataContext: DayCell day })
            {
                reminders.ExtendDaySelection(day.Date);
            }

            EndCalendarDrag();
            e.Handled = true;
        }
    }

    private void OnCalendarLostMouseCapture(object sender, MouseEventArgs e) => EndCalendarDrag();

    private void EndCalendarDrag()
    {
        var calendar = _calendarDrag;
        _calendarDrag = null;
        (calendar?.DataContext as RemindersViewModel)?.EndDaySelection();
        if (calendar?.IsMouseCaptured == true)
        {
            calendar.ReleaseMouseCapture();
        }
    }

    // Button.Click also handles Space/Enter and accessibility activation.
    private void OnCalendarDayClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DayCell day } && DataContext is ShellViewModel shell)
        {
            shell.Reminders.BeginDaySelection(day.Date,
                Keyboard.Modifiers.HasFlag(ModifierKeys.Shift),
                Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
            shell.Reminders.EndDaySelection();
            e.Handled = true;
        }
    }

    private void OnCalendarMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (DataContext is ShellViewModel shell)
        {
            if (e.Delta > 0)
            {
                shell.Reminders.PreviousMonthCommand.Execute(null);
            }
            else if (e.Delta < 0)
            {
                shell.Reminders.NextMonthCommand.Execute(null);
            }

            e.Handled = true;
        }
    }

    private void OnDevicesPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DevicesViewModel.IsLogOpen) && DataContext is ShellViewModel shell)
        {
            if (shell.Devices.IsLogOpen)
            {
                OpenDeviceActivityModal();
            }
            else
            {
                CloseDeviceActivityModal();
            }
        }
    }

    private void OnBeforeRemindersRowsChanged(RowsChangeKind kind)
    {
        if (DataContext is not ShellViewModel shell || RemindersScrollViewer is null || NonRecurringItemsControl is null || RecurringItemsControl is null)
        {
            _pendingScrollAnchor = null;
            return;
        }

        if (kind == RowsChangeKind.ResetToTop)
        {
            _pendingScrollAnchor = null;
            return;
        }

        var (primaryKey, primaryY) = CaptureTopVisibleRowAnchor(RemindersScrollViewer, NonRecurringItemsControl, RecurringItemsControl);
        var (fallbackKey, fallbackY) = CaptureFallbackActiveRowAnchor(RemindersScrollViewer, NonRecurringItemsControl, RecurringItemsControl);

        _pendingScrollAnchor = new RemindersScrollAnchorSnapshot(
            HadNoRows: shell.Reminders.NoRows,
            WasOffsetZero: RemindersScrollViewer.VerticalOffset <= 1.0,
            PrimaryKey: primaryKey,
            PrimaryViewportY: primaryY,
            FallbackKey: fallbackKey,
            FallbackViewportY: fallbackY);
    }

    private void OnAfterRemindersRowsChanged(RowsChangeKind kind)
    {
        if (RemindersScrollViewer is null || NonRecurringItemsControl is null || RecurringItemsControl is null)
        {
            _pendingScrollAnchor = null;
            return;
        }

        var snapshot = _pendingScrollAnchor;
        _pendingScrollAnchor = null;

        _isAdjustingRemindersScroll = true;
        try
        {
            if (kind == RowsChangeKind.ResetToTop)
            {
                CancelSmoothScroll(RemindersScrollViewer);
                RemindersScrollViewer.ScrollToTop();
                return;
            }

            RemindersScrollViewer.UpdateLayout();

            var restored = false;
            double appliedDelta = 0.0;

            if (snapshot is not null)
            {
                if (snapshot.PrimaryKey is not null)
                {
                    restored = TryRestoreRowAnchor(
                        RemindersScrollViewer,
                        snapshot.PrimaryKey,
                        snapshot.PrimaryViewportY,
                        out appliedDelta,
                        NonRecurringItemsControl,
                        RecurringItemsControl);
                }

                if (!restored && snapshot.FallbackKey is not null)
                {
                    restored = TryRestoreRowAnchor(
                        RemindersScrollViewer,
                        snapshot.FallbackKey,
                        snapshot.FallbackViewportY,
                        out appliedDelta,
                        NonRecurringItemsControl,
                        RecurringItemsControl);
                }
            }

            if (restored)
            {
                ShiftSmoothScrollOffset(RemindersScrollViewer, appliedDelta);
                return;
            }

            if (kind == RowsChangeKind.ToggleCompleted && DataContext is ShellViewModel shell)
            {
                CancelSmoothScroll(RemindersScrollViewer);
                if (shell.Reminders.ShowCompletedReminders && snapshot is { HadNoRows: true })
                {
                    RemindersScrollViewer.ScrollToVerticalOffset(RemindersScrollViewer.ScrollableHeight);
                }
                else if (!shell.Reminders.ShowCompletedReminders)
                {
                    RemindersScrollViewer.ScrollToTop();
                }
            }
        }
        finally
        {
            _isAdjustingRemindersScroll = false;
        }
    }

    internal static (string? Key, double ViewportY) CaptureTopVisibleRowAnchor(ScrollViewer scrollViewer, params ItemsControl[] lists)
    {
        foreach (var list in lists)
        {
            for (var i = 0; i < list.Items.Count; i++)
            {
                if (list.Items[i] is not ReminderRow row)
                {
                    continue;
                }

                if (list.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container || !container.IsVisible)
                {
                    continue;
                }

                if (!TryTranslateY(container, scrollViewer, out var topY))
                {
                    continue;
                }
                var bottomY = topY + container.ActualHeight;
                if (bottomY > 2.0)
                {
                    return (row.SelectionKey, topY);
                }
            }
        }

        return (null, 0.0);
    }

    private static (string? Key, double ViewportY) CaptureFallbackActiveRowAnchor(ScrollViewer scrollViewer, params ItemsControl[] lists)
    {
        foreach (var list in lists)
        {
            for (var i = 0; i < list.Items.Count; i++)
            {
                if (list.Items[i] is not ReminderRow row)
                {
                    continue;
                }

                if (row.IsPast && row.IsCompleted && !row.IsSnoozed && !row.IsRecurring)
                {
                    continue;
                }

                if (list.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container || !container.IsVisible)
                {
                    continue;
                }

                if (!TryTranslateY(container, scrollViewer, out var topY))
                {
                    continue;
                }
                var bottomY = topY + container.ActualHeight;
                if (bottomY > 2.0)
                {
                    return (row.SelectionKey, topY);
                }
            }
        }

        return (null, 0.0);
    }

    internal static double ComputeCompensatedScrollOffset(
        double currentVerticalOffset,
        double scrollableHeight,
        double previousViewportY,
        double currentViewportY)
    {
        var delta = currentViewportY - previousViewportY;
        return Math.Clamp(currentVerticalOffset + delta, 0.0, Math.Max(0.0, scrollableHeight));
    }

    internal static bool TryRestoreRowAnchor(
        ScrollViewer scrollViewer,
        string? key,
        double targetViewportY,
        out double appliedDelta,
        params ItemsControl[] lists)
    {
        appliedDelta = 0.0;
        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        foreach (var list in lists)
        {
            for (var i = 0; i < list.Items.Count; i++)
            {
                if (list.Items[i] is not ReminderRow row || !string.Equals(row.SelectionKey, key, StringComparison.Ordinal))
                {
                    continue;
                }

                if (list.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container)
                {
                    return false;
                }

                if (!TryTranslateY(container, scrollViewer, out var currentY))
                {
                    return false;
                }
                var prevOffset = scrollViewer.VerticalOffset;
                var nextOffset = ComputeCompensatedScrollOffset(prevOffset, scrollViewer.ScrollableHeight, targetViewportY, currentY);
                scrollViewer.ScrollToVerticalOffset(nextOffset);
                scrollViewer.UpdateLayout();
                appliedDelta = scrollViewer.VerticalOffset - prevOffset;
                return true;
            }
        }

        return false;
    }

    private static bool TryTranslateY(UIElement element, UIElement relativeTo, out double y)
    {
        try
        {
            y = element.TranslatePoint(new Point(0, 0), relativeTo).Y;
            return true;
        }
        catch (InvalidOperationException)
        {
            y = 0.0;
            return false;
        }
    }

    private void OnRemindersScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_isAdjustingRemindersScroll || DataContext is not ShellViewModel shell)
        {
            return;
        }

        var scrollable = e.ExtentHeight - e.ViewportHeight;
        if (e.VerticalOffset > 0 && scrollable > 0 && e.VerticalOffset >= scrollable - 80)
        {
            if (shell.Reminders.HasMoreRows)
            {
                shell.Reminders.LoadMoreRowsCommand.Execute(null);
            }
        }
        else if (e.VerticalChange < -0.5 && e.VerticalOffset <= 120 && shell.Reminders.HasMorePastRows)
        {
            shell.Reminders.LoadMorePastRowsCommand.Execute(null);
        }
    }

    private void OnReminderRowBodyClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ReminderRow row } &&
            DataContext is ShellViewModel shell)
        {
            if (shell.Reminders.IsSelectionMode || shell.Reminders.HasCheckedRows)
            {
                shell.Reminders.ToggleRowSelection(row, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
            }
            else if (shell.ShowEventDetailCommand.CanExecute(row))
            {
                shell.ShowEventDetailCommand.Execute(row);
            }
            e.Handled = true;
        }
    }

    private void OnReminderRowCheckBoxPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) &&
            sender is CheckBox { DataContext: ReminderRow row } &&
            DataContext is ShellViewModel shell)
        {
            shell.Reminders.ToggleRowSelection(row, extendRange: true);
            e.Handled = true;
        }
    }

    private bool _isPasswordRevealed;

    private void OnSignInClick(object sender, RoutedEventArgs e) => SignIn();

    private void OnTogglePasswordRevealClick(object sender, RoutedEventArgs e)
    {
        SetPasswordRevealed(!_isPasswordRevealed, focusField: true);
    }

    private void SetPasswordRevealed(bool revealed, bool focusField)
    {
        if (_isPasswordRevealed == revealed)
        {
            return;
        }

        _isPasswordRevealed = revealed;
        if (revealed)
        {
            PasswordRevealBox.Text = PasswordBox.Password;
            PasswordBox.Visibility = Visibility.Collapsed;
            PasswordRevealBox.Visibility = Visibility.Visible;
            if (TryFindResource("Icon.VisibilityOff") is System.Windows.Media.Geometry hideGlyph)
            {
                PasswordRevealIcon.Data = hideGlyph;
            }

            PasswordRevealButton.ToolTip = "Hide password";
            if (focusField)
            {
                PasswordRevealBox.Focus();
                PasswordRevealBox.CaretIndex = PasswordRevealBox.Text.Length;
            }
        }
        else
        {
            PasswordBox.Password = PasswordRevealBox.Text;
            PasswordRevealBox.Clear();
            PasswordRevealBox.Visibility = Visibility.Collapsed;
            PasswordBox.Visibility = Visibility.Visible;
            if (TryFindResource("Icon.Visibility") is System.Windows.Media.Geometry showGlyph)
            {
                PasswordRevealIcon.Data = showGlyph;
            }

            PasswordRevealButton.ToolTip = "Show password";
            if (focusField)
            {
                PasswordBox.Focus();
            }
        }
    }

    private void OnPasswordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            SignIn();
        }
    }

    private void SignIn()
    {
        var currentPassword = _isPasswordRevealed ? PasswordRevealBox.Text : PasswordBox.Password;
        if (DataContext is ShellViewModel shell && shell.SignInCommand.CanExecute(currentPassword))
        {
            // The password is handed straight to the command and never stored on
            // the view model, so it does not survive in memory after sign-in.
            shell.SignInCommand.Execute(currentPassword);
            PasswordBox.Clear();
            PasswordRevealBox.Clear();
            if (_isPasswordRevealed)
            {
                SetPasswordRevealed(false, focusField: false);
            }
        }
    }

    private Task<string?> RequestStepUpPasswordAsync(string commandType, string deviceName, string? errorMessage = null)
    {
        var status = (DataContext as ShellViewModel)?.Devices.SelectedDevice?.Summary ?? string.Empty;

        var dialog = new StepUpWindow(commandType, deviceName, status, errorMessage) { Owner = this };
        var confirmed = dialog.ShowDialog() == true;

        return Task.FromResult(confirmed ? dialog.EnteredPassword : null);
    }

    internal bool IsApplicationExiting { get; set; }

    private Task<ReopenChoice> RequestReopenChoiceAsync(ReminderRow row)
    {
        var tcs = new TaskCompletionSource<ReopenChoice>();
        var menu = BuildReopenContextMenu(tcs, TryFindResource, this);
        menu.IsOpen = true;
        return tcs.Task;
    }

    internal static ContextMenu BuildReopenContextMenu(
        TaskCompletionSource<ReopenChoice> tcs,
        Func<object, object?>? tryFindResource = null,
        UIElement? placementTarget = null)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = placementTarget,
            Placement = PlacementMode.MousePoint,
            StaysOpen = false
        };

        var rescheduleItem = new MenuItem
        {
            Header = "Reschedule for today",
            FontWeight = FontWeights.SemiBold,
            ToolTip = "Set reminder for today so it will alert on screen",
            Icon = new Path
            {
                Data = tryFindResource?.Invoke("Icon.Refresh") as Geometry,
                Fill = tryFindResource?.Invoke("Primary") as Brush ?? Brushes.DodgerBlue,
                Width = 14,
                Height = 14,
                Stretch = Stretch.Uniform
            }
        };
        rescheduleItem.Click += (_, _) => tcs.TrySetResult(ReopenChoice.RescheduleForToday);

        var overdueItem = new MenuItem
        {
            Header = "Mark as incomplete",
            ToolTip = "Mark reminder as incomplete with its original due date and time",
            Icon = new Path
            {
                Data = (tryFindResource?.Invoke("Icon.Schedule") ?? tryFindResource?.Invoke("Icon.Clock")) as Geometry,
                Fill = tryFindResource?.Invoke("InkSoft") as Brush ?? Brushes.Gray,
                Width = 14,
                Height = 14,
                Stretch = Stretch.Uniform
            }
        };
        overdueItem.Click += (_, _) => tcs.TrySetResult(ReopenChoice.KeepOverdue);

        menu.Items.Add(rescheduleItem);
        menu.Items.Add(overdueItem);

        menu.Closed += (_, _) =>
        {
            tcs.TrySetResult(ReopenChoice.Cancel);
        };

        return menu;
    }

    private void StatusBanner_MouseEnter(object sender, MouseEventArgs e)
    {
        if (DataContext is ShellViewModel shell)
        {
            shell.Reminders.PauseStatusTimer();
        }
    }

    private void StatusBanner_MouseLeave(object sender, MouseEventArgs e)
    {
        if (DataContext is ShellViewModel shell)
        {
            shell.Reminders.ResumeStatusTimer();
        }
    }

    private int _accountMenuAnimationVersion;

    private void OpenAccountMenu()
    {
        var version = ++_accountMenuAnimationVersion;
        var wasVisible = AccountPopupCard.Visibility == Visibility.Visible;
        AccountPopupCard.Visibility = Visibility.Visible;

        var startY = wasVisible ? AccountMenuTranslate.Y : 10.0;
        if (double.IsNaN(startY) || Math.Abs(startY) < 0.01) startY = 10.0;
        var startOpacity = wasVisible ? AccountPopupCard.Opacity : 0.0;

        var slideAnim = new DoubleAnimation(startY, 0.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var fadeAnim = new DoubleAnimation(startOpacity, 1.0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        fadeAnim.Completed += (_, _) =>
        {
            if (version == _accountMenuAnimationVersion && DataContext is ShellViewModel { IsAccountMenuOpen: true })
            {
                AccountPopupCard.BeginAnimation(OpacityProperty, null);
                AccountMenuTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                AccountPopupCard.Opacity = 1.0;
                AccountMenuTranslate.Y = 0.0;
            }
        };

        AccountMenuTranslate.BeginAnimation(TranslateTransform.YProperty, slideAnim);
        AccountPopupCard.BeginAnimation(OpacityProperty, fadeAnim);
    }

    private void CloseAccountMenu()
    {
        if (AccountPopupCard.Visibility != Visibility.Visible) return;
        var version = ++_accountMenuAnimationVersion;

        var startY = AccountMenuTranslate.Y;
        if (double.IsNaN(startY)) startY = 0.0;

        var slideAnim = new DoubleAnimation(startY, 10.0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        var fadeAnim = new DoubleAnimation(AccountPopupCard.Opacity, 0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };

        fadeAnim.Completed += (_, _) =>
        {
            if (version == _accountMenuAnimationVersion && DataContext is ShellViewModel { IsAccountMenuOpen: false })
            {
                AccountPopupCard.BeginAnimation(OpacityProperty, null);
                AccountMenuTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                AccountPopupCard.Visibility = Visibility.Collapsed;
                AccountMenuTranslate.Y = 10.0;
                AccountPopupCard.Opacity = 0.0;
            }
        };

        AccountMenuTranslate.BeginAnimation(TranslateTransform.YProperty, slideAnim);
        AccountPopupCard.BeginAnimation(OpacityProperty, fadeAnim);
    }

    private static bool IsElementOrChildOf(DependencyObject? source, DependencyObject? target)
    {
        if (target is null)
        {
            return false;
        }

        var current = ResolveVisualSource(source);
        while (current != null)
        {
            if (current == target) return true;
            current = VisualTreeHelper.GetParent(current);
        }
        return false;
    }

    private int _eventDetailAnimationVersion;
    private int _deviceActivityAnimationVersion;
    private bool _isEventDetailClosing;
    private bool _isDeviceActivityClosing;

    private void OpenEventDetailModal()
    {
        _isEventDetailClosing = false;
        var version = ++_eventDetailAnimationVersion;
        EventDetailOverlay.Visibility = Visibility.Visible;

        var backdropFade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        EventDetailBackdrop.BeginAnimation(OpacityProperty, backdropFade);

        var cardFade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var cardScaleX = new DoubleAnimation(0.88, 1.0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var cardScaleY = new DoubleAnimation(0.88, 1.0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var cardTranslate = new DoubleAnimation(16.0, 0.0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        void AnimateStaggeredSection(FrameworkElement? section, TranslateTransform? transform, double delayMs)
        {
            if (section is null || transform is null) return;
            var begin = TimeSpan.FromMilliseconds(delayMs);
            var sFade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180))
            {
                BeginTime = begin,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            var sSlide = new DoubleAnimation(8.0, 0.0, TimeSpan.FromMilliseconds(200))
            {
                BeginTime = begin,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            section.BeginAnimation(OpacityProperty, sFade);
            transform.BeginAnimation(TranslateTransform.YProperty, sSlide);
        }

        AnimateStaggeredSection(EventDetailBodySection, EventDetailBodyTranslate, 30);
        AnimateStaggeredSection(EventDetailTilesSection, EventDetailTilesTranslate, 65);
        AnimateStaggeredSection(OccurrencesSectionPanel, OccurrencesSectionTranslate, 100);
        AnimateStaggeredSection(EventDetailFooterPanel, EventDetailFooterTranslate, 115);

        cardTranslate.Completed += (_, _) =>
        {
            if (version == _eventDetailAnimationVersion)
            {
                // Detach active animation clocks so WPF exits GPU composition and renders with crisp font hinting
                EventDetailCardContainer.BeginAnimation(OpacityProperty, null);
                EventDetailScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                EventDetailScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                EventDetailTranslate.BeginAnimation(TranslateTransform.YProperty, null);

                EventDetailBodySection?.BeginAnimation(OpacityProperty, null);
                EventDetailBodyTranslate?.BeginAnimation(TranslateTransform.YProperty, null);
                EventDetailTilesSection?.BeginAnimation(OpacityProperty, null);
                EventDetailTilesTranslate?.BeginAnimation(TranslateTransform.YProperty, null);
                OccurrencesSectionPanel?.BeginAnimation(OpacityProperty, null);
                OccurrencesSectionTranslate?.BeginAnimation(TranslateTransform.YProperty, null);
                EventDetailFooterPanel?.BeginAnimation(OpacityProperty, null);
                EventDetailFooterTranslate?.BeginAnimation(TranslateTransform.YProperty, null);

                EventDetailCardContainer.Opacity = 1.0;
                EventDetailScale.ScaleX = 1.0;
                EventDetailScale.ScaleY = 1.0;
                EventDetailTranslate.Y = 0.0;
            }
        };

        EventDetailCardContainer.BeginAnimation(OpacityProperty, cardFade);
        EventDetailScale.BeginAnimation(ScaleTransform.ScaleXProperty, cardScaleX);
        EventDetailScale.BeginAnimation(ScaleTransform.ScaleYProperty, cardScaleY);
        EventDetailTranslate.BeginAnimation(TranslateTransform.YProperty, cardTranslate);
    }

    private void CloseEventDetailModal()
    {
        if (EventDetailOverlay.Visibility != Visibility.Visible || _isEventDetailClosing) return;
        _isEventDetailClosing = true;
        var version = ++_eventDetailAnimationVersion;

        var backdropFade = new DoubleAnimation(EventDetailBackdrop.Opacity, 0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        EventDetailBackdrop.BeginAnimation(OpacityProperty, backdropFade);

        var cardFade = new DoubleAnimation(EventDetailCardContainer.Opacity, 0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        var cardScaleX = new DoubleAnimation(EventDetailScale.ScaleX, 0.95, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        var cardScaleY = new DoubleAnimation(EventDetailScale.ScaleY, 0.95, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        var cardTranslate = new DoubleAnimation(EventDetailTranslate.Y, 8.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };

        cardFade.Completed += (_, _) =>
        {
            if (version == _eventDetailAnimationVersion)
            {
                _isEventDetailClosing = false;
                EventDetailOverlay.Visibility = Visibility.Collapsed;
                EventDetailBackdrop.Opacity = 0.0;
                EventDetailCardContainer.Opacity = 1.0;
                EventDetailScale.ScaleX = 0.92;
                EventDetailScale.ScaleY = 0.92;
                EventDetailTranslate.Y = 10.0;

                if (DataContext is ShellViewModel shell)
                {
                    shell.IsEventDetailOpen = false;
                }
            }
        };

        EventDetailCardContainer.BeginAnimation(OpacityProperty, cardFade);
        EventDetailScale.BeginAnimation(ScaleTransform.ScaleXProperty, cardScaleX);
        EventDetailScale.BeginAnimation(ScaleTransform.ScaleYProperty, cardScaleY);
        EventDetailTranslate.BeginAnimation(TranslateTransform.YProperty, cardTranslate);
    }

    private void OnEventDetailBackdropMouseDown(object sender, MouseButtonEventArgs e)
    {
        CloseEventDetailModal();
        e.Handled = true;
    }

    private void OnEventDetailCloseClick(object sender, RoutedEventArgs e)
    {
        CloseEventDetailModal();
    }

    private void OpenDeviceActivityModal()
    {
        _isDeviceActivityClosing = false;
        var version = ++_deviceActivityAnimationVersion;
        DeviceActivityModalOverlay.Visibility = Visibility.Visible;

        var backdropFade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        DeviceActivityBackdrop.BeginAnimation(OpacityProperty, backdropFade);

        var cardFade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var cardScaleX = new DoubleAnimation(0.92, 1.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var cardScaleY = new DoubleAnimation(0.92, 1.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var cardTranslate = new DoubleAnimation(12.0, 0.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        cardFade.Completed += (_, _) =>
        {
            if (version == _deviceActivityAnimationVersion)
            {
                DeviceActivityCardContainer.BeginAnimation(OpacityProperty, null);
                DeviceActivityScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                DeviceActivityScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                DeviceActivityTranslate.BeginAnimation(TranslateTransform.YProperty, null);

                DeviceActivityCardContainer.Opacity = 1.0;
                DeviceActivityScale.ScaleX = 1.0;
                DeviceActivityScale.ScaleY = 1.0;
                DeviceActivityTranslate.Y = 0.0;
            }
        };

        DeviceActivityCardContainer.BeginAnimation(OpacityProperty, cardFade);
        DeviceActivityScale.BeginAnimation(ScaleTransform.ScaleXProperty, cardScaleX);
        DeviceActivityScale.BeginAnimation(ScaleTransform.ScaleYProperty, cardScaleY);
        DeviceActivityTranslate.BeginAnimation(TranslateTransform.YProperty, cardTranslate);
    }

    private void CloseDeviceActivityModal()
    {
        if (DeviceActivityModalOverlay.Visibility != Visibility.Visible || _isDeviceActivityClosing) return;
        _isDeviceActivityClosing = true;
        var version = ++_deviceActivityAnimationVersion;

        var backdropFade = new DoubleAnimation(DeviceActivityBackdrop.Opacity, 0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        DeviceActivityBackdrop.BeginAnimation(OpacityProperty, backdropFade);

        var cardFade = new DoubleAnimation(DeviceActivityCardContainer.Opacity, 0.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        var cardScaleX = new DoubleAnimation(DeviceActivityScale.ScaleX, 0.95, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        var cardScaleY = new DoubleAnimation(DeviceActivityScale.ScaleY, 0.95, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        var cardTranslate = new DoubleAnimation(DeviceActivityTranslate.Y, 8.0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };

        cardFade.Completed += (_, _) =>
        {
            if (version == _deviceActivityAnimationVersion)
            {
                _isDeviceActivityClosing = false;
                DeviceActivityModalOverlay.Visibility = Visibility.Collapsed;
                DeviceActivityBackdrop.Opacity = 0.0;
                DeviceActivityCardContainer.Opacity = 1.0;
                DeviceActivityScale.ScaleX = 0.92;
                DeviceActivityScale.ScaleY = 0.92;
                DeviceActivityTranslate.Y = 12.0;
            }
        };

        DeviceActivityCardContainer.BeginAnimation(OpacityProperty, cardFade);
        DeviceActivityScale.BeginAnimation(ScaleTransform.ScaleXProperty, cardScaleX);
        DeviceActivityScale.BeginAnimation(ScaleTransform.ScaleYProperty, cardScaleY);
        DeviceActivityTranslate.BeginAnimation(TranslateTransform.YProperty, cardTranslate);
    }

    private void OnDeviceActivityBackdropMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is ShellViewModel shell)
        {
            shell.Devices.CloseLogCommand.Execute(null);
        }
        e.Handled = true;
    }

    private void OnWindowPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (DataContext is ShellViewModel { IsAccountMenuOpen: true } shellMenu)
        {
            shellMenu.IsAccountMenuOpen = false;
        }

        if (e.Handled || e.Delta == 0)
        {
            return;
        }

        var origin = ResolveVisualSource(e.OriginalSource as DependencyObject);
        if (origin is null)
        {
            return;
        }

        // Preserve wheel-to-spin-time/date on Hour/Minute/Date inputs and wheel-to-switch-month on Calendar
        if (FindVisualAncestor<TimePickerBox>(origin) is not null ||
            FindVisualAncestor<DatePickerBox>(origin) is not null ||
            FindVisualAncestor<ColourPickerButton>(origin) is not null ||
            IsElementOrChildOf(origin, CalendarColumnPanel))
        {
            return;
        }

        var passedScrollableAtBoundary = false;
        DependencyObject? current = origin;

        while (current is not null)
        {
            if (current is ScrollViewer sv && IsUsableVerticalScrollViewer(sv))
            {
                if (TryScrollViewerInDirection(sv, e.Delta, ref passedScrollableAtBoundary))
                {
                    e.Handled = true;
                    return;
                }
            }
            else if (!passedScrollableAtBoundary &&
                     IsScrollContainerRegion(current) &&
                     FindActiveScrollViewer(current) is { } regionSv)
            {
                // Covers hovering over card headers, padding, or item gaps inside a scrollable card/box
                if (TryScrollViewerInDirection(regionSv, e.Delta, ref passedScrollableAtBoundary))
                {
                    e.Handled = true;
                    return;
                }
            }

            // Never leak wheel events out of a modal overlay onto the dimmed page underneath
            if (current == EventDetailOverlay || current == DeviceActivityModalOverlay)
            {
                e.Handled = true;
                return;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        if (passedScrollableAtBoundary)
        {
            e.Handled = true;
        }
    }

    private bool TryScrollViewerInDirection(ScrollViewer sv, int delta, ref bool passedScrollableAtBoundary)
    {
        var effectiveOffset = _smoothScrollStates.TryGetValue(sv, out var existingState)
            ? existingState.TargetOffset
            : sv.VerticalOffset;

        // Trigger lazy-load pagination when wheeling near either end of Reminders list
        if (sv == RemindersScrollViewer && DataContext is ShellViewModel shell)
        {
            if (delta < 0 && effectiveOffset >= sv.ScrollableHeight - 100 && shell.Reminders.HasMoreRows)
            {
                shell.Reminders.LoadMoreRowsCommand.Execute(null);
                sv.UpdateLayout();
            }
            else if (delta > 0 && effectiveOffset <= 140 && shell.Reminders.HasMorePastRows)
            {
                shell.Reminders.LoadMorePastRowsCommand.Execute(null);
                sv.UpdateLayout();
                effectiveOffset = _smoothScrollStates.TryGetValue(sv, out var shifted)
                    ? shifted.TargetOffset
                    : sv.VerticalOffset;
            }
        }

        if (sv.ScrollableHeight <= 0.5)
        {
            return false;
        }

        var canScroll = delta > 0
            ? effectiveOffset > 0.5
            : effectiveOffset < sv.ScrollableHeight - 0.5;

        if (!canScroll)
        {
            passedScrollableAtBoundary = true;
            return false;
        }

        if (sv.CanContentScroll)
        {
            ScrollVertically(sv, delta);
        }
        else
        {
            AnimateSmoothScrollBy(sv, delta);
        }

        return true;
    }

    private void AnimateSmoothScrollBy(ScrollViewer sv, int delta)
    {
        var notches = (double)delta / Mouse.MouseWheelDeltaForOneLine;
        var step = 68.0 * notches;

        if (!_smoothScrollStates.TryGetValue(sv, out var state))
        {
            state = new SmoothScrollState
            {
                CurrentOffset = sv.VerticalOffset,
                TargetOffset = sv.VerticalOffset,
                LastAppliedOffset = sv.VerticalOffset,
            };
            _smoothScrollStates[sv] = state;
        }

        state.TargetOffset = Math.Clamp(state.TargetOffset - step, 0.0, sv.ScrollableHeight);

        if (!_isSmoothScrollHooked)
        {
            _isSmoothScrollHooked = true;
            _lastRenderTimestamp = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnSmoothScrollFrame;
        }
    }

    private void ShiftSmoothScrollOffset(ScrollViewer sv, double delta)
    {
        if (Math.Abs(delta) < 0.01 || !_smoothScrollStates.TryGetValue(sv, out var state))
        {
            return;
        }

        var max = Math.Max(0.0, sv.ScrollableHeight);
        state.CurrentOffset = Math.Clamp(state.CurrentOffset + delta, 0.0, max);
        state.TargetOffset = Math.Clamp(state.TargetOffset + delta, 0.0, max);
        state.LastAppliedOffset = sv.VerticalOffset;
    }

    private void CancelAllSmoothScrolls()
    {
        _smoothScrollStates.Clear();
        if (_isSmoothScrollHooked)
        {
            _isSmoothScrollHooked = false;
            CompositionTarget.Rendering -= OnSmoothScrollFrame;
        }
    }

    private void CancelSmoothScroll(ScrollViewer sv)
    {
        _smoothScrollStates.Remove(sv);
        if (_smoothScrollStates.Count == 0 && _isSmoothScrollHooked)
        {
            _isSmoothScrollHooked = false;
            CompositionTarget.Rendering -= OnSmoothScrollFrame;
        }
    }

    private void OnSmoothScrollFrame(object? sender, EventArgs e)
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = (now - _lastRenderTimestamp) / (double)Stopwatch.Frequency;
        _lastRenderTimestamp = now;

        var dt = Math.Clamp(elapsed, 0.001, 0.05);
        var alpha = 1.0 - Math.Exp(-18.0 * dt);

        List<ScrollViewer>? completed = null;
        foreach (var (sv, state) in _smoothScrollStates)
        {
            if (!sv.IsLoaded || !sv.IsVisible || Math.Abs(sv.VerticalOffset - state.LastAppliedOffset) > 1.5)
            {
                completed ??= [];
                completed.Add(sv);
                continue;
            }

            state.TargetOffset = Math.Clamp(state.TargetOffset, 0.0, sv.ScrollableHeight);
            state.CurrentOffset += (state.TargetOffset - state.CurrentOffset) * alpha;

            if (Math.Abs(state.TargetOffset - state.CurrentOffset) < 0.35)
            {
                state.CurrentOffset = state.TargetOffset;
                state.LastAppliedOffset = state.TargetOffset;
                sv.ScrollToVerticalOffset(state.TargetOffset);
                completed ??= [];
                completed.Add(sv);
            }
            else
            {
                state.LastAppliedOffset = state.CurrentOffset;
                sv.ScrollToVerticalOffset(state.CurrentOffset);
            }
        }

        if (completed is not null)
        {
            foreach (var sv in completed)
            {
                _smoothScrollStates.Remove(sv);
            }
        }

        if (_smoothScrollStates.Count == 0 && _isSmoothScrollHooked)
        {
            _isSmoothScrollHooked = false;
            CompositionTarget.Rendering -= OnSmoothScrollFrame;
        }
    }

    private static void ScrollVertically(ScrollViewer sv, int delta)
    {
        if (sv.CanContentScroll)
        {
            var wheelLines = Math.Max(1, SystemParameters.WheelScrollLines);
            var notches = Math.Max(1, Math.Abs(delta) / Mouse.MouseWheelDeltaForOneLine);
            var steps = wheelLines * notches;
            for (var i = 0; i < steps; i++)
            {
                if (delta > 0)
                {
                    sv.LineUp();
                }
                else
                {
                    sv.LineDown();
                }
            }
        }
        else
        {
            var notches = (double)delta / Mouse.MouseWheelDeltaForOneLine;
            var step = 48.0 * notches;
            var target = Math.Clamp(sv.VerticalOffset - step, 0.0, sv.ScrollableHeight);
            sv.ScrollToVerticalOffset(target);
        }
    }

    private static bool IsUsableVerticalScrollViewer(ScrollViewer sv) =>
        sv.IsVisible &&
        sv.VerticalScrollBarVisibility is ScrollBarVisibility.Auto or ScrollBarVisibility.Visible;

    private bool IsScrollContainerRegion(DependencyObject element) =>
        element == TodayCardBorder ||
        element == OccurrencesTrackBorder ||
        element == OccurrencesSectionPanel ||
        element == EventDetailCard ||
        element == DeviceActivityModalOverlay ||
        element is FrameworkElement { Name: "Col" };

    private static DependencyObject? ResolveVisualSource(DependencyObject? source)
    {
        while (source is not null and not Visual and not System.Windows.Media.Media3D.Visual3D)
        {
            source = LogicalTreeHelper.GetParent(source);
        }
        return source;
    }

    private static T? FindVisualAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        current = ResolveVisualSource(current);
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private static ScrollViewer? FindActiveScrollViewer(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer sv && IsUsableVerticalScrollViewer(sv) && sv.ScrollableHeight > 0.5)
            {
                return sv;
            }
            var descendant = FindActiveScrollViewer(child);
            if (descendant is not null)
            {
                return descendant;
            }
        }
        return null;
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed)
            {
                return typed;
            }
            var descendant = FindVisualChild<T>(child);
            if (descendant is not null)
            {
                return descendant;
            }
        }
        return null;
    }

    private void OnSettingsPcNameLostFocus(object sender, RoutedEventArgs e)
    {
        if (DataContext is ShellViewModel { AppSettings: { IsPcNameChanged: true } s })
        {
            s.RenameThisPcCommand.Execute(null);
        }
    }

    internal void ApplyWindowPlacement(PCConnect.Companion.Services.CompanionSettings settings)
    {
        _settings = settings;

        var workArea = SystemParameters.WorkArea;
        var defaultWidth = Math.Min(1380.0, Math.Max(MinWidth, workArea.Width - 40.0));
        var defaultHeight = Math.Min(860.0, Math.Max(MinHeight, workArea.Height - 40.0));

        if (settings.WindowPlacementVersion < PCConnect.Companion.Services.CompanionSettings.CurrentWindowPlacementVersion)
        {
            Width = defaultWidth;
            Height = defaultHeight;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = workArea.Left + Math.Max(0.0, (workArea.Width - Width) / 2.0);
            Top = workArea.Top + Math.Max(0.0, (workArea.Height - Height) / 2.0);
            if (settings.WindowMaximized)
            {
                WindowState = WindowState.Maximized;
            }
            settings.SaveWindowPlacement(
                Left,
                Top,
                Width,
                Height,
                settings.WindowMaximized,
                PCConnect.Companion.Services.CompanionSettings.CurrentWindowPlacementVersion);
            return;
        }

        if (settings.WindowWidth is { } w && !double.IsNaN(w) && !double.IsInfinity(w) && w >= MinWidth)
        {
            Width = Math.Min(w, Math.Max(MinWidth, workArea.Width));
        }

        if (settings.WindowHeight is { } h && !double.IsNaN(h) && !double.IsInfinity(h) && h >= MinHeight)
        {
            Height = Math.Min(h, Math.Max(MinHeight, workArea.Height));
        }

        if (settings.WindowLeft is { } left && settings.WindowTop is { } top &&
            !double.IsNaN(left) && !double.IsInfinity(left) &&
            !double.IsNaN(top) && !double.IsInfinity(top))
        {
            var virtualRect = new Rect(
                SystemParameters.VirtualScreenLeft,
                SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth,
                SystemParameters.VirtualScreenHeight);
            var candidate = new Rect(left, top, Width, Height);
            candidate.Intersect(virtualRect);
            if (!candidate.IsEmpty && candidate.Width >= 100 && candidate.Height >= 100)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = left;
                Top = top;
            }
        }

        if (settings.WindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    internal void SaveWindowPlacement(PCConnect.Companion.Services.CompanionSettings settings)
    {
        var isMaximized = WindowState == WindowState.Maximized;
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;

        double? left = double.IsFinite(bounds.Left) ? bounds.Left : settings.WindowLeft;
        double? top = double.IsFinite(bounds.Top) ? bounds.Top : settings.WindowTop;
        double? width = double.IsFinite(bounds.Width) && bounds.Width >= MinWidth ? bounds.Width : settings.WindowWidth;
        double? height = double.IsFinite(bounds.Height) && bounds.Height >= MinHeight ? bounds.Height : settings.WindowHeight;

        settings.SaveWindowPlacement(left, top, width, height, isMaximized);
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_settings is not null)
        {
            SaveWindowPlacement(_settings);
        }

        if (IsApplicationExiting)
        {
            return;
        }

        // When not signed in yet, closing the login window exits PCConnect completely
        // rather than leaving an unauthenticated session and agent running in the tray.
        if (DataContext is ShellViewModel { IsSignedIn: false })
        {
            Application.Current?.Shutdown();
            return;
        }

        // When signed in, closing the window leaves PCConnect running in the tray so
        // reminders and remote lock/power actions continue working until Exit is clicked.
        (DataContext as ShellViewModel)?.ResetTransientWindowState();
        e.Cancel = true;
        Hide();
    }
}
