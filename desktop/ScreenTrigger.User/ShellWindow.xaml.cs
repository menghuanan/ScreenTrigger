using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using ScreenTrigger.Host;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;

namespace ScreenTrigger.User;

public sealed partial class ShellWindow : Window
{
    private readonly UserSession session = new();
    private readonly WorkspaceSurface surface;
    private readonly ExecutionHub hub;
    private readonly WorkView work;
    private readonly MonitorView monitor;
    private readonly ScriptsView scripts;
    private readonly GroupsView groups;
    private readonly RecognitionLabView recognition;
    private readonly LogsView logs;
    private readonly AboutView about;
    private readonly SettingsView settings;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer healthTimer;
    private readonly Task connecting;
    private NavigationViewItem current;
    private int navigationRequest;
    private bool resolvingNavigation;
    private IDisposable? subscription;
    private bool closing, drained, selecting, updatingRunsBar, restartOnExit, windowActive = true;
    private bool changingEngine, polling;
    private int engineGeneration;
    private string? workspaceSession;
    private long displayRevision = -1;
    private readonly HashSet<VirtualKey> heldHotkeys = [];

    internal ShellWindow(Task<HostClient> opening)
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = AppWindowTitleBar.IsCustomizationSupported();
        if (ExtendsContentIntoTitleBar) SetTitleBar(TitleArea);
        AppWindow.Resize(new SizeInt32(1140, 760));

        hub = new ExecutionHub(session);
        surface = new(this, session);
        work = new(session, surface, hub);
        monitor = new(session, surface, hub);
        scripts = new(session, work, hub);
        work.SetScriptsRefresher(async () => { await scripts.Reload(); await work.Reload(scripts.Rows); await monitor.Reload(scripts.Rows); });
        recognition = new(session, surface);
        groups = new(session, surface, OpenDraftInRecognitionLab, OpenSavedTargetInRecognitionLab);
        recognition.SetConditionReceiver(ReceiveConditionFromLabAsync);
        logs = new(session, scripts.NameForId, OpenScriptFromLogsAsync);
        about = new();
        settings = new(session, ChangeEngine);
        settings.BindMigrationHost(WindowNative.GetWindowHandle(this), hub, RequestRestart);

        current = WorkNav;
        Navigation.SelectedItem = current;
        PageHost.Content = work;
        UpdateWorkspaceEnabled(false);

        session.BusyChanged += busy => UpdateWorkspaceEnabled(session.Ready && !busy);
        session.Failed += msg => { Notice.Severity = InfoBarSeverity.Error; Notice.Message = msg; Notice.IsOpen = true; };
        hub.Changed += RefreshActiveRunsBar;
        hub.StateUpdated += _ => RefreshActiveRunsBar();
        Activated += (_, args) =>
        {
            windowActive = args.WindowActivationState != WindowActivationState.Deactivated;
            if (!windowActive) heldHotkeys.Clear();
        };

