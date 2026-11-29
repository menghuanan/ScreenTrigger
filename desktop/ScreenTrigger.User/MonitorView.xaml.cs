using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ScreenTrigger.User;

public sealed partial class MonitorView : UserControl
{
    private readonly UserSession session;
    private readonly WorkspaceSurface surface;
    private readonly ExecutionHub hub;
    private string? execution;
    private Dictionary<string, object?>? pending;
    private bool loadingDefaults, appliedDefaults;

    internal MonitorView(UserSession session, WorkspaceSurface surface, ExecutionHub hub)
    {
        this.session = session;
        this.surface = surface;
        this.hub = hub;
        InitializeComponent();
        ScopeCard.Bind(session, surface, hub);
        ScopeCard.Changed += UpdateControls;
        OutputBox.Bind(session, surface);
        OutputBox.Changed += UpdateControls;
        OutputBox.SetActiveKey("monitor", true);
        hub.Changed += OnHubChanged;
        hub.StateUpdated += OnHubStateUpdated;
    }

    internal async Task Reload(IReadOnlyList<ScriptRow> scripts)
    {
        var oldTarget = (MonitorTarget.SelectedItem as CatalogItem)?.Id;
        var targets = await session.List("list_targets");
        var targetItems = targets.Select(t => new CatalogItem(t.GetProperty("id").GetString(),
            $"#{t.GetProperty("sample_no")}　{t.GetProperty("name")}", t)).ToList();
        MonitorTarget.ItemsSource = targetItems;
        MonitorTarget.SelectedItem = targetItems.FirstOrDefault(t => t.Id == oldTarget) ?? targetItems.FirstOrDefault();

        static void FillScripts(ComboBox box, IReadOnlyList<ScriptRow> all, string requiredParam)
        {
            var prev = (box.SelectedItem as CatalogItem)?.Id;
            var items = all.Select(s =>
            {
                bool matches = s.Document.TryGetProperty("parameters", out var parms) &&
                    parms.EnumerateArray().Any(p => p.GetProperty("name").GetString() == requiredParam && p.GetProperty("type").GetString() == "object");
                return new CatalogItem(s.Id, matches ? $"{s.Name}（已声明 {requiredParam}）" : $"{s.Name}（缺少对象参数 {requiredParam}）", s.Document);
            }).ToList();
            box.ItemsSource = items;
            box.SelectedItem = items.FirstOrDefault(x => x.Id == prev) ?? items.FirstOrDefault();
        }
        FillScripts(ActionScript, scripts, "match");
        FillScripts(TimeoutScript, scripts, "failure");

        await ScopeCard.LoadAreasAsync();
        await LoadDefaultsAsync();
        UpdateVisibility();
        UpdateControls();
    }

    private async Task LoadDefaultsAsync()
    {
        if (appliedDefaults || session.Host?.Events.Session == null) return;
        loadingDefaults = true;
        try
        {
            var cfg = await session.Host.GetConfigAsync();
            FrequencyHz.Value = cfg.Recognition.DefaultFrequencyHz;
            TotalTimeoutMs.Value = cfg.Execution.TotalTimeoutMs;
            AllowExitBox.IsChecked = cfg.Input.AllowExit;
            appliedDefaults = true;
        }
        catch { /* Keep user-entered values. */ }
        finally { loadingDefaults = false; }
    }

    private void PolicyChanged(object sender, SelectionChangedEventArgs e) => UpdateVisibility();
    private void RepeatChanged(object sender, RoutedEventArgs e) => UpdateVisibility();
    private void OptionsChanged(object sender, SelectionChangedEventArgs e) => UpdateControls();

    private void UpdateVisibility()
    {
        if (HitFields == null || RepeatFields == null || RetryFields == null || FailureFields == null ||
            HitPolicy == null || RepeatCheck == null || TimeoutPolicy == null) return;
        HitFields.Visibility = HitPolicy.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        RepeatFields.Visibility = HitPolicy.SelectedIndex == 1 && RepeatCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RetryFields.Visibility = TimeoutPolicy.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        FailureFields.Visibility = TimeoutPolicy.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        UpdateControls();
    }

