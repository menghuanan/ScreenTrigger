using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using ScreenTrigger.Host;
using ScreenTrigger.User.Settings;

namespace ScreenTrigger.User;

public sealed partial class SettingsView : UserControl
{
    private readonly UserSession session;
    private readonly Func<string, Task> changeEngine;
    private HostClient? host;
    private nint ownerHwnd;
    private ExecutionHub? hub;
    private Action? requestRestart;
    private string state = "";
    private string capabilitySnapshot = "";
    private string? verifiedOldPath;
    private bool ocrAvailable, readingModels, busyMigration;
    private int engineVersion, diagnosticsVersion;

    internal SettingsView(UserSession session, Func<string, Task> changeEngine)
    {
        InitializeComponent();
        this.session = session;
        this.changeEngine = changeEngine;
        session.BusyChanged += _ => UpdateButtons();
    }

    internal SettingsPage? Draft => PreferencesHost.Content as SettingsPage;

    internal void BindMigrationHost(nint hwnd, ExecutionHub executionHub, Action onRestartRequested)
    {
        ownerHwnd = hwnd;
        hub = executionHub;
        requestRestart = onRestartRequested;
    }

    internal void SetPreferences(HostClient? readyHost, Action<JsonElement> applyConfig, nint owner)
    {
        ownerHwnd = owner;
        PreferencesHost.Content = readyHost == null ? null : new SettingsPage(readyHost, applyConfig, owner);
    }

    internal void Attach(HostClient? value)
    {
        host = value;
        engineVersion++;
        diagnosticsVersion++;
        UpdateButtons();
        if (host != null) _ = RefreshMigrationOverviewAsync();
    }

    internal void HostUnavailable(string message)
    {
        Health.Text = "宿主不可用";
        ShowError(message);
        bool recoveryBlocked = message.Contains("[MIGRATION_RECOVERY_REQUIRED]", StringComparison.Ordinal);
        RecoveryActionCard.Visibility = recoveryBlocked ? Visibility.Visible : Visibility.Collapsed;
        RecoveryStatusText.Text = recoveryBlocked
            ? "在恢复结果通过完整校验并确认前，系统已阻止按空数据目录启动。请检查上方报错中的备份路径，然后点击下方按钮校验并重启。"
            : "";
    }

    private void ConfirmRecoverRestore(object sender, RoutedEventArgs e) => ConfirmRecovery(restoreBackup: true);
    private void ConfirmRecoverManual(object sender, RoutedEventArgs e) => ConfirmRecovery(restoreBackup: false);

    private void ConfirmRecovery(bool restoreBackup)
    {
        try
        {
            HostClient.ConfirmMigrationRecovery(restoreBackup);
            requestRestart?.Invoke();
        }
        catch (Exception ex)
        {
            RecoveryStatusText.Text = $"恢复确认未通过：{ex.Message}";
            ShowError(ex.Message);
        }
    }

    internal void BeginChange(string op)
    {
        SetState(op == "start" ? "starting" : "stopping");
        ShowError("");
        ShowCapabilities(default);
    }

    internal void ShowStatus(JsonElement status)
    {
        SetState(status.GetProperty("state").GetString()!);
        var versions = EnginePresentation.Versions(status.GetProperty("versions"));
        if (Versions.Text != versions) Versions.Text = versions;
        Versions.Visibility = versions.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ShowError(status.GetProperty("last_error").GetString() ?? "");
        ShowCapabilities(state == "ready" ? status.GetProperty("capabilities") : default);
    }

    private void SetState(string value)
    {
        if (state == value) return;
        state = value;
        engineVersion++;
        Health.Text = EnginePresentation.State(state);
        UpdateButtons();
        if (DiagnosticsCard.Visibility == Visibility.Visible) _ = ReadDiagnostics();
    }