        healthTimer = DispatcherQueue.CreateTimer();
        healthTimer.Interval = TimeSpan.FromSeconds(1);
        healthTimer.Tick += (_, _) => _ = RefreshHealth();
        AppWindow.Closing += OnClosing;
        connecting = Connect(opening);
    }

    private void UpdateWorkspaceEnabled(bool enabled)
    {
        work.IsEnabled = monitor.IsEnabled = scripts.IsEnabled = groups.IsEnabled = recognition.IsEnabled = enabled;
    }

    internal void RequestRestart()
    {
        restartOnExit = true;
        Close();
    }

    private async Task Connect(Task<HostClient> opening)
    {
        try
        {
            var host = session.Host = await opening;
            if (closing) return;
            host.AttachWindow(surface.Handle);
            subscription = host.Events.Subscribe(Receive);
            host.RecoveryFailed += session.Error;
            host.RecoveryCompleted += Recover;
            settings.Attach(host);
            healthTimer.Start();
            while (session.Busy && !closing) await session.WhenIdle;
            if (!closing) await ChangeEngine("start");
            if (!closing) await ConsumeStartupMigrationNoticeAsync(host);
        }
        catch (Exception e)
        {
            if (closing) return;
            settings.HostUnavailable(e.Message);
            if (e.Message.Contains("[MIGRATION_RECOVERY_REQUIRED]", StringComparison.Ordinal))
                await ApplyNavigationAsync(SettingsNav);
            session.Error(e);
        }
    }

    private async Task ConsumeStartupMigrationNoticeAsync(HostClient host)
    {
        try
        {
            var res = await host.CallAsync(new { op = "consume_migration_notice", consume = true });
            if (!res.TryGetProperty("notice", out var notice) || notice.ValueKind != JsonValueKind.Object) return;
            if (notice.GetProperty("success").GetBoolean())
            {
                string DescribeCount(string field, string label) =>
                    notice.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number &&
                    value.TryGetUInt64(out var count) ? $"{label} {count} 个" : $"{label}数量未知";
                var files = DescribeCount("files_verified", "已校验文件");
                var targets = DescribeCount("targets", "目标");
                var scriptsCount = DescribeCount("scripts", "脚本");
                var backup = notice.TryGetProperty("backup_path", out var bp) && bp.ValueKind == JsonValueKind.String ? bp.GetString() : null;
                Notice.Severity = InfoBarSeverity.Success;
                Notice.Message = $"已完成旧数据迁移（{files} · {targets} · {scriptsCount}）" +
                    (string.IsNullOrEmpty(backup) ? "。" : $"，原 data 已备份至 {backup}。");
                Notice.IsOpen = true;
            }
            else
            {
                var err = notice.TryGetProperty("error", out var e) ? e.GetString() : "未知原因";
                bool rolledBack = notice.TryGetProperty("rolled_back", out var rb) && rb.ValueKind == JsonValueKind.True;
                bool verifiedRb = notice.TryGetProperty("verified_rollback", out var vrb) && vrb.ValueKind == JsonValueKind.True;
                bool retainedOriginal = notice.TryGetProperty("retained_original", out var ro) && ro.ValueKind == JsonValueKind.True;
                Notice.Severity = rolledBack && verifiedRb || retainedOriginal ? InfoBarSeverity.Warning : InfoBarSeverity.Error;
                Notice.Message = rolledBack && verifiedRb
                    ? $"启动前数据迁移失败，已回滚并校验原目录完整：{err}"
                    : retainedOriginal
                        ? $"启动前数据迁移未执行，原数据未改动：{err}"
                        : $"启动前数据迁移异常：{err}";
                Notice.IsOpen = true;
            }
        }
        catch { /* Non-fatal startup notice check. */ }
    }

    private Task ChangeEngine(string op) => session.Run(async () =>
    {
        if (session.Host is not { } host || closing) return;
        if (op == "stop" && (!await ResolveSettingsDraft() || !await scripts.LeaveEditor() || !await groups.Leave() || closing)) return;
        changingEngine = true;
        engineGeneration++;
        settings.BeginChange(op);
        Notice.IsOpen = false;
        try
        {
            if (op == "start") host.Events.BeginStart();
            var status = await host.CallAsync(new { op });
            if (!closing) await ApplyEngineStatus(host, status);
        }
        catch (Exception e)
        {
            if (!closing) { settings.ShowError(e.Message); session.Error(e); }
        }
        finally { changingEngine = false; }
        await RefreshHealth();
    });

    private async Task RefreshHealth()
    {
        if (session.Host is not { } host || changingEngine || polling || closing) return;
        polling = true;
        int generation = engineGeneration;
        try
        {
            var status = await host.CallAsync(new { op = "status" });
            if (!closing && generation == engineGeneration) await ApplyEngineStatus(host, status);
        }
        catch (Exception e) { if (!closing && generation == engineGeneration) settings.ShowError(e.Message); }
        finally { polling = false; }
    }

    private async Task ApplyEngineStatus(HostClient host, JsonElement status)
    {
        settings.ShowStatus(status);
        bool ready = status.GetProperty("state").GetString() == "ready";
        var active = ready ? host.Events.Session : null;
        if (workspaceSession == active) return;

        session.Ready = false;
        heldHotkeys.Clear();
        UpdateWorkspaceEnabled(false);
        if (workspaceSession != null)
        {
            surface.Reset();
            scripts.EndEngineSession();
            groups.EndEngineSession();
            recognition.EndEngineSession();
            work.Reset();
            monitor.Reset();
            hub.Reset();
        }
        workspaceSession = active;
        displayRevision = -1;
        settings.SetPreferences(null, ApplyDisplayConfig, WindowNative.GetWindowHandle(this));
        if (active == null)
        {
            if (!ready) host.Events.End();
            session.Log("引擎已停止");
            logs.HistoryChanged();
            return;
        }
        bool Current() => !closing && workspaceSession == active && host.Events.Session == active;
        try
        {
            var data = await host.RequestCheckedAsync(active, "get_config", new { });
            if (!Current()) return;
            ApplyDisplayConfig(data.GetProperty("config"));
            if (data.TryGetProperty("recovery", out var restored))
            {
                Notice.Severity = InfoBarSeverity.Warning;
                Notice.Message = $"配置损坏，已自动恢复备份修订 {restored.GetProperty("revision")}。";
                Notice.IsOpen = true;
            }
        }
        catch (Exception e) { if (Current()) session.Error(e); }
        if (!Current()) return;
        try
        {
            await scripts.Reload();
            if (Current() && current == WorkNav) await work.Reload(scripts.Rows);
            if (Current() && current == MonitorNav) await monitor.Reload(scripts.Rows);
            if (Current() && current == GroupsNav) await groups.Reload();
            if (Current() && current == RecognitionNav) await recognition.ReloadAsync();
        }
        catch (Exception e) { if (Current()) session.Error(e); }
        if (!Current()) return;
        settings.SetPreferences(host, ApplyDisplayConfig, WindowNative.GetWindowHandle(this));
        session.Ready = true;
        UpdateWorkspaceEnabled(!session.Busy);
        session.Log("引擎已就绪");
        logs.HistoryChanged();
    }

    private void ApplyDisplayConfig(JsonElement config)
    {
        long revision = config.GetProperty("revision").GetInt64();
        if (revision < displayRevision) return;
        displayRevision = revision;
        surface.SetPreviewFrequency(config.GetProperty("capture").GetProperty("preview_hz").GetInt32());
        Root.RequestedTheme = config.GetProperty("general").GetProperty("theme").GetString() switch
        {
            "light" => ElementTheme.Light, "dark" => ElementTheme.Dark, _ => ElementTheme.Default
        };
    }

    private async Task<bool> ResolveSettingsDraft()
    {
        if (settings.Draft is not { } draft) return true;
        await draft.WhenIdle;
        return draft != settings.Draft || !draft.HasChanges || await draft.ResolveChanges();
    }

    private void Receive(EngineEvent evt)
    {
        surface.Receive(evt);
        if (closing) return;
        if (evt.Name == "system_ready") _ = RefreshHealth();
        hub.ApplyEvent(evt);
        if (evt.Name == "script_state_changed") logs.HistoryChanged();
        if (evt.Name == "system_error" && evt.Payload.TryGetProperty("error", out var error))
            session.Error(new InvalidOperationException(error.GetProperty("message").GetString()));
    }

    private void Recover(RecoverySnapshot snapshot)
    {
        hub.ApplyRecovery(snapshot, scripts.NameForId);
        logs.HistoryChanged();
    }

    // --- Active Multi-Root Bar (#15) ---
    private void RefreshActiveRunsBar()
    {
        if (ActiveRunsBar == null) return;
        int count = hub.Active.Count;
        ActiveRunsBar.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (count == 0) return;

        ActiveRunsCount.Text = $"运行中 {count}/{ExecutionHub.MaxConcurrentRoots}";
        updatingRunsBar = true;
        try
        {
            ActiveRunsSelector.ItemsSource = hub.Active.ToList();
            ActiveRunsSelector.SelectedItem = hub.Selected;
        }
        finally { updatingRunsBar = false; }

        var sel = hub.Selected;
        ActiveRunDetail.Text = sel?.CompactSummary ?? "";
        BarDebugButton.Visibility = sel is { Status: "debug_paused", ScriptId: not null } ? Visibility.Visible : Visibility.Collapsed;
        bool canPauseResume = sel != null && sel.Status is "running" or "starting" or "paused";
        BarPauseButton.Visibility = canPauseResume ? Visibility.Visible : Visibility.Collapsed;
        BarPauseButton.Content = sel?.Status == "paused" ? "恢复" : "暂停";
        BarStopButton.IsEnabled = sel != null && sel.Status != "stopping";
        BarStopAllButton.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
        BarStopAllButton.Content = $"全部停止 ({count})";
    }

    private async void ActiveRunChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingRunsBar) return;
        if (ActiveRunsSelector.SelectedItem is ActiveExecution sel)
            await hub.SelectAsync(sel.Id);
    }

    private async void BarPauseResume(object s, RoutedEventArgs e)
    {
        if (hub.Selected is not { } sel) return;
        try { await hub.ControlAsync(sel.Id, sel.Status == "paused" ? "resume_script" : "pause_script"); }
        catch (Exception ex) { session.Error(ex); }
    }

    private async void BarStopSelected(object s, RoutedEventArgs e)
    {
        if (hub.Selected is not { } sel) return;
        BarStopButton.IsEnabled = false;
        try { await hub.ControlAsync(sel.Id, "stop_script"); }
        catch (Exception ex) { session.Error(ex); }
        finally { RefreshActiveRunsBar(); }
    }

    private async void BarStopAll(object s, RoutedEventArgs e)
    {
        BarStopAllButton.IsEnabled = false;
        try { await hub.StopAllAsync(); }
        catch (Exception ex) { session.Error(ex); }
        finally { BarStopAllButton.IsEnabled = true; RefreshActiveRunsBar(); }
    }

    private async void OpenPausedDebug(object s, RoutedEventArgs e)
    {
        if (hub.Selected is not { ScriptId: string scriptId } sel) return;
        try { await JumpToAsync(ScriptsNav, () => scripts.OpenScriptByIdAsync(scriptId, openDebugger: true, executionId: sel.Id)); }
        catch (Exception ex) { session.Error(ex); }
    }

    // --- Cross-Page Jumps & Navigation ---
    private void OpenDraftInRecognitionLab(string label, Dictionary<string, object?> payload)
    {
        recognition.AttachTargetDraft(label, payload);
        _ = JumpToAsync(RecognitionNav, leaveGroups: false);
    }

    private void OpenSavedTargetInRecognitionLab(string targetId)
    {
        recognition.SelectSavedTarget(targetId);
        _ = JumpToAsync(RecognitionNav, leaveGroups: true);
    }

    private Task ReceiveConditionFromLabAsync(string type, object paramsObj, string? preview)
        => JumpToAsync(GroupsNav, () => groups.ApplyExternalConditionAsync(type, paramsObj, preview), leaveGroups: false);

    private Task OpenScriptFromLogsAsync(string scriptId)
        => JumpToAsync(ScriptsNav, () => scripts.OpenScriptByIdAsync(scriptId));

    private async Task JumpToAsync(NavigationViewItem target, Func<Task>? afterSwitch = null, bool leaveGroups = true)
    {
        int request = ++navigationRequest;
        bool trace = Environment.GetEnvironmentVariable("ST_IPC_TRACE") == "1";
        if (trace) Console.Error.WriteLine($"[navigation] {request} {current.Tag} -> {target.Tag}");
        while (session.Busy && !closing && request == navigationRequest) await session.WhenIdle;
        if (closing || request != navigationRequest) return;
        bool switched = false;
        bool cancelledLeave = false;
        await session.Run(async () =>
        {
            if (current != target)
            {
                // SelectionChanged may fire again during a UIA selection. Never queue
                // a second prompt behind the first, including when the user cancels.
                resolvingNavigation = true;
                try
                {
                    bool left = await scripts.LeaveEditor();
                    if (left && leaveGroups && current == GroupsNav) left = await groups.Leave();
                    if (left && current == SettingsNav) left = await ResolveSettingsDraft();
                    if (!left) { cancelledLeave = true; return; }
                }
                finally { resolvingNavigation = false; }
                if (request != navigationRequest || closing) return;
            }
            await ApplyNavigationAsync(target);
            switched = true;
            if (afterSwitch != null) await afterSwitch();
        });
        SelectItem(current);
        if (trace) Console.Error.WriteLine($"[navigation] {request} current={current.Tag} switched={switched} cancelled={cancelledLeave}");
        if (closing) return;
        if (cancelledLeave) RestoreCurrentPageFocus();
        else if (switched) RestoreCurrentPageFocus(preferConditionTree: target == GroupsNav && afterSwitch != null);
    }

    private void RestoreCurrentPageFocus(bool preferConditionTree = false)
    {
        if (current == ScriptsNav) scripts.RestoreFocus();
        else if (current == GroupsNav) groups.RestoreFocus(toConditions: preferConditionTree);
    }

    private void SelectItem(NavigationViewItem item)
    {
        selecting = true;
        try { Navigation.SelectedItem = item; }
        finally { selecting = false; }
    }

    private async void Navigate(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (selecting || resolvingNavigation || closing || current == null ||
            args.SelectedItem is not NavigationViewItem next || next == current || sender.SelectedItem as NavigationViewItem != next) return;

        // Let NavigationView finish selecting. JumpToAsync restores the original
        // selection only after a rejected leave, outside this selection change.
        await JumpToAsync(next);
    }

    private async Task ApplyNavigationAsync(NavigationViewItem next)
    {
        if (current == RecognitionNav && next != current) await recognition.LeaveAsync();
        current = next;
        SelectItem(next);
        Notice.IsOpen = false;
        PageHost.Content = next.Tag switch {
            "work" => work,
            "monitor" => monitor,
            "scripts" => scripts,
            "groups" => groups,
            "recognition" => recognition,
            "logs" => logs,
            "about" => about,
            "settings" => settings,
            _ => work
        };
        if (!session.Ready) return;
        if (next == GroupsNav) await groups.Reload();
        if (next == RecognitionNav) await recognition.ReloadAsync();
        if (next == ScriptsNav) await scripts.Reload();
        if (next == WorkNav) { await scripts.Reload(); await work.Reload(scripts.Rows); }
        if (next == MonitorNav) { await scripts.Reload(); await monitor.Reload(scripts.Rows); }
    }

    // --- In-Window Per-Script Hotkey Dispatch (Option A, #9) ---
    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        string? keyName = e.Key switch
        {
            >= VirtualKey.A and <= VirtualKey.Z => ((char)('A' + (e.Key - VirtualKey.A))).ToString(),
            >= VirtualKey.F1 and <= VirtualKey.F12 => $"F{1 + (e.Key - VirtualKey.F1)}",
            _ => null
        };
        if (keyName == null) return;

        bool modalOpen = HasOpenModalDialog(Root.XamlRoot);
        if (modalOpen)
        {
            heldHotkeys.Clear();
            return;
        }
        bool textFocused = IsTextInputFocused(FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject);
        var matched = !textFocused
            ? scripts.Rows.FirstOrDefault(s => string.Equals(s.Hotkey, keyName, StringComparison.OrdinalIgnoreCase))
            : null;

        if (e.KeyStatus.WasKeyDown || heldHotkeys.Contains(e.Key))
        {
            if (matched != null) e.Handled = true;
            return;
        }
        if (!windowActive || !session.Ready || session.Busy || closing) return;
        if (IsModifierDown(VirtualKey.Control) || IsModifierDown(VirtualKey.LeftControl) || IsModifierDown(VirtualKey.RightControl) ||
            IsModifierDown(VirtualKey.Shift) || IsModifierDown(VirtualKey.LeftShift) || IsModifierDown(VirtualKey.RightShift) ||
            IsModifierDown(VirtualKey.Menu) || IsModifierDown(VirtualKey.LeftMenu) || IsModifierDown(VirtualKey.RightMenu) ||
            IsModifierDown(VirtualKey.LeftWindows) || IsModifierDown(VirtualKey.RightWindows))
            return;
        if (matched == null) return;

        heldHotkeys.Add(e.Key);
        e.Handled = true;
        _ = work.TriggerByHotkeyAsync(matched);
    }

    private void OnRootPreviewKeyUp(object sender, KeyRoutedEventArgs e)
    {
        heldHotkeys.Remove(e.Key);
    }

    private static bool IsModifierDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;

    private static bool HasOpenModalDialog(XamlRoot? xamlRoot)
    {
        if (xamlRoot == null) return false;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
        {
            if (ContainsContentDialog(popup.Child)) return true;
        }
        return false;
    }

    private static bool ContainsContentDialog(DependencyObject? root)
    {
        if (root == null) return false;
        if (root is ContentDialog) return true;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
            if (ContainsContentDialog(VisualTreeHelper.GetChild(root, i))) return true;
        return false;
    }

    private static bool IsTextInputFocused(DependencyObject? focused)
    {
        for (int i = 0; i < 16 && focused != null; i++)
        {
            if (focused is TextBox or RichEditBox or PasswordBox or AutoSuggestBox or NumberBox ||
                focused is ComboBox { IsEditable: true })
                return true;
            focused = VisualTreeHelper.GetParent(focused);
        }
        return false;
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (drained) return;
        args.Cancel = true;
        if (closing) return;
        closing = true;
        try
        {
            await surface.CancelForClose();
            await session.WhenIdle;
            if (!await scripts.LeaveEditor() || !await groups.Leave() || !await ResolveSettingsDraft()) { closing = false; restartOnExit = false; return; }
            healthTimer.Stop();
            // A window close bypasses ApplyNavigationAsync. Retire the lab job before its host.
            if (current == RecognitionNav) await recognition.LeaveAsync();
            settings.Attach(null);
            logs.StopWatching();
            about.Cancel();
            await connecting;
            subscription?.Dispose();
            if (session.Host is { } host)
            {
                host.RecoveryCompleted -= Recover;
                host.RecoveryFailed -= session.Error;
                await host.DisposeAsync();
            }
            if (restartOnExit && Environment.ProcessPath is string exe && File.Exists(exe))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(exe)
                    {
                        UseShellExecute = false,
                        WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory
                    });
                }
                catch (Exception ex) { restartOnExit = false; closing = false; session.Error(ex); return; }
            }
            drained = true;
            Close();
        }
        catch (Exception e) { closing = false; restartOnExit = false; session.Error(e); }
    }
}