    private void UpdateControls()
    {
        if (StartButton == null || HitPolicy == null || TimeoutPolicy == null ||
            MonitorTarget == null || ActionScript == null || TimeoutScript == null) return;
        var active = execution != null ? hub.Active.FirstOrDefault(a => a.Id == execution) : null;
        if (execution != null && active == null) execution = null;

        bool validHit = HitPolicy.SelectedIndex == 0 || ActionScript.SelectedItem != null;
        bool validTimeout = TimeoutPolicy.SelectedIndex != 2 || TimeoutScript.SelectedItem != null;
        bool canStart = ScopeCard.HasSelection && MonitorTarget.SelectedItem != null && validHit && validTimeout;
        bool hasSlot = hub.Active.Count < ExecutionHub.MaxConcurrentRoots;

        StartButton.IsEnabled = execution != null || pending != null || (canStart && hasSlot);
        StartButton.Content = execution != null ? "停止监控" : pending != null ? "核对启动结果" : "开始监控";
        PauseButton.Visibility = active != null && active.Status is "running" or "starting" ? Visibility.Visible : Visibility.Collapsed;
        ResumeButton.Visibility = active != null && active.Status == "paused" ? Visibility.Visible : Visibility.Collapsed;
        StartParallelButton.Visibility = execution != null && canStart && hasSlot ? Visibility.Visible : Visibility.Collapsed;
        OutputBox.Refresh();
    }

    private async Task<Dictionary<string, object?>?> MakeRequestAsync()
    {
        if (!ScopeCard.HasSelection || MonitorTarget.SelectedItem is not CatalogItem target)
            throw new InvalidOperationException("请选择监控区域与监控目标。");

        bool runOnHit = HitPolicy.SelectedIndex == 1;
        string? actionScriptId = runOnHit ? (ActionScript.SelectedItem as CatalogItem)?.Id : null;
        if (runOnHit && actionScriptId == null) throw new InvalidOperationException("请选择命中动作脚本。");

        string timeoutMode = TimeoutPolicy.SelectedIndex switch { 1 => "retry", 2 => "run_script", _ => "stop" };
        string? timeoutScriptId = timeoutMode == "run_script" ? (TimeoutScript.SelectedItem as CatalogItem)?.Id : null;
        if (timeoutMode == "run_script" && timeoutScriptId == null) throw new InvalidOperationException("请选择超时处理脚本。");

        bool? allowExit = loadingDefaults ? null : (AllowExitBox.IsChecked == true);
        var config = await ScopeCard.BuildContextAsync(allowExit);
        config["target_id"] = target.Id;
        config["debug"] = false;
        config["frequency_hz"] = double.IsFinite(FrequencyHz.Value) ? Math.Clamp(FrequencyHz.Value, 0.1, 30) : 1;
        config["wait_timeout_ms"] = double.IsFinite(WaitTimeout.Value) && WaitTimeout.Value >= 0 ? (long)WaitTimeout.Value : 30000L;
        config["total_timeout_ms"] = double.IsFinite(TotalTimeoutMs.Value) && TotalTimeoutMs.Value >= 0 ? (long)TotalTimeoutMs.Value : 0L;
        config["on_match"] = runOnHit ? "run_script" : "stop";
        config["action_script_id"] = actionScriptId;
        config["action_args"] = ExecutionHub.ParseJsonObject(runOnHit ? ActionArgs.Text : "{}", "动作参数");
        config["repeat"] = runOnHit && RepeatCheck.IsChecked == true;
        config["trigger"] = TriggerMode.SelectedIndex == 1 ? "every_match" : "rising_edge";
        config["cooldown_ms"] = double.IsFinite(CooldownMs.Value) && CooldownMs.Value >= 0 ? (long)CooldownMs.Value : 1000L;
        config["on_timeout"] = timeoutMode;
        config["max_retries"] = timeoutMode == "retry" ? Math.Clamp((int)MaxRetries.Value, 1, 100) : 0;
        config["retry_delay_ms"] = double.IsFinite(RetryDelayMs.Value) && RetryDelayMs.Value >= 0 ? (long)RetryDelayMs.Value : 1000L;
        config["timeout_script_id"] = timeoutScriptId;
        config["timeout_args"] = ExecutionHub.ParseJsonObject(timeoutMode == "run_script" ? FailureArgs.Text : "{}", "超时参数");
        config["client_run_id"] = Guid.NewGuid().ToString();

        if (OutputBox.ExplicitModeSelected || OutputBox.PathFor("monitor") != null)
        {
            bool needsOcrModel = target.Document.TryGetProperty("conditions", out var conds) && ContainsOcrCondition(conds);
            if (needsOcrModel && !await hub.EnsureOcrModelIfNeededAsync(XamlRoot, "", alwaysCheck: true))
            {
                MonitorStatus.Text = "已取消选择 OCR 模型。";
                return null;
            }
            var token = await OutputBox.AcquireTokenAsync("monitor", true);
            if (token == null) { MonitorStatus.Text = "已取消选择 TXT 文件。"; return null; }
            config["output_token"] = token;
        }
        return config;
    }

