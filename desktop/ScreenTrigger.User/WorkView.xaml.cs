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
    private string? execution, pendingRunTitle;
    private Dictionary<string, object?>? pending;
    private bool loadingDefaults, appliedDefaults;
    private IReadOnlyList<CatalogItem> stopTargets = [];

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
        HotkeySummary.Text = script?.Hotkey is string k ? $"快捷键：{k}" : "快捷键：未绑定";
        HotkeyPicker.IsEnabled = script != null && session.Ready;
        OutputBox.SetActiveKey(script?.Id, script != null);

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
            if (string.IsNullOrWhiteSpace(Arguments.Text) || Arguments.Text.Trim() == "{}")
            {
                if (defaults.Count > 0) Arguments.Text = JsonSerializer.Serialize(defaults, new JsonSerializerOptions { WriteIndented = true });
            }
        }
        else
        {
            ParameterHints.Visibility = Visibility.Collapsed;
            ParameterHints.Text = "";
        }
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
        StartParallelButton.Visibility = execution != null && canStart && hasSlot ? Visibility.Visible : Visibility.Collapsed;

        Count.IsEnabled = Mode.SelectedIndex == 1;
        StopTarget.Visibility = Mode.SelectedIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
        OutputBox.Refresh();
    }

    internal Task<(int X, int Y)?> PickPoint(RecordingPoint? anchor) => ScopeCard.PickPointAsync(anchor);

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

    private async Task<Dictionary<string, object?>?> MakeRequest(ScriptRow? explicitScript = null)
    {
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
        if (!await hub.EnsureOcrModelIfNeededAsync(XamlRoot, source))
        {
            RunStatus.Text = "已取消选择 OCR 模型。";
            return null;
        }
        request["script_id"] = script.Id;
        request["args"] = args;
        request["mode"] = mode;
        if (mode == "count") request["iterations"] = (int)Count.Value;
        if (mode == "until_target") request["stop_target_id"] = stopTargetId;
        request["debug"] = false;
        request["frequency_hz"] = freq;
        request["total_timeout_ms"] = timeoutMs;
        request["client_run_id"] = Guid.NewGuid().ToString();

        var usage = ScriptAssembly.OcrUsage(source);
        bool needOutput = OutputBox.ExplicitModeSelected || usage.Export || OutputBox.PathFor(script.Id) != null;
        if (needOutput)
        {
            var token = await OutputBox.AcquireTokenAsync(script.Id, true);
            if (token == null) { RunStatus.Text = "已取消选择 TXT 文件。"; return null; }
            request["output_token"] = token;
        }
        pendingRunTitle = script.Name;
        return request;
    }

    internal async Task TriggerByHotkeyAsync(ScriptRow script) => await session.Run(async () =>
    {
        if (hub.Active.Count >= ExecutionHub.MaxConcurrentRoots)
            throw new InvalidOperationException("已有 3 个任务在运行，请先停止其中一个再通过热键启动。");
        var req = await MakeRequest(script);
        if (req == null) return;
        await LaunchRequestAsync(req, script);
    });

    private async void StartOrStop(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (execution != null) { await hub.ControlAsync(execution, "stop_script"); return; }
        pending ??= await MakeRequest();
        if (pending == null) return;
        await LaunchRequestAsync(pending, (ScriptRow)Script.SelectedItem!);
    });

    private async void StartParallel(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        var req = await MakeRequest();
        if (req == null) return;
        await LaunchRequestAsync(req, (ScriptRow)Script.SelectedItem!);
    });

    private async Task LaunchRequestAsync(Dictionary<string, object?> req, ScriptRow script)
    {
        try
        {
            var accepted = await session.Call("execute_script", req);
            var id = accepted.GetProperty("execution_id").GetString()!;
            pending = null;
            execution = id;
            RunStatus.Text = $"「{script.Name}」正在启动";
            session.Log(RunStatus.Text);
            var tracked = await hub.TrackStartedAsync(id, "script", script.Name, script.Id);
            RunStatus.Text = tracked.CompactSummary;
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
        execution = pendingRunTitle = null;
        pending = null;
        appliedDefaults = false;
        OutputBox.Reset();
        ScopeCard.Reset();
        RunStatus.Text = "";
        UpdateControls();
    }
}
