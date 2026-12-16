using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace ScreenTrigger.User;

public sealed partial class WorkView : UserControl
{
    private readonly UserSession session;
    private readonly WorkspaceSurface surface;
    private readonly ExecutionHub hub;
    private Func<Task>? reloadCatalog;
    private string? execution;
    private PendingLaunch? pending, pendingParallel;
    private readonly Dictionary<string, PendingLaunch> pendingHotkeys = [];
    private bool loadingDefaults, appliedDefaults;
    private IReadOnlyList<CatalogItem> stopTargets = [];
    private string? lastArgsScriptId;
    private string lastAutoFilledArgs = "{}";

    internal WorkView(UserSession session, WorkspaceSurface surface, ExecutionHub hub)
    {
        this.session = session;
        this.surface = surface;
        this.hub = hub;
        InitializeComponent();
        ScopeCard.Bind(session, surface, hub);
        ScopeCard.Changed += UpdateControls;
        OutputBox.Bind(session, surface);
        OutputBox.Changed += UpdateControls;
        hub.Changed += OnHubChanged;
        hub.StateUpdated += OnHubStateUpdated;
    }

    internal void SetScriptsRefresher(Func<Task> reload) => reloadCatalog = reload;

    internal async Task Reload(IReadOnlyList<ScriptRow> scripts)
    {
        var old = (Script.SelectedItem as ScriptRow)?.Id;
        Script.ItemsSource = scripts;
        Script.SelectedItem = scripts.FirstOrDefault(s => s.Id == old) ?? scripts.FirstOrDefault();

        var oldTarget = (StopTarget.SelectedItem as CatalogItem)?.Id;
        var targets = await session.List("list_targets");
        stopTargets = targets.Select(t => new CatalogItem(t.GetProperty("id").GetString(),
            $"#{t.GetProperty("sample_no")}　{t.GetProperty("name")}", t)).ToList();
        StopTarget.ItemsSource = stopTargets;
        StopTarget.SelectedItem = stopTargets.FirstOrDefault(t => t.Id == oldTarget) ?? stopTargets.FirstOrDefault();

        await ScopeCard.LoadAreasAsync();
        await LoadRuntimeDefaults();
        UpdateScriptDetails();
        UpdateControls();
    }