    private static bool ContainsOcrCondition(JsonElement node)
    {
        if (node.TryGetProperty("type", out var t) && t.GetString() == "ocr") return true;
        if (node.TryGetProperty("children", out var ch) && ch.ValueKind == JsonValueKind.Array)
            return ch.EnumerateArray().Any(ContainsOcrCondition);
        return false;
    }

    private async void StartOrStop(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (execution != null) { await hub.ControlAsync(execution, "stop_script"); return; }
        pending ??= await MakeRequestAsync();
        if (pending == null) return;
        await LaunchRequestAsync(pending);
    });

    private async void StartParallel(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        var req = await MakeRequestAsync();
        if (req == null) return;
        await LaunchRequestAsync(req);
    });

    private async Task LaunchRequestAsync(Dictionary<string, object?> req)
    {
        var targetName = (MonitorTarget.SelectedItem as CatalogItem)?.Label ?? "区域监控";
        try
        {
            var accepted = await session.Call("start_monitor", req);
            var id = accepted.GetProperty("execution_id").GetString()!;
            pending = null;
            execution = id;
            MonitorStatus.Text = $"「{targetName}」监控正在启动";
            session.Log(MonitorStatus.Text);
            var tracked = await hub.TrackStartedAsync(id, "monitor", targetName);
            MonitorStatus.Text = tracked.CompactSummary;
        }
        catch (Host.HostException ex) when (ex.Error.Code != "INTERNAL_ERROR")
        {
            pending = null;
            if (req.GetValueOrDefault("output_token") is string token)
                await session.Host!.CallAsync(new { op = "discard_text_output", session_id = session.Host.Events.Session, output_token = token });
            throw;
        }
        finally { UpdateControls(); }
    }

    private async void PauseOrResume(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (execution == null) return;
        var active = hub.Active.FirstOrDefault(a => a.Id == execution);
        if (active == null) return;
        await hub.ControlAsync(execution, active.Status == "paused" ? "resume_script" : "pause_script");
    });

    private void OnHubStateUpdated(ActiveExecution item)
    {
        if (item.Id != execution) return;
        if (item.IsTerminal)
        {
            MonitorStatus.Text = ExecutionHub.FormatTerminalMessage(item);
            execution = null;
        }
        else
        {
            MonitorStatus.Text = item.CompactSummary;
        }
        UpdateControls();
    }

    private void OnHubChanged()
    {
        if (execution == null && hub.Selected is { Kind: "monitor", IsTerminal: false } sel)
        {
            execution = sel.Id;
            MonitorStatus.Text = sel.CompactSummary;
        }
        UpdateControls();
    }

    internal void Reset()
    {
        execution = null;
        pending = null;
        appliedDefaults = false;
        OutputBox.Reset();
        ScopeCard.Reset();
        MonitorStatus.Text = "";
        UpdateControls();
    }
}
