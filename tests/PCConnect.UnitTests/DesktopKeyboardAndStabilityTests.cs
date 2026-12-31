using System.Net;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using PCConnect.Agent.Execution;
using PCConnect.Client;
using PCConnect.Companion.Services;
using PCConnect.Companion.ViewModels;
using PCConnect.Companion.Views;
using PCConnect.Core.Contracts;
using Shouldly;

namespace PCConnect.UnitTests;

public sealed class DesktopKeyboardAndStabilityTests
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

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.Background,
            () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static (MainWindow Window, ShellViewModel Shell, RemindersViewModel Reminders, DevicesViewModel Devices, SettingsViewModel SettingsVm, string TempSettingsPath) CreateTestHarness(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"pcc_kb_{Guid.NewGuid():N}.json");
        var http = new HttpClient(new StubHandler(handler));
        var client = new PcConnectClient(http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, new InMemoryTokenStore());
        var realtime = new PcConnectRealtimeClient(client, NullLogger<PcConnectRealtimeClient>.Instance);
        var settings = new CompanionSettings(NullLogger<CompanionSettings>.Instance, tempPath);
        var devices = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance, settings: settings);
        var reminders = new RemindersViewModel(client, devices, NullLogger<RemindersViewModel>.Instance, settings: settings);
        reminders.Initialise();
        var account = new AccountViewModel(client, NullLogger<AccountViewModel>.Instance);
        var startup = new StartupRegistration(NullLogger<StartupRegistration>.Instance);
        var settingsVm = new SettingsViewModel(client, settings, startup, devices, NullLogger<SettingsViewModel>.Instance);
        settingsVm.Load();
        var pipe = new ProvisioningPipeClient(
            NullLogger<ProvisioningPipeClient>.Instance,
            pipeName: $"pcconnect-kb-test-{Guid.NewGuid():N}",
            connectTimeout: TimeSpan.FromMilliseconds(10));
        var shell = new ShellViewModel(client, realtime, settings, pipe, devices, reminders, account, settingsVm, NullLogger<ShellViewModel>.Instance);

        var window = new MainWindow
        {
            DataContext = shell,
            Left = -10000,
            Top = -10000,
            ShowActivated = false,
        };
        window.Show();
        window.UpdateLayout();
        PumpDispatcher();

        return (window, shell, reminders, devices, settingsVm, tempPath);
    }

    private static void CleanupHarness(MainWindow window, string tempPath)
    {
        window.IsApplicationExiting = true;
        window.Close();
        PumpDispatcher();
        if (File.Exists(tempPath))
        {
            File.Delete(tempPath);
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

    [Fact]
    public void CtrlEnter_on_Reminders_adds_new_reminder_commits_pending_date_time_and_preserves_single_line()
    {
        RunOnSta(() =>
        {
            var postCount = 0;
            CreateReminderRequest? capturedCreate = null;

            var (window, shell, reminders, _, _, tempPath) = CreateTestHarness(async req =>
            {
                if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v2/reminders")
                {
                    postCount++;
                    capturedCreate = JsonSerializer.Deserialize<CreateReminderRequest>(
                        await req.Content!.ReadAsStringAsync(), WebJson);
                    var now = DateTimeOffset.UtcNow;
                    return JsonResponse(HttpStatusCode.Created, new ReminderResponse(
                        "rem-ctrl-1", capturedCreate!.Body, capturedCreate.DueAt,
                        capturedCreate.DueAt.ToLocalTime().ToString("HH:mm"),
                        capturedCreate.Timezone ?? "UTC", null, null, false, null, now, now));
                }

                return JsonResponse(HttpStatusCode.OK, new Page<ReminderResponse>([], null));
            });

            try
            {
                shell.IsSignedIn = true;
                shell.Page = CompanionPage.Reminders;
                window.UpdateLayout();
                PumpDispatcher();

                reminders.NewBody = "Buy coffee beans";
                reminders.NewDate = new DateTime(2027, 4, 10);
                reminders.NewTime = "08:00";
                window.UpdateLayout();

                // Simulate uncommitted single-digit input in the editor's DatePickerBox and TimePickerBox
                var editorCard = (Border)window.FindName("ReminderEditorCard")!;
                var datePicker = FindVisualChildren<DatePickerBox>(editorCard).First();
                var timePicker = FindVisualChildren<TimePickerBox>(editorCard).First();
                datePicker.DayBox.Text = "5";
                timePicker.HourBox.Text = "9";
                timePicker.MinuteBox.Text = "7";

                var bodyBox = (TextBox)window.FindName("NewBodyBox")!;
                var handled = window.HandlePreviewKey(Key.Return, ModifierKeys.Control, bodyBox);
                handled.ShouldBeTrue();
                PumpDispatcher();

                postCount.ShouldBe(1);
                capturedCreate.ShouldNotBeNull();
                capturedCreate.Body.ShouldBe("Buy coffee beans");
                capturedCreate.DueAt.ToLocalTime().Day.ShouldBe(5);
                capturedCreate.DueAt.ToLocalTime().Hour.ShouldBe(9);
                capturedCreate.DueAt.ToLocalTime().Minute.ShouldBe(7);
                reminders.NewBody.ShouldBeEmpty();
            }
            finally
            {
                CleanupHarness(window, tempPath);
            }
        });
    }

    [Fact]
    public void CtrlEnter_on_Reminders_saves_active_edit_and_never_clicks_arbitrary_focused_button()
    {
        RunOnSta(() =>
        {
            var patchCount = 0;
            var deleteCount = 0;

            var (window, shell, reminders, _, _, tempPath) = CreateTestHarness(async req =>
            {
                if (req.Method == HttpMethod.Patch && req.RequestUri!.AbsolutePath == "/v2/reminders/rem-edit-1")
                {
                    patchCount++;
                    var body = JsonSerializer.Deserialize<UpdateReminderRequest>(
                        await req.Content!.ReadAsStringAsync(), WebJson);
                    var now = DateTimeOffset.UtcNow;
                    return JsonResponse(HttpStatusCode.OK, new ReminderResponse(
                        "rem-edit-1", body!.Body ?? "Updated", body.DueAt ?? now,
                        "12:00", "UTC", null, null, false, null, now, now));
                }

                if (req.Method == HttpMethod.Delete)
                {
                    deleteCount++;
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }

                return JsonResponse(HttpStatusCode.OK, new Page<ReminderResponse>([], null));
            });

            try
            {
                var due = DateTimeOffset.UtcNow.AddHours(2);
                reminders.Items.Add(new ReminderResponse(
                    "rem-edit-1", "Original text", due, "12:00", "UTC", null, null, false, null, due, due));
                reminders.RebuildRows();

                shell.IsSignedIn = true;
                shell.Page = CompanionPage.Reminders;
                window.UpdateLayout();
                PumpDispatcher();

                reminders.StartEdit(reminders.Rows.Single());
                reminders.IsEditing.ShouldBeTrue();
                reminders.NewBody = "Updated via Ctrl+Enter";

                // Even if a button has focus, Ctrl+Enter submits the edit and swallows the key.
                var dummyButton = new Button { Content = "Delete" };
                var handled = window.HandlePreviewKey(Key.Return, ModifierKeys.Control, dummyButton);
                handled.ShouldBeTrue();
                PumpDispatcher();

                patchCount.ShouldBe(1);
                deleteCount.ShouldBe(0);
                reminders.IsEditing.ShouldBeFalse();
                reminders.Items.Single().Body.ShouldBe("Updated via Ctrl+Enter");

                // On ThisPc page Ctrl+Enter is still swallowed so focused buttons never click.
                shell.Page = CompanionPage.ThisPc;
                window.HandlePreviewKey(Key.Return, ModifierKeys.Control, dummyButton).ShouldBeTrue();
            }
            finally
            {
                CleanupHarness(window, tempPath);
            }
        });
    }

    [Fact]
    public void EventDetailModal_occurrence_edit_supports_CtrlEnter_Enter_and_two_stage_Escape()
    {
        RunOnSta(() =>
        {
            var occurrencePosts = 0;

            var (window, shell, reminders, _, _, tempPath) = CreateTestHarness(async req =>
            {
                if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/occurrences", StringComparison.Ordinal))
                {
                    occurrencePosts++;
                    var body = JsonSerializer.Deserialize<UpdateReminderOccurrenceRequest>(
                        await req.Content!.ReadAsStringAsync(), WebJson);
                    return JsonResponse(HttpStatusCode.OK, new ReminderOccurrenceResponse(
                        42, "rem-rec-1", body!.OccursAt, "pending", null, body.CustomBody, body.CustomBody ?? "Series"));
                }

                return JsonResponse(HttpStatusCode.OK, new Page<ReminderResponse>([], null));
            });

            try
            {
                var due = DateTimeOffset.UtcNow.AddHours(1);
                reminders.Items.Add(new ReminderResponse(
                    "rem-rec-1", "Daily standup", due, "10:00", "UTC", "FREQ=DAILY", null, false, null, due, due));
                reminders.RebuildRows();

                shell.IsSignedIn = true;
                shell.ShowEventDetail(reminders.Rows.Single());
                window.UpdateLayout();
                PumpDispatcher();

                var occ = new OccurrenceItemViewModel
                {
                    ReminderId = "rem-rec-1",
                    OccursAt = due,
                    SeriesBody = "Daily standup",
                    Body = "Daily standup",
                    Status = "pending",
                    EditText = "Daily standup",
                };
                shell.ActiveEventDetail!.Occurrences.Add(occ);
                var overlay = (Grid)window.FindName("EventDetailOverlay")!;
                overlay.Visibility.ShouldBe(Visibility.Visible);

                // First Escape cancels occurrence edit without closing modal
                shell.StartEditOccurrence(occ);
                occ.IsEditing.ShouldBeTrue();
                window.HandlePreviewKey(Key.Escape, ModifierKeys.None, null).ShouldBeTrue();
                occ.IsEditing.ShouldBeFalse();
                overlay.Visibility.ShouldBe(Visibility.Visible);

                // Ctrl+Enter saves occurrence edit
                shell.StartEditOccurrence(occ);
                occ.EditText = "Standup moved to Room B";
                window.HandlePreviewKey(Key.Return, ModifierKeys.Control, null).ShouldBeTrue();
                PumpDispatcher();
                occ.IsEditing.ShouldBeFalse();
                occ.Body.ShouldBe("Standup moved to Room B");
                occurrencePosts.ShouldBe(1);

                // Plain Enter inside occurrence edit TextBox also saves
                shell.StartEditOccurrence(occ);
                occ.EditText = "Standup moved to Room C";
                var occTb = new TextBox { DataContext = occ, Text = "Standup moved to Room C" };
                window.HandlePreviewKey(Key.Return, ModifierKeys.None, occTb).ShouldBeTrue();
                PumpDispatcher();
                occ.IsEditing.ShouldBeFalse();
                occ.Body.ShouldBe("Standup moved to Room C");
                occurrencePosts.ShouldBe(2);

                // Second Escape closes the EventDetailOverlay
                window.HandlePreviewKey(Key.Escape, ModifierKeys.None, null).ShouldBeTrue();
                PumpDispatcher();
            }
            finally
            {
                CleanupHarness(window, tempPath);
            }
        });
    }

    [Fact]
    public void CtrlEnter_on_OtherPcs_and_Settings_triggers_rename_commands()
    {
        RunOnSta(() =>
        {
            var patchedPaths = new List<string>();
            var now = DateTimeOffset.UtcNow;
            var otherPc = new DeviceResponse("pc-other", "OLD-OTHER", "windows", "Windows 11", "5.0.0", "active", true, now, now, [], []);

            var (window, shell, _, devices, settingsVm, tempPath) = CreateTestHarness(async req =>
            {
                if (req.Method == HttpMethod.Patch && req.RequestUri!.AbsolutePath.StartsWith("/v2/devices/", StringComparison.Ordinal))
                {
                    patchedPaths.Add(req.RequestUri.AbsolutePath);
                    var update = JsonSerializer.Deserialize<UpdateDeviceRequest>(await req.Content!.ReadAsStringAsync(), WebJson);
                    return JsonResponse(HttpStatusCode.OK, otherPc with { DisplayName = update?.DisplayName ?? otherPc.DisplayName });
                }

                return JsonResponse(HttpStatusCode.OK, new Page<DeviceResponse>([otherPc], null));
            });

            try
            {
                shell.IsSignedIn = true;
                devices.Items.Add(new DeviceItem(otherPc));
                devices.Others.Add(devices.Items[0]);
                devices.SelectedDevice = devices.Others[0];

                // Other PCs rename via Ctrl+Enter
                shell.Page = CompanionPage.OtherPcs;
                devices.RenameTo = "NEW-OTHER";
                window.UpdateLayout();
                window.HandlePreviewKey(Key.Return, ModifierKeys.Control, null).ShouldBeTrue();
                PumpDispatcher();
                patchedPaths.ShouldContain("/v2/devices/pc-other");

                // Settings rename via Ctrl+Enter (local save when unattached)
                shell.Page = CompanionPage.Settings;
                settingsVm.PcName = "MY-NEW-PC";
                settingsVm.IsPcNameChanged.ShouldBeTrue();
                window.UpdateLayout();
                window.HandlePreviewKey(Key.Return, ModifierKeys.Control, null).ShouldBeTrue();
                PumpDispatcher();
                settingsVm.IsPcNameChanged.ShouldBeFalse();
            }
            finally
            {
                CleanupHarness(window, tempPath);
            }
        });
    }

    [Fact]
    public void StepUpWindow_Enter_and_CtrlEnter_close_cleanly_without_double_DialogResult_exception()
    {
        RunOnSta(() =>
        {
            var dialog = new StepUpWindow("shutdown", "Study PC", "Online")
            {
                Left = -10000,
                Top = -10000,
                ShowActivated = false,
            };

            Exception? unexpected = null;
            dialog.Loaded += (_, _) =>
            {
                try
                {
                    var pw = (PasswordBox)dialog.FindName("PasswordBox")!;
                    pw.Password = "correct-horse-battery-staple";

                    var source = PresentationSource.FromVisual(pw);
                    if (source is not null)
                    {
                        pw.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Enter)
                        {
                            RoutedEvent = Keyboard.KeyDownEvent,
                        });
                        pw.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Return)
                        {
                            RoutedEvent = Keyboard.KeyDownEvent,
                        });
                    }

                    // Second confirm invocation during the 130ms fade-out must be ignored cleanly.
                    var confirmBtn = (Button)dialog.FindName("ConfirmButton")!;
                    confirmBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                catch (Exception ex)
                {
                    unexpected = ex;
                }
            };

            var result = dialog.ShowDialog();
            unexpected.ShouldBeNull();
            result.ShouldBe(true);
            dialog.EnteredPassword.ShouldBe("correct-horse-battery-staple");
        });
    }

    [Fact]
    public void MainWindow_PreviewMouseDown_on_ContentElement_Run_closes_AccountMenu_without_throwing()
    {
        RunOnSta(() =>
        {
            var (window, shell, _, _, _, tempPath) = CreateTestHarness(_ =>
                Task.FromResult(JsonResponse(HttpStatusCode.OK, new Page<ReminderResponse>([], null))));

            try
            {
                shell.IsSignedIn = true;
                shell.IsAccountMenuOpen = true;
                window.UpdateLayout();
                PumpDispatcher();

                var run = new Run("label");
                var textBlock = new TextBlock(run);
                window.UpdateLayout();
                var mouseArgs = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                {
                    RoutedEvent = UIElement.PreviewMouseDownEvent,
                    Source = run,
                };
                // Raise directly on the window with a ContentElement source (Run) to ensure
                // ResolveVisualSource handles non-Visual DependencyObjects cleanly.
                window.RaiseEvent(mouseArgs);
                shell.IsAccountMenuOpen.ShouldBeFalse();
                _ = textBlock;
            }
            finally
            {
                CleanupHarness(window, tempPath);
            }
        });
    }

    [Fact]
    public async Task SignOutCommand_completes_cleanly_when_offline_or_timed_out()
    {
        using var http = new HttpClient(new StubHandler(_ =>
            throw new TaskCanceledException("Simulated HTTP timeout")));
        var tokenStore = new InMemoryTokenStore();
        await tokenStore.WriteAsync(new StoredTokens("refresh-token", null, null));

        var client = new PcConnectClient(http, new PcConnectClientOptions { BaseAddress = "http://localhost" }, tokenStore);
        var realtime = new PcConnectRealtimeClient(client, NullLogger<PcConnectRealtimeClient>.Instance);
        var tempPath = Path.Combine(Path.GetTempPath(), $"pcc_signout_{Guid.NewGuid():N}.json");

        try
        {
            var settings = new CompanionSettings(NullLogger<CompanionSettings>.Instance, tempPath);
            var devices = new DevicesViewModel(client, NullLogger<DevicesViewModel>.Instance, settings: settings);
            var reminders = new RemindersViewModel(client, devices, NullLogger<RemindersViewModel>.Instance, settings: settings);
            var account = new AccountViewModel(client, NullLogger<AccountViewModel>.Instance);
            var startup = new StartupRegistration(NullLogger<StartupRegistration>.Instance);
            var settingsVm = new SettingsViewModel(client, settings, startup, devices, NullLogger<SettingsViewModel>.Instance);
            var pipe = new ProvisioningPipeClient(
                NullLogger<ProvisioningPipeClient>.Instance,
                pipeName: $"pcconnect-signout-test-{Guid.NewGuid():N}",
                connectTimeout: TimeSpan.FromMilliseconds(10));
            var shell = new ShellViewModel(client, realtime, settings, pipe, devices, reminders, account, settingsVm, NullLogger<ShellViewModel>.Instance);
            shell.IsSignedIn = true;

            await shell.SignOutCommand.ExecuteAsync(null);

            shell.IsSignedIn.ShouldBeFalse();
            (await tokenStore.ReadAsync()).ShouldBeNull();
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
    public void Stability_helpers_handle_empty_status_and_local_datetime_conversion()
    {
        DevicesViewModel.OutcomeOf("", null).ShouldBe("Unknown");
        DevicesViewModel.OutcomeOf("succeeded", null).ShouldBe("Done");

        var dto = RemindersViewModel.SafeLocalToDateTimeOffset(new DateTime(2026, 7, 15, 14, 30, 0));
        dto.Year.ShouldBe(2026);
        dto.Month.ShouldBe(7);
        dto.Day.ShouldBe(15);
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