    private async Task LoadRuntimeDefaults()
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
        catch { /* Keep user-entered values if config read fails transiently. */ }
        finally { loadingDefaults = false; }
    }

    private void ScriptChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateScriptDetails();
        UpdateControls();
    }

    private void UpdateScriptDetails()
    {
        if (HotkeySummary == null) return;
        var script = Script.SelectedItem as ScriptRow;
        HotkeySummary.Text = script?.Hotkey ?? "未绑定";
        HotkeyPicker.IsEnabled = script != null && session.Ready;
        OutputBox.SetActiveKey(script?.Id, script != null);

        string nextAutoArgs = "{}";
        if (script != null && script.Document.TryGetProperty("parameters", out var parms) && parms.GetArrayLength() > 0)
        {
            var hints = new List<string>();
            var defaults = new Dictionary<string, JsonElement>();
            foreach (var p in parms.EnumerateArray())
            {
                var name = p.GetProperty("name").GetString()!;
                var type = p.GetProperty("type").GetString()!;
                var req = p.GetProperty("required").GetBoolean();
                var desc = p.GetProperty("description").GetString();
                var def = p.GetProperty("default");
                hints.Add($"• {name} ({type}{(req ? "，必填" : "")})" + (string.IsNullOrWhiteSpace(desc) ? "" : $"：{desc}"));
                if (!req && def.ValueKind != JsonValueKind.Null) defaults[name] = def;
            }
            ParameterHints.Text = "声明参数：\n" + string.Join("\n", hints);
            ParameterHints.Visibility = Visibility.Visible;
            if (defaults.Count > 0)
                nextAutoArgs = JsonSerializer.Serialize(defaults, new JsonSerializerOptions { WriteIndented = true });
        }
        else
        {
            ParameterHints.Visibility = Visibility.Collapsed;
            ParameterHints.Text = "";
        }
        static string NormEol(string? s) => (s ?? "").Replace("\r\n", "\n").Replace("\r", "\n");
        bool isUntouchedAuto = string.IsNullOrWhiteSpace(Arguments.Text)
            || Arguments.Text.Trim() == "{}"
            || NormEol(Arguments.Text) == NormEol(lastAutoFilledArgs);
        if (isUntouchedAuto && (script?.Id != lastArgsScriptId || NormEol(nextAutoArgs) != NormEol(lastAutoFilledArgs)))
        {
            Arguments.Text = nextAutoArgs;
            lastAutoFilledArgs = Arguments.Text;
        }
        lastArgsScriptId = script?.Id;
    }

    private void PopulateHotkeys(object sender, object e)
    {
        var menu = (MenuFlyout)sender;
        menu.Items.Clear();
        if (Script.SelectedItem is not ScriptRow script) return;
        var clear = new MenuFlyoutItem { Text = "清除绑定", IsEnabled = script.Hotkey != null };
        clear.Click += async (_, _) => await SetHotkeyAsync(script, null);
        menu.Items.Add(clear);
        menu.Items.Add(new MenuFlyoutSeparator());

        var fKeys = new MenuFlyoutSubItem { Text = "功能键 (F1–F12)" };
        foreach (var k in ScriptRow.Hotkeys.Where(x => x.StartsWith('F')))
        {
            var item = new MenuFlyoutItem { Text = k == script.Hotkey ? $"{k}（当前）" : k };
            item.Click += async (_, _) => await SetHotkeyAsync(script, k);
            fKeys.Items.Add(item);
        }
        menu.Items.Add(fKeys);

        var letters = new MenuFlyoutSubItem { Text = "字母键 (A–Z)" };
        foreach (var k in ScriptRow.Hotkeys.Where(x => x.Length == 1))
        {
            var item = new MenuFlyoutItem { Text = k == script.Hotkey ? $"{k}（当前）" : k };
            item.Click += async (_, _) => await SetHotkeyAsync(script, k);
            letters.Items.Add(item);
        }
        menu.Items.Add(letters);
    }

    private async Task SetHotkeyAsync(ScriptRow script, string? hotkey) => await session.Run(async () =>
    {
        await session.Call("set_script_hotkey", new { script_id = script.Id, expected_revision = script.Revision, hotkey });
        session.Log(hotkey == null ? $"已清除「{script.Name}」快捷键" : $"已绑定「{script.Name}」快捷键 {hotkey}");
        if (reloadCatalog != null) await reloadCatalog();
    });

    private void OptionsChanged(object sender, SelectionChangedEventArgs e) => UpdateControls();

    private void UpdateControls()
    {
        if (StartButton == null) return;
        var active = execution != null ? hub.Active.FirstOrDefault(a => a.Id == execution) : null;
        if (execution != null && active == null) execution = null;

        bool canStart = ScopeCard.HasSelection && Script.SelectedItem != null && (Mode.SelectedIndex != 3 || StopTarget.SelectedItem != null);
        bool hasSlot = hub.Active.Count < ExecutionHub.MaxConcurrentRoots;

        Options.IsEnabled = true;
        StartButton.IsEnabled = execution != null || pending != null || (canStart && hasSlot);
        StartButton.Content = execution != null ? "停止" : pending != null ? "核对启动结果" : "开始";

        PauseButton.Visibility = active != null && active.Status is "running" or "starting" ? Visibility.Visible : Visibility.Collapsed;
        ResumeButton.Visibility = active != null && active.Status == "paused" ? Visibility.Visible : Visibility.Collapsed;
        bool showParallel = (execution != null && canStart && hasSlot) || pendingParallel != null;
        StartParallelButton.Visibility = showParallel ? Visibility.Visible : Visibility.Collapsed;
        StartParallelButton.IsEnabled = showParallel;
        StartParallelButton.Content = pendingParallel != null ? "核对并行启动" : "并行再启动";

        Count.IsEnabled = Mode.SelectedIndex == 1;
        StopTarget.Visibility = Mode.SelectedIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
        OutputBox.Refresh();
    }

    internal Task<(int X, int Y)?> PickPoint(RecordingPoint? anchor) => ScopeCard.PickPointAsync(anchor);

    internal Task<FlowRegion?> PickRect() => ScopeCard.PickRectAsync();

    internal Task<Dictionary<string, object?>> BuildDebugContextAsync() => ScopeCard.BuildDebugContextAsync();

    internal async Task<(bool Proceed, string? Token)> AcquireDebugOutputTokenAsync(string scriptId, string source)
    {
        var usage = ScriptAssembly.OcrUsage(source);
        if (!OutputBox.ExplicitModeSelected && !usage.Export && OutputBox.PathFor(scriptId) == null)
            return (true, null);
        var token = await OutputBox.AcquireTokenAsync(scriptId, true);
        return token == null ? (false, null) : (true, token);
    }

    internal Task<(Dictionary<string, object?> Context, Dictionary<string, object?>? IsolatedApp)?> RecordingContext(XamlRoot root)
        => ScopeCard.PickRecordingAsync(root);

    internal string? OutputPathFor(string key) => OutputBox.PathFor(key);
    internal Task DiscardOutput(string key) => OutputBox.DiscardAsync(key);
    internal Task AssignOutput(string draft, string script) => OutputBox.AssignAsync(draft, script);
    internal Task<string?> ChooseOutput(string key, string? mode = null) => OutputBox.ChooseAsync(key, mode);

    private async Task<PendingLaunch?> MakePendingLaunchAsync(ScriptRow? explicitScript = null)
    {
        var activeSession = session.Host?.Events.Session ?? throw new InvalidOperationException("引擎会话尚未就绪。");
        var script = explicitScript ?? Script.SelectedItem as ScriptRow;
        if (!ScopeCard.HasSelection || script == null)
            throw new InvalidOperationException("请选择操作区域和脚本。");

        string mode = Mode.SelectedIndex switch { 1 => "count", 2 => "forever", 3 => "until_target", _ => "once" };
        if (mode == "count" && (!double.IsFinite(Count.Value) || Count.Value < 1 || Count.Value != Math.Truncate(Count.Value)))
            throw new InvalidOperationException("运行次数必须是正整数。");
        string? stopTargetId = null;
        if (mode == "until_target")
            stopTargetId = (StopTarget.SelectedItem as CatalogItem)?.Id ?? throw new InvalidOperationException("请选择停止目标。");

        double freq = double.IsFinite(FrequencyHz.Value) ? Math.Clamp(FrequencyHz.Value, 0.1, 30) : 1;
        long timeoutMs = double.IsFinite(TotalTimeoutMs.Value) && TotalTimeoutMs.Value >= 0 ? (long)TotalTimeoutMs.Value : 0;

        var args = ExecutionHub.ParseJsonObject(Arguments.Text, "脚本参数");
        bool? allowExit = loadingDefaults ? null : (AllowExitBox.IsChecked == true);
        var request = await ScopeCard.BuildContextAsync(allowExit);
        var source = (await session.Call("load_script", new { script_id = script.Id })).GetProperty("source").GetString()!;
        if (!await OcrModelDialog.EnsureAsync(session, XamlRoot, source))
        {
            RunStatus.Text = "已取消选择 OCR 模型。";
            return null;
        }
        string clientRunId = Guid.NewGuid().ToString();
        request["script_id"] = script.Id;
        request["args"] = args;
        request["mode"] = mode;
        if (mode == "count") request["iterations"] = (int)Count.Value;
        if (mode == "until_target") request["stop_target_id"] = stopTargetId;
        request["debug"] = false;
        request["frequency_hz"] = freq;
        request["total_timeout_ms"] = timeoutMs;
        request["client_run_id"] = clientRunId;

        var usage = ScriptAssembly.OcrUsage(source);
        bool needOutput = OutputBox.ExplicitModeSelected || usage.Export || OutputBox.PathFor(script.Id) != null;
        if (needOutput)
        {
            var token = await OutputBox.AcquireTokenAsync(script.Id, true);
            if (token == null) { RunStatus.Text = "已取消选择 TXT 文件。"; return null; }
            request["output_token"] = token;
        }
        if (!string.Equals(session.Host?.Events.Session, activeSession, StringComparison.Ordinal))
            throw new InvalidOperationException("引擎会话已切换，原启动准备已失效，请重新发起。");
        return new PendingLaunch
        {
            Session = activeSession,
            Command = "execute_script",
            Kind = "script",
            Title = script.Name,
            ScriptId = script.Id,
            ClientRunId = clientRunId,
            Parameters = request,
        };
    }

    internal async Task TriggerByHotkeyAsync(ScriptRow script) => await session.Run(async () =>
    {
        var launch = pendingHotkeys.GetValueOrDefault(script.Id);
        if (launch == null)
        {
            if (hub.Active.Count >= ExecutionHub.MaxConcurrentRoots)
                throw new InvalidOperationException("已有 3 个任务在运行，请先停止其中一个再通过热键启动。");
            launch = await MakePendingLaunchAsync(script);
            if (launch == null) return;
            pendingHotkeys[script.Id] = launch;
        }
        await LaunchPendingAsync(launch,
            onResolved: () => pendingHotkeys.Remove(script.Id),
            onInvalidated: () => pendingHotkeys.Remove(script.Id));
    });

    private async void StartOrStop(object s, RoutedEventArgs e)
    {
        if (execution is { } execId)
        {
            try { await hub.ControlAsync(execId, "stop_script"); }
            catch (Exception ex) { session.Error(ex); }
            return;
        }
        await session.Run(async () =>
        {
            pending ??= await MakePendingLaunchAsync();
            if (pending == null) return;
            await LaunchPendingAsync(pending, onResolved: () => pending = null, onInvalidated: () => pending = null);
        });
    }

    private async void StartParallel(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        var launch = pendingParallel;
        if (launch == null)
        {
            if (hub.Active.Count >= ExecutionHub.MaxConcurrentRoots)
                throw new InvalidOperationException("已有 3 个任务在运行，请先停止其中一个再并行启动。");
            launch = await MakePendingLaunchAsync();
            if (launch == null) return;
            pendingParallel = launch;
        }
        await LaunchPendingAsync(launch,
            onResolved: () => pendingParallel = null,
            onInvalidated: () => pendingParallel = null);
    });

    private async Task LaunchPendingAsync(PendingLaunch launch, Action onResolved, Action onInvalidated)
    {
        try
        {
            var outcome = await hub.LaunchWithVerificationAsync(launch, onResolved, onInvalidated);
            if (outcome.Active != null)
            {
                execution = outcome.ExecutionId;
                RunStatus.Text = outcome.Active.CompactSummary;
            }
            else if (outcome.Terminal != null)
            {
                execution = null;
                RunStatus.Text = ExecutionHub.FormatTerminalMessage(outcome.Terminal);
            }
        }
        finally { UpdateControls(); }
    }

    private async void PauseOrResume(object s, RoutedEventArgs e)
    {
        if (execution is not { } execId) return;
        var active = hub.Active.FirstOrDefault(a => a.Id == execId);
        if (active == null) return;
        try { await hub.ControlAsync(execId, active.Status == "paused" ? "resume_script" : "pause_script"); }
        catch (Exception ex) { session.Error(ex); }
    }

    private void OnHubStateUpdated(ActiveExecution item)
    {
        if (item.Id != execution) return;
        if (item.IsTerminal)
        {
            RunStatus.Text = ExecutionHub.FormatTerminalMessage(item);
            execution = null;
        }
        else
        {
            RunStatus.Text = item.CompactSummary;
        }
        UpdateControls();
    }

    private void OnHubChanged()
    {
        if (execution == null && hub.Selected is { Kind: "script", IsTerminal: false } sel)
        {
            execution = sel.Id;
            RunStatus.Text = sel.CompactSummary;
        }
        UpdateControls();
    }

    internal void ApplyState(JsonElement state) => hub.ApplyStatePayload(state);

    internal void Reset()
    {
        execution = null;
        pending = pendingParallel = null;
        pendingHotkeys.Clear();
        appliedDefaults = false;
        OutputBox.Reset();
        ScopeCard.Reset();
        RunStatus.Text = "";
        UpdateControls();
    }
}