    internal void ShowError(string message)
    {
        if (EngineError.Text != message) EngineError.Text = message;
        EngineError.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowCapabilities(JsonElement capabilities)
    {
        var snapshot = capabilities.ValueKind == JsonValueKind.Array ? capabilities.GetRawText() : "";
        if (capabilitySnapshot == snapshot) return;
        capabilitySnapshot = snapshot;
        bool ready = snapshot.Length > 0;
        CapabilitiesPanel.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        Capabilities.ItemsSource = ready ? EnginePresentation.Capabilities(capabilities) : null;
        ocrAvailable = ready && EnginePresentation.HasOcr(capabilities);
        if (!ocrAvailable) HideModels();
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        StartButton.IsEnabled = host != null && !session.Busy && state is "idle" or "exited";
        StopButton.IsEnabled = host != null && !session.Busy && state == "ready";
        DiagnosticsButton.IsEnabled = host != null;
        ModelsButton.IsEnabled = host != null && ocrAvailable && !readingModels;
        bool migrationHostReady = host != null && !busyMigration;
        BrowseOldRootButton.IsEnabled = migrationHostReady && ownerHwnd != 0;
        InspectOldRootButton.IsEnabled = migrationHostReady && !string.IsNullOrWhiteSpace(OldRootPathBox.Text);
        ScheduleMigrationButton.IsEnabled = migrationHostReady && verifiedOldPath != null &&
            string.Equals(verifiedOldPath, OldRootPathBox.Text.Trim(), StringComparison.OrdinalIgnoreCase);
        CancelMigrationButton.IsEnabled = migrationHostReady;
        RestartToMigrateButton.IsEnabled = migrationHostReady;
    }

    private async Task RefreshMigrationOverviewAsync()
    {
        if (host is not { } client) return;
        try
        {
            var info = await client.CallAsync(new { op = "consume_migration_notice", consume = false });
            var cur = info.TryGetProperty("current_data_root", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : "";
            CurrentDataRootText.Text = string.IsNullOrWhiteSpace(cur) ? "" : $"当前数据根目录：{cur}";
            var pending = info.TryGetProperty("pending_source", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            ApplyPendingState(pending);
        }
        catch { /* Non-fatal peek failure. */ }
    }

    private void ApplyPendingState(string? pendingSource)
    {
        bool hasPending = !string.IsNullOrWhiteSpace(pendingSource);
        PendingMigrationBanner.Text = hasPending ? $"已预约重启后冷迁移，源目录：{pendingSource}" : "";
        PendingMigrationBanner.Visibility = hasPending ? Visibility.Visible : Visibility.Collapsed;
        CancelMigrationButton.Visibility = hasPending ? Visibility.Visible : Visibility.Collapsed;
        RestartToMigrateButton.Visibility = hasPending ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OldPathChanged(object sender, TextChangedEventArgs e)
    {
        if (!string.Equals(verifiedOldPath, OldRootPathBox.Text.Trim(), StringComparison.OrdinalIgnoreCase))
            verifiedOldPath = null;
        UpdateButtons();
    }

    private async void BrowseOldRoot(object sender, RoutedEventArgs e)
    {
        if (ownerHwnd == 0) return;
        try
        {
            var picker = new FolderPicker(Win32Interop.GetWindowIdFromWindow(ownerHwnd))
            {
                SuggestedStartLocation = PickerLocationId.ComputerFolder
            };
            var folder = (await picker.PickSingleFolderAsync())?.Path;
            if (folder != null)
            {
                OldRootPathBox.Text = folder;
                await RunInspectAsync(folder);
            }
        }
        catch (Exception ex) { InspectResultText.Text = ex.Message; }
    }

    private async void InspectOldRoot(object sender, RoutedEventArgs e) => await RunInspectAsync(OldRootPathBox.Text.Trim());

    private async Task RunInspectAsync(string candidate)
    {
        if (host is not { } client || string.IsNullOrWhiteSpace(candidate) || busyMigration) return;
        busyMigration = true;
        verifiedOldPath = null;
        InspectResultText.Text = "正在只读检查数据目录…";
        UpdateButtons();
        try
        {
            var res = await client.CallAsync(new { op = "inspect_data_root", source_path = candidate });
            var src = res.GetProperty("source");
            var cur = res.GetProperty("current");
            string srcPath = src.GetProperty("path").GetString() ?? candidate;
            OldRootPathBox.Text = srcPath;

            static string Summarize(JsonElement node, string label)
            {
                if (node.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
                    return $"{label}：无法读取（{err.GetString()}）";
                bool exists = node.GetProperty("existing").GetBoolean();
                if (!exists) return $"{label}：空目录或尚未初始化";
                var gen = node.TryGetProperty("generation", out var g)
                    && g.ValueKind is JsonValueKind.String or JsonValueKind.Number
                    && !string.IsNullOrWhiteSpace(g.ToString())
                    ? $"世代 {g}"
                    : "仅有配置";
                var extras = new List<string>();
                if (node.TryGetProperty("has_config", out var hc) && hc.ValueKind == JsonValueKind.True) extras.Add("配置");
                if (node.TryGetProperty("has_models", out var hm) && hm.ValueKind == JsonValueKind.True) extras.Add("模型记录");
                if (node.TryGetProperty("has_backups", out var hb) && hb.ValueKind == JsonValueKind.True) extras.Add("备份");
                if (node.TryGetProperty("has_history", out var hh) && hh.ValueKind == JsonValueKind.True) extras.Add("执行历史");
                string ext = extras.Count == 0 ? "" : $" · 含 {string.Join("/", extras)}";
                return $"{label}：{gen}，目标 {node.GetProperty("targets")} 个，脚本 {node.GetProperty("scripts")} 个{ext}";
            }

            bool canMigrate = res.GetProperty("can_migrate").GetBoolean();
            string? blocker = res.TryGetProperty("blocker", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
            verifiedOldPath = canMigrate ? srcPath : null;
            InspectResultText.Text = $"{Summarize(src, "旧数据目录")}\n{Summarize(cur, "当前目录")}\n" +
                (canMigrate ? "校验通过：目录完整且无路径重叠，可预约迁移。" : $"不可迁移：{blocker ?? "未通过检查"}");
        }
        catch (Exception ex) { InspectResultText.Text = $"检查失败：{ex.Message}"; }
        finally { busyMigration = false; UpdateButtons(); }
    }

    private async void ScheduleMigration(object sender, RoutedEventArgs e)
    {
        if (host is not { } client || verifiedOldPath is not string src || busyMigration) return;
        string runningNote = hub?.Active.Count > 0 ? $"\n\n注意：当前有 {hub.Active.Count} 个活动任务，重启迁移前需要先停止并退出应用。" : "";
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "预约冷迁移旧数据？",
            Content = $"将在下次启动宿主时，从以下只读校验通过的目录全量迁移数据并替换当前目录：\n{src}\n\n当前已有数据目录会自动重命名为同级 .migrated-backup 备份，原目录保持只读不被改动。{runningNote}",
            PrimaryButtonText = "确认预约迁移",
            CloseButtonText = "取消"
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        busyMigration = true;
        UpdateButtons();
        try
        {
            var res = await client.CallAsync(new { op = "schedule_data_migration", source_path = src });
            ApplyPendingState(res.GetProperty("pending_source").GetString());
            InspectResultText.Text += "\n已写入待迁移计划；请点击「立即重启并执行迁移」生效。";
        }
        catch (Exception ex) { InspectResultText.Text = $"预约迁移失败：{ex.Message}"; }
        finally { busyMigration = false; UpdateButtons(); }
    }

    private async void CancelMigration(object sender, RoutedEventArgs e)
    {
        if (host is not { } client || busyMigration) return;
        busyMigration = true;
        UpdateButtons();
        try
        {
            await client.CallAsync(new { op = "schedule_data_migration", source_path = (string?)null });
            ApplyPendingState(null);
            session.Log("已取消待迁移计划");
        }
        catch (Exception ex) { InspectResultText.Text = $"取消失败：{ex.Message}"; }
        finally { busyMigration = false; UpdateButtons(); }
    }

    private void RestartToMigrate(object sender, RoutedEventArgs e) => requestRestart?.Invoke();

    private async void StartEngine(object sender, RoutedEventArgs args) => await changeEngine("start");
    private async void StopEngine(object sender, RoutedEventArgs args) => await changeEngine("stop");

    private void HideModels()
    {
        ModelList.Visibility = Visibility.Collapsed;
        ModelList.Text = "";
        ModelsButton.Content = "查看 OCR 模型";
    }

    private async void InspectModels(object sender, RoutedEventArgs args)
    {
        if (host is not { } source || !ocrAvailable || readingModels) return;
        if (ModelList.Visibility == Visibility.Visible) { HideModels(); return; }
        int version = engineVersion;
        readingModels = true;
        UpdateButtons();
        try
        {
            var models = await EnginePresentation.ReadModels(source);
            if (version != engineVersion || !ocrAvailable) return;
            ModelList.Text = models;
            ModelList.Visibility = Visibility.Visible;
            ModelsButton.Content = "收起模型列表";
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, RevealModelList);
        }
        catch (Exception ex) { if (version == engineVersion) session.Error(ex); }
        finally { readingModels = false; UpdateButtons(); }
    }

    private void RevealModelList()
    {
        if (!IsLoaded || !CapabilitiesPanel.IsExpanded || ModelList.Visibility != Visibility.Visible) return;

        // The expander may still be animating when the model query returns. Measure
        // its final layout in scroll-content coordinates, outside the animated child.
        SettingsScroll.UpdateLayout();
        double viewport = SettingsScroll.ViewportHeight;
        if (viewport <= 0 || ModelList.ActualHeight <= 0) return;
        double panelTop = CapabilitiesPanel.TransformToVisual(SettingsContent).TransformPoint(default).Y;
        double bottom = panelTop + CapabilitiesPanel.ActualHeight;
        double offset = SettingsScroll.VerticalOffset;
        if (bottom > offset + viewport || bottom - ModelList.ActualHeight < offset)
        {
            double target = Math.Min(bottom - viewport, bottom - ModelList.ActualHeight - 24);
            SettingsScroll.ChangeView(null, Math.Clamp(target, 0, SettingsScroll.ScrollableHeight), null, true);
        }
    }

    private async void ToggleDiagnostics(object sender, RoutedEventArgs args)
    {
        if (DiagnosticsCard.Visibility == Visibility.Visible)
        {
            DiagnosticsCard.Visibility = Visibility.Collapsed;
            DiagnosticsButton.Content = "查看诊断";
            diagnosticsVersion++;
            return;
        }
        DiagnosticsCard.Visibility = Visibility.Visible;
        DiagnosticsButton.Content = "收起诊断";
        await ReadDiagnostics();
    }

    private async void RefreshDiagnostics(object sender, RoutedEventArgs args) => await ReadDiagnostics();

    private async Task ReadDiagnostics()
    {
        if (host is not { } source) return;
        int version = ++diagnosticsVersion;
        RefreshDiagnosticsButton.IsEnabled = false;
        DiagnosticsDetails.Text = "正在读取诊断…";
        try
        {
            var details = await EnginePresentation.ReadDiagnostics(source);
            if (version == diagnosticsVersion) DiagnosticsDetails.Text = details;
        }
        catch (Exception ex) { if (version == diagnosticsVersion) DiagnosticsDetails.Text = ex.Message; }
        finally { if (version == diagnosticsVersion) RefreshDiagnosticsButton.IsEnabled = true; }
    }
}
