using System.Net;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PCConnect.Client;
using PCConnect.Companion.Services;
using PCConnect.Companion.ViewModels;
using PCConnect.Companion.Views;
using PCConnect.Core.Contracts;
using Shouldly;

namespace PCConnect.UnitTests;

public sealed class DesktopTimeAndSettingsTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static void RunOnSta(Action action)
    {
        ExceptionDispatchInfo? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ExceptionDispatchInfo.Capture(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        captured?.Throw();
    }

    private static void RaisePreviewKeyDown(UIElement target, HwndSource source, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        };
        target.RaiseEvent(args);
    }

    [Fact]
    public void TimePickerBox_is_not_a_focus_trap_and_arrow_keys_adjust_hour_and_minute_segments_with_wrapping()
    {
        RunOnSta(() =>
        {
            var picker = new TimePickerBox
            {
                Use24HourClock = true,
                TimeText = "23:59",
            };

            using var source = new HwndSource(new HwndSourceParameters("time-picker-test")
            {
                Width = 200,
                Height = 60,
            });
            source.RootVisual = picker;
            picker.ApplyTemplate();
            picker.UpdateLayout();

            picker.Focusable.ShouldBeFalse();
            picker.IsTabStop.ShouldBeFalse();

            // Hour segment Up wraps 23 -> 00 without touching minutes
            picker.HourBox.Focus();
            RaisePreviewKeyDown(picker.HourBox, source, Key.Up);
            picker.HourBox.Text.ShouldBe("00");
            picker.MinuteBox.Text.ShouldBe("59");
            picker.TimeText.ShouldBe("00:59");

            // Hour segment Down wraps 00 -> 23 without touching minutes
            RaisePreviewKeyDown(picker.HourBox, source, Key.Down);
            picker.HourBox.Text.ShouldBe("23");
            picker.MinuteBox.Text.ShouldBe("59");
            picker.TimeText.ShouldBe("23:59");

            // Right arrow moves to minutes
            RaisePreviewKeyDown(picker.HourBox, source, Key.Right);
            picker.MinuteBox.IsKeyboardFocusWithin.ShouldBeTrue();

            // Minute segment Up wraps 59 -> 00 without touching hour
            RaisePreviewKeyDown(picker.MinuteBox, source, Key.Up);
            picker.HourBox.Text.ShouldBe("23");
            picker.MinuteBox.Text.ShouldBe("00");
            picker.TimeText.ShouldBe("23:00");

            // Minute segment Down wraps 00 -> 59 without touching hour
            RaisePreviewKeyDown(picker.MinuteBox, source, Key.Down);
            picker.HourBox.Text.ShouldBe("23");
            picker.MinuteBox.Text.ShouldBe("59");
            picker.TimeText.ShouldBe("23:59");

            // Left arrow moves back to hours
            RaisePreviewKeyDown(picker.MinuteBox, source, Key.Left);
            picker.HourBox.IsKeyboardFocusWithin.ShouldBeTrue();
        });
    }

    [Fact]
    public void TimePickerBox_12_hour_mode_wraps_AM_PM_correctly_and_commits_uncommitted_digits_on_arrows()
    {
        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;

            RunOnSta(() =>
            {
                var picker = new TimePickerBox
                {
                    Use24HourClock = false,
                    TimeText = "11:05 AM",
                };

                using var source = new HwndSource(new HwndSourceParameters("time-picker-12h")
                {
                    Width = 220,
                    Height = 60,
                });
                source.RootVisual = picker;
                picker.ApplyTemplate();
                picker.UpdateLayout();

                // 11 AM + Up -> 12 PM
                picker.HourBox.Focus();
                RaisePreviewKeyDown(picker.HourBox, source, Key.Up);
                picker.TimeText.ShouldBe("12:05 PM");
                picker.HourBox.Text.ShouldBe("12");
                picker.AmPmToggle.Content.ShouldBe("PM");

                // 12 PM + Down -> 11 AM
                RaisePreviewKeyDown(picker.HourBox, source, Key.Down);
                picker.TimeText.ShouldBe("11:05 AM");
                picker.HourBox.Text.ShouldBe("11");
                picker.AmPmToggle.Content.ShouldBe("AM");

                // Uncommitted single digit in hour ("1") + Up -> 02 AM
                picker.HourBox.Text = "1";
                RaisePreviewKeyDown(picker.HourBox, source, Key.Up);
                picker.TimeText.ShouldBe("2:05 AM");
                picker.HourBox.Text.ShouldBe("02");

                // Uncommitted single digit in minute ("4") + Down -> 03
                picker.MinuteBox.Focus();
                picker.MinuteBox.Text = "4";
                RaisePreviewKeyDown(picker.MinuteBox, source, Key.Down);
                picker.TimeText.ShouldBe("2:03 AM");
                picker.MinuteBox.Text.ShouldBe("03");
            });
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public void TimePickerBox_updates_TwoWay_bindings_for_NewTime_and_ExtraTimeItem()
    {
        RunOnSta(() =>
        {
            using var http = new HttpClient(new StubHandler(_ =>
                Task.FromResult(JsonResponse(HttpStatusCode.OK, new Page<ReminderResponse>([], null)))));
            var client = new PcConnectClient(http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, new InMemoryTokenStore());
            var devices = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance);
            var vm = new RemindersViewModel(client, devices, NullLogger<RemindersViewModel>.Instance);
            vm.Initialise();
            vm.NewTime = "09:15";
            var extra = new ExtraTimeItem { TimeText = "14:30" };

            var primaryPicker = new TimePickerBox { Use24HourClock = true, DataContext = vm };
            primaryPicker.SetBinding(TimePickerBox.TimeTextProperty, new Binding(nameof(RemindersViewModel.NewTime)) { Mode = BindingMode.TwoWay });

            var extraPicker = new TimePickerBox { Use24HourClock = true, DataContext = extra };
            extraPicker.SetBinding(TimePickerBox.TimeTextProperty, new Binding(nameof(ExtraTimeItem.TimeText)) { Mode = BindingMode.TwoWay });

            using var source = new HwndSource(new HwndSourceParameters("time-picker-bind")
            {
                Width = 220,
                Height = 60,
            });
            source.RootVisual = primaryPicker;
            primaryPicker.ApplyTemplate();
            primaryPicker.UpdateLayout();

            RaisePreviewKeyDown(primaryPicker.HourBox, source, Key.Up);
            vm.NewTime.ShouldBe("10:15");
            RaisePreviewKeyDown(primaryPicker.MinuteBox, source, Key.Down);
            vm.NewTime.ShouldBe("10:14");

            source.RootVisual = extraPicker;
            extraPicker.ApplyTemplate();
            extraPicker.UpdateLayout();

            RaisePreviewKeyDown(extraPicker.HourBox, source, Key.Down);
            extra.TimeText.ShouldBe("13:30");
            RaisePreviewKeyDown(extraPicker.MinuteBox, source, Key.Up);
            extra.TimeText.ShouldBe("13:31");
        });
    }

    [Fact]
    public void CompanionSettings_round_trips_all_user_preferences_and_flushes_cleanly()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"pcconnect_all_settings_{Guid.NewGuid():N}.json");
        try
        {
            var settings = new CompanionSettings(NullLogger<CompanionSettings>.Instance, tempPath);
            settings.ReminderBackground = "#151E2E";
            settings.ReminderForeground = "#94A3B8";
            settings.SavePcName("STUDY-PC", needsSync: true);
            settings.SaveAllowedCommands(["lock", "sleep", "restart"], needsSync: true);
            settings.SavePasswordRequiredCommands(["restart"], needsSync: true);
            settings.ThisDeviceId = "dev-self-1";
            settings.Use24HourClock = false;
            settings.DefaultSnoozeMinutes = 30;
            settings.IsActivityOpen = true;
            settings.SelectedOtherDeviceId = "dev-other-2";
            settings.LastEmail = "adam@example.com";
            settings.SaveWindowPlacement(120, 80, 1320, 840, maximized: true);
            settings.HasCompletedFirstOpen = true;
            settings.SaveDismissedReminders(["rem-1", "rem-2"]);
            settings.Flush();

            var reloaded = new CompanionSettings(NullLogger<CompanionSettings>.Instance, tempPath);
            reloaded.ReminderBackground.ShouldBe("#151E2E");
            reloaded.ReminderForeground.ShouldBe("#94A3B8");
            reloaded.PcName.ShouldBe("STUDY-PC");
            reloaded.PcNameNeedsSync.ShouldBeTrue();
            reloaded.AllowedCommands.ShouldBe(["lock", "sleep", "restart"]);
            reloaded.AllowedCommandsNeedSync.ShouldBeTrue();
            reloaded.PasswordRequiredCommands.ShouldBe(["restart"]);
            reloaded.PasswordRequiredCommandsNeedSync.ShouldBeTrue();
            reloaded.ThisDeviceId.ShouldBe("dev-self-1");
            reloaded.Use24HourClock.ShouldBeFalse();
            reloaded.DefaultSnoozeMinutes.ShouldBe(30);
            reloaded.IsActivityOpen.ShouldBeTrue();
            reloaded.SelectedOtherDeviceId.ShouldBe("dev-other-2");
            reloaded.LastEmail.ShouldBe("adam@example.com");
            reloaded.WindowLeft.ShouldBe(120);
            reloaded.WindowTop.ShouldBe(80);
            reloaded.WindowWidth.ShouldBe(1320);
            reloaded.WindowHeight.ShouldBe(840);
            reloaded.WindowMaximized.ShouldBeTrue();
            reloaded.HasCompletedFirstOpen.ShouldBeTrue();
            reloaded.DismissedReminders.ShouldBe(["rem-1", "rem-2"]);

            // Invalid DefaultSnoozeMinutes normalizes safely to 10
            reloaded.DefaultSnoozeMinutes = 0;
            reloaded.DefaultSnoozeMinutes.ShouldBe(10);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Fact]
    public async Task ViewModels_restore_and_sync_all_persisted_preferences()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"pcconnect_vm_prefs_{Guid.NewGuid():N}.json");
        try
        {
            var initial = new CompanionSettings(NullLogger<CompanionSettings>.Instance, tempPath);
            initial.LastEmail = "user@example.com";
            initial.SelectedOtherDeviceId = "pc-2";
            initial.Use24HourClock = false;
            initial.IsActivityOpen = true;
            initial.ThisDeviceId = "pc-self";
            initial.Flush();

            var pcSelf = new DeviceResponse("pc-self", "MY-PC", "windows", "Windows 11", "5.0.0", "active", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, [], []);
            var pc1 = new DeviceResponse("pc-1", "LAB-PC", "windows", "Windows 11", "5.0.0", "active", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, [], []);
            var pc2 = new DeviceResponse("pc-2", "MEDIA-PC", "windows", "Windows 11", "5.0.0", "active", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, [], []);

            using var http = new HttpClient(new StubHandler(req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path.EndsWith("/meta/discovery", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(JsonResponse(HttpStatusCode.OK, new DiscoveryResponse(
                        "2.0", "http://localhost/rt", new Dictionary<string, string>(), new Dictionary<string, string>(),
                        new Dictionary<string, DateTimeOffset?>(), ["reminders.targets"], DateTimeOffset.UtcNow)));
                }

                if (path.EndsWith("/devices", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(JsonResponse(HttpStatusCode.OK, new Page<DeviceResponse>([pcSelf, pc1, pc2], null)));
                }

                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new Page<CommandResponse>([], null)));
            }));

            var client = new PcConnectClient(http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, new InMemoryTokenStore());
            var realtime = new PcConnectRealtimeClient(client, NullLogger<PcConnectRealtimeClient>.Instance);
            var settings = new CompanionSettings(NullLogger<CompanionSettings>.Instance, tempPath);
            var devices = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance, settings: settings);
            var reminders = new RemindersViewModel(client, devices, NullLogger<RemindersViewModel>.Instance, settings: settings);
            var account = new AccountViewModel(client, NullLogger<AccountViewModel>.Instance);
            var startup = new StartupRegistration(NullLogger<StartupRegistration>.Instance);
            var settingsVm = new SettingsViewModel(client, settings, startup, devices, NullLogger<SettingsViewModel>.Instance);
            var pipe = new PCConnect.Agent.Execution.ProvisioningPipeClient(
                NullLogger<PCConnect.Agent.Execution.ProvisioningPipeClient>.Instance,
                pipeName: $"pcconnect-test-pipe-{Guid.NewGuid():N}",
                connectTimeout: TimeSpan.FromMilliseconds(15));
            var shell = new ShellViewModel(client, realtime, settings, pipe, devices, reminders, account, settingsVm, NullLogger<ShellViewModel>.Instance);

            reminders.Initialise();
            await shell.InitialiseAsync();

            shell.Page.ShouldBe(CompanionPage.ThisPc);
            shell.Email.ShouldBe("user@example.com");
            settingsVm.Use24HourClock.ShouldBeFalse();
            settingsVm.IsActivityOpen.ShouldBeTrue();
            reminders.ShowCompletedReminders.ShouldBeFalse();

            devices.SetThisPc("pc-self");
            await devices.LoadAsync();
            devices.SelectedDevice?.Id.ShouldBe("pc-2");
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Fact]
    public void DatePickerBox_is_not_a_focus_trap_and_arrow_keys_step_day_month_year_with_wrapping_and_clamping()
    {
        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-GB");

            RunOnSta(() =>
            {
                var picker = new DatePickerBox
                {
                    SelectedDate = new DateTime(2024, 1, 31),
                };

                using var source = new HwndSource(new HwndSourceParameters("date-picker-test")
                {
                    Width = 220,
                    Height = 60,
                });
                source.RootVisual = picker;
                picker.ApplyTemplate();
                picker.UpdateLayout();

                picker.Focusable.ShouldBeFalse();
                picker.IsTabStop.ShouldBeFalse();

                // Day Up wraps 31 -> 01 in January
                picker.DayBox.Focus();
                RaisePreviewKeyDown(picker.DayBox, source, Key.Up);
                picker.DayBox.Text.ShouldBe("01");
                picker.SelectedDate.ShouldBe(new DateTime(2024, 1, 1));

                // Day Down wraps 01 -> 31 in January
                RaisePreviewKeyDown(picker.DayBox, source, Key.Down);
                picker.DayBox.Text.ShouldBe("31");
                picker.SelectedDate.ShouldBe(new DateTime(2024, 1, 31));

                // Right moves Day -> Month; Month Up Jan -> Feb clamps 31 -> 29 (2024 leap year)
                RaisePreviewKeyDown(picker.DayBox, source, Key.Right);
                picker.MonthBox.IsKeyboardFocusWithin.ShouldBeTrue();
                RaisePreviewKeyDown(picker.MonthBox, source, Key.Up);
                picker.SelectedDate.ShouldBe(new DateTime(2024, 2, 29));
                picker.DayBox.Text.ShouldBe("29");
                picker.MonthBox.Text.ShouldBe("02");

                // Right moves Month -> Year; Year Up 2024 -> 2025 clamps Feb 29 -> Feb 28
                RaisePreviewKeyDown(picker.MonthBox, source, Key.Right);
                picker.YearBox.IsKeyboardFocusWithin.ShouldBeTrue();
                RaisePreviewKeyDown(picker.YearBox, source, Key.Up);
                picker.SelectedDate.ShouldBe(new DateTime(2025, 2, 28));
                picker.DayBox.Text.ShouldBe("28");
                picker.YearBox.Text.ShouldBe("2025");

                // Left moves Year -> Month -> Day
                RaisePreviewKeyDown(picker.YearBox, source, Key.Left);
                picker.MonthBox.IsKeyboardFocusWithin.ShouldBeTrue();
                RaisePreviewKeyDown(picker.MonthBox, source, Key.Left);
                picker.DayBox.IsKeyboardFocusWithin.ShouldBeTrue();

                // Uncommitted typed digit in Day ("5") + Up -> 06
                picker.DayBox.Text = "5";
                RaisePreviewKeyDown(picker.DayBox, source, Key.Up);
                picker.SelectedDate.ShouldBe(new DateTime(2025, 2, 6));
                picker.DayBox.Text.ShouldBe("06");
            });
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public void DatePickerBox_updates_TwoWay_bindings_for_NewDate_and_nullable_Until()
    {
        var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-GB");

            RunOnSta(() =>
            {
                using var http = new HttpClient(new StubHandler(_ =>
                    Task.FromResult(JsonResponse(HttpStatusCode.OK, new Page<ReminderResponse>([], null)))));
                var client = new PcConnectClient(http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, new InMemoryTokenStore());
                var devices = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance);
                var vm = new RemindersViewModel(client, devices, NullLogger<RemindersViewModel>.Instance);
                vm.Initialise();
                vm.NewDate = new DateTime(2026, 6, 15);
                vm.Until = null;

                var datePicker = new DatePickerBox { DataContext = vm };
                datePicker.SetBinding(DatePickerBox.SelectedDateProperty, new Binding(nameof(RemindersViewModel.NewDate)) { Mode = BindingMode.TwoWay });

                var untilPicker = new DatePickerBox { DataContext = vm };
                untilPicker.SetBinding(DatePickerBox.SelectedDateProperty, new Binding(nameof(RemindersViewModel.Until)) { Mode = BindingMode.TwoWay });

                using var source = new HwndSource(new HwndSourceParameters("date-picker-bind")
                {
                    Width = 220,
                    Height = 60,
                });
                source.RootVisual = datePicker;
                datePicker.ApplyTemplate();
                datePicker.UpdateLayout();

                RaisePreviewKeyDown(datePicker.DayBox, source, Key.Up);
                vm.NewDate.ShouldBe(new DateTime(2026, 6, 16));

                // Passive load leaves nullable Until untouched
                source.RootVisual = untilPicker;
                untilPicker.ApplyTemplate();
                untilPicker.UpdateLayout();
                vm.Until.ShouldBeNull();

                // Interacting with Day Up initializes Until and updates TwoWay binding
                RaisePreviewKeyDown(untilPicker.DayBox, source, Key.Up);
                vm.Until.ShouldNotBeNull();
            });
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public async Task RemindersViewModel_IsSelectionMode_manages_toolbar_and_auto_exit_on_delete()
    {
        using var http = new HttpClient(new StubHandler(req =>
        {
            if (req.Method == HttpMethod.Delete)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.OK, new Page<ReminderResponse>([], null)));
        }));
        var client = new PcConnectClient(http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, new InMemoryTokenStore());
        var devices = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance);
        var vm = new RemindersViewModel(client, devices, NullLogger<RemindersViewModel>.Instance);
        vm.Initialise();

        var due = DateTimeOffset.UtcNow.AddHours(2);
        vm.Items.Add(new ReminderResponse("rem-sel-1", "Test item", due, "12:00", "UTC", null, null, false, null, due, due));
        vm.RebuildRows();

        vm.IsSelectionMode.ShouldBeFalse();
        vm.SelectModeButtonText.ShouldBe("Select");
        vm.ShowBulkSelectionBar.ShouldBeFalse();

        vm.ToggleSelectionModeCommand.Execute(null);
        vm.IsSelectionMode.ShouldBeTrue();
        vm.SelectModeButtonText.ShouldBe("Done");
        vm.ShowBulkSelectionBar.ShouldBeTrue();

        vm.Rows.Single().IsChecked = true;
        vm.HasCheckedRows.ShouldBeTrue();

        vm.ExitSelectionModeCommand.Execute(null);
        vm.IsSelectionMode.ShouldBeFalse();
        vm.SelectModeButtonText.ShouldBe("Select");
        vm.HasCheckedRows.ShouldBeFalse();
        vm.ShowBulkSelectionBar.ShouldBeFalse();

        vm.ToggleSelectionModeCommand.Execute(null);
        vm.Rows.Single().IsChecked = true;
        await vm.DeleteSelectedCommand.ExecuteAsync(null);
        vm.IsSelectionMode.ShouldBeFalse();
    }

    [Fact]
    public void RemindersScrollViewer_preserves_visible_active_reminder_position_when_enabling_show_completed_and_prepending_past_batches()
    {
        RunOnSta(() =>
        {
            using var http = new HttpClient(new StubHandler(_ =>
                Task.FromResult(JsonResponse(HttpStatusCode.OK, new Page<ReminderResponse>([], null)))));
            var client = new PcConnectClient(http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, new InMemoryTokenStore());
            var devices = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance);
            var vm = new RemindersViewModel(client, devices, NullLogger<RemindersViewModel>.Instance);
            vm.Initialise();

            var today = DateOnly.FromDateTime(DateTime.Today);
            for (var i = 0; i < 45; i++)
            {
                var due = new DateTimeOffset(today.AddDays(-(45 - i)).ToDateTime(new TimeOnly(9, 0), DateTimeKind.Local));
                vm.Items.Add(new ReminderResponse($"past-{i:D2}", $"Past {i}", due, "09:00", TimeZoneInfo.Local.Id, null, null, true, due, due, due));
            }
            for (var i = 0; i < 15; i++)
            {
                var due = new DateTimeOffset(today.AddDays(i + 1).ToDateTime(new TimeOnly(10, 0), DateTimeKind.Local));
                vm.Items.Add(new ReminderResponse($"active-{i:D2}", $"Active {i}", due, "10:00", TimeZoneInfo.Local.Id, null, null, false, null, due, due));
            }
            vm.RebuildRows();

            var factory = new FrameworkElementFactory(typeof(System.Windows.Controls.Border));
            factory.SetValue(FrameworkElement.HeightProperty, 40.0);
            var list = new System.Windows.Controls.ItemsControl
            {
                ItemsSource = vm.NonRecurringRows,
                ItemTemplate = new DataTemplate { VisualTree = factory },
            };
            var scrollViewer = new System.Windows.Controls.ScrollViewer
            {
                Width = 300,
                Height = 200,
                Content = list,
            };

            string? anchorKey = null;
            double anchorY = 0;
            vm.BeforeRowsChanged += _ =>
            {
                (anchorKey, anchorY) = MainWindow.CaptureTopVisibleRowAnchor(scrollViewer, list);
            };
            vm.AfterRowsChanged += _ =>
            {
                scrollViewer.UpdateLayout();
                MainWindow.TryRestoreRowAnchor(scrollViewer, anchorKey, anchorY, out double _, list).ShouldBeTrue();
            };

            using var source = new HwndSource(new HwndSourceParameters("scroll-anchor-test")
            {
                Width = 320,
                Height = 220,
            });
            source.RootVisual = scrollViewer;
            scrollViewer.ApplyTemplate();
            scrollViewer.UpdateLayout();

            // Scroll down so active-03 is near the top of the viewport
            scrollViewer.ScrollToVerticalOffset(120);
            scrollViewer.UpdateLayout();

            var (expectedKey, expectedY) = MainWindow.CaptureTopVisibleRowAnchor(scrollViewer, list);
            expectedKey.ShouldBe("rem:active-03");

            // Enabling Show completed prepends 20 past rows (800px) and keeps active-03 anchored at the exact same Y
            vm.ShowCompletedReminders = true;
            scrollViewer.VerticalOffset.ShouldBe(920, tolerance: 1.0);
            var (afterToggleKey, afterToggleY) = MainWindow.CaptureTopVisibleRowAnchor(scrollViewer, list);
            afterToggleKey.ShouldBe(expectedKey);
            Math.Abs(afterToggleY - expectedY).ShouldBeLessThan(1.0);

            // Loading 20 older past rows (another 800px) also preserves the anchored row position
            vm.LoadMorePastRowsCommand.Execute(null);
            scrollViewer.VerticalOffset.ShouldBe(1720, tolerance: 1.0);
            var (afterPrependKey, afterPrependY) = MainWindow.CaptureTopVisibleRowAnchor(scrollViewer, list);
            afterPrependKey.ShouldBe(expectedKey);
            Math.Abs(afterPrependY - expectedY).ShouldBeLessThan(1.0);
        });
    }

    [Fact]
    public void ColourPickerButton_converts_hsv_hex_and_syncs_custom_colours_to_SettingsViewModel_and_disk()
    {
        // Pure math round-trip checks
        ColourPickerButton.TryParseHex("#2563eb", out var parsed).ShouldBeTrue();
        var (h, s, v) = ColourPickerButton.ColorToHsv(parsed);
        var roundTripped = ColourPickerButton.HsvToColor(h, s, v);
        roundTripped.R.ShouldBe(parsed.R);
        roundTripped.G.ShouldBe(parsed.G);
        roundTripped.B.ShouldBe(parsed.B);

        ColourPickerButton.TryParseHex("0f0", out var shortGreen).ShouldBeTrue();
        ColourPickerButton.FormatHex(shortGreen).ShouldBe("#00FF00");
        ColourPickerButton.TryParseHex("not-a-hex", out _).ShouldBeFalse();

        var tempPath = Path.Combine(Path.GetTempPath(), $"pcconnect_colour_picker_{Guid.NewGuid():N}.json");
        try
        {
            RunOnSta(() =>
            {
                using var http = new HttpClient(new StubHandler(_ =>
                    Task.FromResult(JsonResponse(HttpStatusCode.OK, new Page<DeviceResponse>([], null)))));
                var client = new PcConnectClient(http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, new InMemoryTokenStore());
                var settings = new CompanionSettings(NullLogger<CompanionSettings>.Instance, tempPath);
                var devices = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance);
                var startup = new StartupRegistration(NullLogger<StartupRegistration>.Instance);
                var vm = new SettingsViewModel(client, settings, startup, devices, NullLogger<SettingsViewModel>.Instance);
                vm.Load();

                vm.IsCustomTextColour.ShouldBeFalse();
                vm.IsCustomBackgroundColour.ShouldBeFalse();

                var fgPicker = new ColourPickerButton { DataContext = vm };
                fgPicker.SetBinding(ColourPickerButton.ColourHexProperty, new Binding(nameof(SettingsViewModel.ReminderForeground)) { Mode = BindingMode.TwoWay });
                fgPicker.SetBinding(ColourPickerButton.IsCustomSelectedProperty, new Binding(nameof(SettingsViewModel.IsCustomTextColour)) { Mode = BindingMode.OneWay });

                var bgPicker = new ColourPickerButton { DataContext = vm };
                bgPicker.SetBinding(ColourPickerButton.ColourHexProperty, new Binding(nameof(SettingsViewModel.ReminderBackground)) { Mode = BindingMode.TwoWay });
                bgPicker.SetBinding(ColourPickerButton.IsCustomSelectedProperty, new Binding(nameof(SettingsViewModel.IsCustomBackgroundColour)) { Mode = BindingMode.OneWay });

                using var source = new HwndSource(new HwndSourceParameters("colour-picker-test")
                {
                    Width = 100,
                    Height = 60,
                });
                source.RootVisual = fgPicker;
                fgPicker.ApplyTemplate();
                fgPicker.UpdateLayout();

                fgPicker.HexBox.Text = "#33AA55";
                vm.ReminderForeground.ShouldBe("#33AA55");
                vm.IsCustomTextColour.ShouldBeTrue();
                fgPicker.IsCustomSelected.ShouldBeTrue();

                source.RootVisual = bgPicker;
                bgPicker.ApplyTemplate();
                bgPicker.UpdateLayout();

                bgPicker.HexBox.Text = "#1A2233";
                vm.ReminderBackground.ShouldBe("#1A2233");
                vm.IsCustomBackgroundColour.ShouldBeTrue();
                bgPicker.IsCustomSelected.ShouldBeTrue();

                // Choosing a preset resets custom indicator back to false
                vm.PickTextColourCommand.Execute("#F8FAFC");
                vm.IsCustomTextColour.ShouldBeFalse();
                fgPicker.IsCustomSelected.ShouldBeFalse();

                settings.Flush();
            });

            var reloaded = new CompanionSettings(NullLogger<CompanionSettings>.Instance, tempPath);
            reloaded.ReminderForeground.ShouldBe("#F8FAFC");
            reloaded.ReminderBackground.ShouldBe("#1A2233");
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Fact]
    public async Task DevicesViewModel_IsRenameChanged_tracks_selected_device_name_edits()
    {
        var pc = new DeviceResponse("pc-1", "STUDY-PC", "windows", "Windows 11", "5.0.0", "active", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, [], []);
        using var http = new HttpClient(new StubHandler(_ =>
            Task.FromResult(JsonResponse(HttpStatusCode.OK, new Page<DeviceResponse>([pc], null)))));
        var client = new PcConnectClient(http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, new InMemoryTokenStore());
        var devices = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance);

        await devices.LoadAsync();
        devices.SelectedDevice.ShouldNotBeNull();
        devices.IsRenameChanged.ShouldBeFalse();

        devices.RenameTo = "OFFICE-PC";
        devices.IsRenameChanged.ShouldBeTrue();

        devices.RenameTo = "   ";
        devices.IsRenameChanged.ShouldBeFalse();

        devices.RenameTo = "STUDY-PC";
        devices.IsRenameChanged.ShouldBeFalse();
    }

    [Fact]
    public void BuildReopenContextMenu_shows_Mark_as_incomplete_and_resolves_KeepOverdue()
    {
        RunOnSta(() =>
        {
            var tcs = new TaskCompletionSource<ReopenChoice>();
            var menu = MainWindow.BuildReopenContextMenu(tcs);

            var items = menu.Items.OfType<System.Windows.Controls.MenuItem>().ToList();
            items.Select(i => i.Header as string).ShouldBe(["Reschedule for today", "Mark as incomplete"]);

            items[1].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
            tcs.Task.IsCompleted.ShouldBeTrue();
            tcs.Task.Result.ShouldBe(ReopenChoice.KeepOverdue);
        });
    }

    [Fact]
    public async Task PcConnectRealtimeClient_supports_both_sync_and_async_ServiceProvider_disposal()
    {
        using var http = new HttpClient(new StubHandler(_ =>
            Task.FromResult(JsonResponse(HttpStatusCode.OK, new Page<ReminderResponse>([], null)))));
        var client = new PcConnectClient(http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, new InMemoryTokenStore());

        // Synchronous ServiceProvider.Dispose() must not throw InvalidOperationException
        using (var syncProvider = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
                   .AddSingleton(client)
                   .AddSingleton<Microsoft.Extensions.Logging.ILogger<PcConnectRealtimeClient>>(NullLogger<PcConnectRealtimeClient>.Instance)
                   .AddSingleton<PcConnectRealtimeClient>()
                   .BuildServiceProvider())
        {
            _ = syncProvider.GetRequiredService<PcConnectRealtimeClient>();
        }

        // Asynchronous ServiceProvider.DisposeAsync() must also complete cleanly
        await using (var asyncProvider = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
                         .AddSingleton(client)
                         .AddSingleton<Microsoft.Extensions.Logging.ILogger<PcConnectRealtimeClient>>(NullLogger<PcConnectRealtimeClient>.Instance)
                         .AddSingleton<PcConnectRealtimeClient>()
                         .BuildServiceProvider())
        {
            _ = asyncProvider.GetRequiredService<PcConnectRealtimeClient>();
        }
    }

    [Fact]
    public void ShellViewModel_ResetTransientWindowState_resets_page_show_done_and_bulk_selection()
    {
        using var http = new HttpClient(new StubHandler(_ =>
            Task.FromResult(JsonResponse(HttpStatusCode.OK, new Page<ReminderResponse>([], null)))));
        var client = new PcConnectClient(http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, new InMemoryTokenStore());
        var realtime = new PcConnectRealtimeClient(client, NullLogger<PcConnectRealtimeClient>.Instance);
        var settings = new CompanionSettings(NullLogger<CompanionSettings>.Instance, Path.Combine(Path.GetTempPath(), $"pcconnect_reset_{Guid.NewGuid():N}.json"));
        var devices = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance, settings: settings);
        var reminders = new RemindersViewModel(client, devices, NullLogger<RemindersViewModel>.Instance, settings: settings);
        var account = new AccountViewModel(client, NullLogger<AccountViewModel>.Instance);
        var startup = new StartupRegistration(NullLogger<StartupRegistration>.Instance);
        var settingsVm = new SettingsViewModel(client, settings, startup, devices, NullLogger<SettingsViewModel>.Instance);
        var pipe = new PCConnect.Agent.Execution.ProvisioningPipeClient(
            NullLogger<PCConnect.Agent.Execution.ProvisioningPipeClient>.Instance,
            pipeName: $"pcconnect-test-pipe-{Guid.NewGuid():N}",
            connectTimeout: TimeSpan.FromMilliseconds(15));
        var shell = new ShellViewModel(client, realtime, settings, pipe, devices, reminders, account, settingsVm, NullLogger<ShellViewModel>.Instance);

        reminders.Initialise();
        var due = DateTimeOffset.UtcNow.AddHours(2);
        reminders.Items.Add(new ReminderResponse("rem-reset-1", "Test item", due, "12:00", "UTC", null, null, false, null, due, due));
        reminders.RebuildRows();

        shell.Page = CompanionPage.Reminders;
        shell.IsAccountMenuOpen = true;
        shell.IsEventDetailOpen = true;
        devices.IsLogOpen = true;
        reminders.ShowCompletedReminders = true;
        reminders.IsSelectionMode = true;
        reminders.Rows.Single().IsChecked = true;
        reminders.HasCheckedRows.ShouldBeTrue();

        shell.ResetTransientWindowState();

        shell.Page.ShouldBe(CompanionPage.ThisPc);
        shell.IsAccountMenuOpen.ShouldBeFalse();
        shell.IsEventDetailOpen.ShouldBeFalse();
        devices.IsLogOpen.ShouldBeFalse();
        reminders.ShowCompletedReminders.ShouldBeFalse();
        reminders.IsSelectionMode.ShouldBeFalse();
        reminders.HasCheckedRows.ShouldBeFalse();
    }

    [Fact]
    public void Client_version_helpers_handle_prerelease_suffixes_case_and_safe_download_urls()
    {
        var discovery = new DiscoveryResponse(
            "2.0.0",
            "wss://pcconnect.adamdeveloping.co.uk/rt",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Desktop"] = "5.0.0" },
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Desktop"] = "5.1.0" },
            new Dictionary<string, DateTimeOffset?>(),
            ["reminders.targets"],
            DateTimeOffset.UtcNow,
            ClientDownloadUrls: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Desktop"] = "https://pcconnect.adamdeveloping.co.uk/download",
            });

        PcConnectClient.IsBelowMinimum(discovery, "desktop", "5.0.0-debug").ShouldBeFalse();
        PcConnectClient.IsBelowMinimum(discovery, "desktop", "4.9.9-test").ShouldBeTrue();
        PcConnectClient.IsUpdateAvailable(discovery, "desktop", "5.0.0-debug").ShouldBeTrue();
        PcConnectClient.IsUpdateAvailable(discovery, "desktop", "5.1.0-test+sha").ShouldBeFalse();
        PcConnectClient.IsUpdateAvailable(discovery, "desktop", "5.1").ShouldBeFalse();
        PcConnectClient.GetRecommendedVersion(discovery, "desktop").ShouldBe("5.1.0");
        PcConnectClient.GetSafeDownloadUrl(discovery, "desktop", "https://fallback.example/dl")
            .ShouldBe("https://pcconnect.adamdeveloping.co.uk/download");

        var unsafeDiscovery = discovery with
        {
            ClientDownloadUrls = new Dictionary<string, string>
            {
                ["desktop"] = "javascript:alert(1)",
                ["mobile"] = "http://insecure.example/app.apk",
            },
        };
        PcConnectClient.GetSafeDownloadUrl(unsafeDiscovery, "desktop", "https://fallback.example/dl")
            .ShouldBe("https://fallback.example/dl");
        PcConnectClient.GetSafeDownloadUrl(unsafeDiscovery, "mobile", "https://play.google.com/store")
            .ShouldBe("https://play.google.com/store");
    }

    [Fact]
    public async Task Shell_detects_non_forceful_updates_persists_dismissal_per_version_and_resets_on_manual_check()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"pcconnect_update_dismiss_{Guid.NewGuid():N}.json");
        try
        {
            var recommended = "5.1.0";
            using var http = new HttpClient(new StubHandler(req =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path.EndsWith("/meta/discovery", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(JsonResponse(HttpStatusCode.OK, new DiscoveryResponse(
                        "2.0.0",
                        "https://pcconnect.adamdeveloping.co.uk/rt",
                        new Dictionary<string, string> { ["desktop"] = "5.0.0" },
                        new Dictionary<string, string> { ["desktop"] = recommended },
                        new Dictionary<string, DateTimeOffset?>(),
                        ["reminders.targets"],
                        DateTimeOffset.UtcNow,
                        ClientDownloadUrls: new Dictionary<string, string>
                        {
                            ["desktop"] = "https://pcconnect.adamdeveloping.co.uk/download",
                        })));
                }

                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new Page<DeviceResponse>([], null)));
            }));

            var client = new PcConnectClient(
                http,
                new PcConnectClientOptions
                {
                    BaseAddress = "https://pcconnect.adamdeveloping.co.uk",
                    ClientVersion = "5.0.0",
                },
                new InMemoryTokenStore());
            var realtime = new PcConnectRealtimeClient(client, NullLogger<PcConnectRealtimeClient>.Instance);
            var settings = new CompanionSettings(NullLogger<CompanionSettings>.Instance, tempPath);
            var devices = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance, settings: settings);
            var reminders = new RemindersViewModel(client, devices, NullLogger<RemindersViewModel>.Instance, settings: settings);
            var account = new AccountViewModel(client, NullLogger<AccountViewModel>.Instance);
            var startup = new StartupRegistration(NullLogger<StartupRegistration>.Instance);
            var settingsVm = new SettingsViewModel(client, settings, startup, devices, NullLogger<SettingsViewModel>.Instance);
            var pipe = new PCConnect.Agent.Execution.ProvisioningPipeClient(
                NullLogger<PCConnect.Agent.Execution.ProvisioningPipeClient>.Instance,
                pipeName: $"pcconnect-test-pipe-{Guid.NewGuid():N}",
                connectTimeout: TimeSpan.FromMilliseconds(15));
            var shell = new ShellViewModel(client, realtime, settings, pipe, devices, reminders, account, settingsVm, NullLogger<ShellViewModel>.Instance);

            await shell.InitialiseAsync();

            shell.IsUpdateRequired.ShouldBeFalse();
            shell.IsUpdateAvailable.ShouldBeTrue();
            shell.AvailableUpdateVersion.ShouldBe("5.1.0");
            shell.IsUpdateBannerVisible.ShouldBeTrue();
            shell.UpdateNotice.ShouldContain("5.1.0");
            settingsVm.HasUpdateAction.ShouldBeTrue();
            settingsVm.UpdateStatusSummary.ShouldContain("5.1.0");

            // Dismissing hides 5.1.0 non-forcefully and persists it across reloads.
            shell.DismissUpdateBannerCommand.Execute(null);
            shell.IsUpdateBannerVisible.ShouldBeFalse();
            settings.DismissedUpdateVersion.ShouldBe("5.1.0");

            var reloaded = new CompanionSettings(NullLogger<CompanionSettings>.Instance, tempPath);
            reloaded.DismissedUpdateVersion.ShouldBe("5.1.0");

            // Manual check from Settings re-surfaces the dismissed update.
            await settingsVm.CheckForUpdatesCommand.ExecuteAsync(null);
            shell.IsUpdateBannerVisible.ShouldBeTrue();
            settings.DismissedUpdateVersion.ShouldBeEmpty();

            // Dismiss 5.1.0 again, then publish 5.2.0 -> banner automatically re-appears.
            shell.DismissUpdateBannerCommand.Execute(null);
            shell.IsUpdateBannerVisible.ShouldBeFalse();
            recommended = "5.2.0";
            await shell.CheckForUpdatesAsync(manual: false);
            shell.AvailableUpdateVersion.ShouldBe("5.2.0");
            shell.IsUpdateBannerVisible.ShouldBeTrue();
            shell.IsUpdatePromptOpen.ShouldBeTrue();
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    [Fact]
    public async Task DesktopSelfUpdater_verifies_mz_header_and_sha256_and_rejects_tampered_files()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"pcconnect_updater_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var fakeExePath = Path.Combine(tempDir, "PCConnect-Setup-5.1.0.exe");
            var fakeExeBytes = new byte[128];
            fakeExeBytes[0] = (byte)'M';
            fakeExeBytes[1] = (byte)'Z';
            fakeExeBytes[10] = 0x42;
            await File.WriteAllBytesAsync(fakeExePath, fakeExeBytes);
            var validHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(fakeExeBytes));

            // Matching MZ + SHA-256 passes.
            await DesktopSelfUpdater.VerifyDownloadedInstallerAsync(fakeExePath, validHash);

            // Wrong SHA-256 is rejected.
            await Should.ThrowAsync<InvalidOperationException>(() =>
                DesktopSelfUpdater.VerifyDownloadedInstallerAsync(fakeExePath, new string('0', 64)));

            // HTML error response (no MZ magic header) is rejected even without SHA-256.
            var htmlPath = Path.Combine(tempDir, "not-an-exe.exe");
            await File.WriteAllTextAsync(htmlPath, "<html>404 Not Found - This is not a valid Windows PE executable file at all.</html>");
            await Should.ThrowAsync<InvalidOperationException>(() =>
                DesktopSelfUpdater.VerifyDownloadedInstallerAsync(htmlPath, expectedSha256: null));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, object payload) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, WebJson), Encoding.UTF8, "application/json"),
        };

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }
}
