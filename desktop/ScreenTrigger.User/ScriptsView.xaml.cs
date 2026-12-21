using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using ScreenTrigger.Host;

namespace ScreenTrigger.User;

public sealed partial class ScriptsView : UserControl
{
    private sealed class ParamDraft
    {
        public string Name { get; set; } = "";
        public string Type { get; set; } = "string";
        public bool Required { get; set; }
        public bool HasDefault { get; set; }
        public string DefaultText { get; set; } = "";
        public string Description { get; set; } = "";
        public JsonElement? OriginalElement { get; init; }
        public string? OriginalName { get; init; }
        public string? OriginalType { get; init; }
        public bool OriginalRequired { get; init; }
        public bool OriginalHasDefault { get; init; }
        public string? OriginalDefaultText { get; init; }
        public string? OriginalDescription { get; init; }

        public ParamDraft CloneForEdit() => new()
        {
            Name = Name,
            Type = Type,
            Required = Required,
            HasDefault = HasDefault,
            DefaultText = DefaultText,
            Description = Description,
            OriginalElement = OriginalElement,
            OriginalName = OriginalName,
            OriginalType = OriginalType,
            OriginalRequired = OriginalRequired,
            OriginalHasDefault = OriginalHasDefault,
            OriginalDefaultText = OriginalDefaultText,
            OriginalDescription = OriginalDescription,
        };

        public bool MatchesOriginal() =>
            OriginalElement.HasValue &&
            Name.Trim() == OriginalName &&
            Type == OriginalType &&
            Required == OriginalRequired &&
            HasDefault == OriginalHasDefault &&
            (!HasDefault || DefaultText == OriginalDefaultText) &&
            Description.Trim() == OriginalDescription;
    }

    private static readonly string[] ParamTypes = ["string", "number", "boolean", "object", "array"];

    private readonly UserSession session;
    private readonly WorkView work;
    private readonly ExecutionHub? hub;
    private ScriptRow? editing;
    private List<CatalogItem> targets = [];
    private string originalName = "", originalSource = "", luaSource = "", displayedLua = "";
    private string? syntaxSource;
    private string? originalHotkey, draftHotkey;
    private List<ParamDraft> originalParams = [], draftParams = [];
    private ActionPolicySpec originalPolicy = new(), draftPolicy = new();
    private bool loading, recordingDraft, hadExistingPolicy, policyTouched, paramsTouched;
    private string? recording, debugRunId;
    private string outputDraft = "";
    private readonly DispatcherTimer recordingTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool pollingRecording, updatingFrames;
    private int debugRevision, variablePage;
    private JsonElement variableData;
    internal IReadOnlyList<ScriptRow> Rows { get; private set; } = [];

    internal ScriptsView(UserSession session, WorkView work, ExecutionHub? hub = null)
    {
        InitializeComponent();
        this.session = session; this.work = work; this.hub = hub;
        recordingTimer.Tick += PollRecording;
        Assembly.Run = session.Run;
        Assembly.GetDataRoot = async () => (await session.Call("get_config", new { })).GetProperty("data_root").GetString();
        Assembly.PreviewRegex = async (text, pattern, group, mode) =>
            (await session.Call("preview_regex", new { text, pattern, group, mode })).GetProperty("value");
        Assembly.Filter = () => (GroupFilter.SelectedItem as CatalogItem)?.Id;
        Assembly.PickPoint = work.PickPoint;
        Assembly.PickRect = work.PickRect;
        Assembly.Scripts = () => Rows;
        Assembly.CurrentScriptId = () => editing?.Id;
        Assembly.SelectedLineChanged += line => { if (DebugDrawer?.Visibility == Visibility.Visible) BreakpointLine.Value = line; };
        Assembly.Changed += RefreshExport;
        if (this.hub != null)
        {
            this.hub.StateUpdated += OnHubStateUpdated;
            this.hub.LogMessageReceived += OnHubLogReceived;
        }
    }

    internal async Task Reload()
    {
        Rows = (await session.List("list_scripts")).Select(doc => new ScriptRow(doc)).ToList();
        ScriptList.ItemsSource = Rows;
        EmptyLibrary.Visibility = Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    internal string? NameForId(string id) => Rows.FirstOrDefault(s => s.Id == id)?.Name;

    internal async Task OpenScriptByIdAsync(string scriptId, bool openDebugger = false, string? executionId = null)
    {
        if (!await LeaveEditor()) return;
        var loaded = await session.Call("load_script", new { script_id = scriptId });
        await OpenEditor(new(loaded.GetProperty("script")), loaded.GetProperty("source").GetString()!);
        if (openDebugger)
        {
            ModeSwitch.IsOn = true;
            DebugToggle.IsChecked = true;
            DebugDrawer.Visibility = Visibility.Visible;
            if (!string.IsNullOrEmpty(executionId))
            {
                debugRunId = executionId;
                await RefreshDebugStateAsync();
            }
            await RefreshBreakpointsAsync();
        }
    }

    private async Task OpenEditor(ScriptRow? row, string text, bool recorded = false, string? suggestedName = null)
    {
        var library = (await session.Call("list_groups", new { })).GetProperty("groups");
        var groups = new List<CatalogItem> { new("*", "全部分组"), new(null, "未分组") };
        groups.AddRange(library.EnumerateArray().Select(g => new CatalogItem(g.GetProperty("id").GetString(),
            new string('　', g.GetProperty("depth").GetInt32()) + g.GetProperty("name").GetString())));
        targets = (await session.List("list_targets")).Select(t => new CatalogItem(t.GetProperty("id").GetString(),
            $"#{t.GetProperty("sample_no")}　{t.GetProperty("name")}", t)).ToList();
        loading = true;
        try
        {
            GroupFilter.ItemsSource = groups; GroupFilter.SelectedIndex = 0;
            editing = row;
            outputDraft = Guid.NewGuid().ToString();
            recordingDraft = recorded;
            ScriptName.Text = originalName = row?.Name ?? suggestedName ?? "";
            ScriptName.PlaceholderText = recorded && suggestedName == null ? "编号 01–99 已用完，请输入名称" : "脚本名称";
            originalSource = text;
            InitMetadataState(row);
            Assembly.LoadSource(text, targets);
            SetLua(text);
            ModeSwitch.IsOn = !recorded && Assembly.OnlyCustomLua;
            DebugToggle.IsChecked = false;
            DebugDrawer.Visibility = Visibility.Collapsed;
            ResetDebugUi();
            ShowMode();
            EditorTitle.Text = row == null ? "新建脚本" : "编辑脚本";
            Library.Visibility = Visibility.Collapsed; Editor.Visibility = Visibility.Visible;
        }
        finally { loading = false; }
        DispatcherQueue.TryEnqueue(() => ScriptName.Focus(FocusState.Programmatic));
    }

    private void InitMetadataState(ScriptRow? row, bool preserveDraftHotkey = false, string? pendingHotkey = null)
    {
        originalHotkey = row?.Hotkey;
        draftHotkey = preserveDraftHotkey ? pendingHotkey : row?.Hotkey;
        hadExistingPolicy = row != null && row.Document.TryGetProperty("action_policy", out var ap) && ap.ValueKind == JsonValueKind.Object;
        originalPolicy = draftPolicy = row != null ? ActionPolicyCodec.FromJson(row.Document) : new ActionPolicySpec();
        policyTouched = paramsTouched = false;
        originalParams = [];
        draftParams = [];
        if (row != null && row.Document.TryGetProperty("parameters", out var parms) && parms.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in parms.EnumerateArray())
            {
                var def = p.GetProperty("default");
                bool hasDefault = def.ValueKind != JsonValueKind.Null;
                string defText = def.ValueKind switch
                {
                    JsonValueKind.Null => "",
                    JsonValueKind.String => def.GetString() ?? "",
                    _ => def.GetRawText()
                };
                string name = p.GetProperty("name").GetString() ?? "";
                string type = p.GetProperty("type").GetString() ?? "string";
                bool req = p.GetProperty("required").GetBoolean();
                string desc = p.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
                var item = new ParamDraft
                {
                    Name = name,
                    Type = type,
                    Required = req,
                    HasDefault = !req && hasDefault,
                    DefaultText = defText,
                    Description = desc,
                    OriginalElement = p.Clone(),
                    OriginalName = name.Trim(),
                    OriginalType = type,
                    OriginalRequired = req,
                    OriginalHasDefault = !req && hasDefault,
                    OriginalDefaultText = defText,
                    OriginalDescription = desc.Trim(),
                };
                originalParams.Add(item.CloneForEdit());
                draftParams.Add(item);
            }
        }
        PrefillDebugArgs();
        UpdatePropertiesButtonText();
    }

    private void PrefillDebugArgs()
    {
        if (DebugArgs == null) return;
        var defaults = new Dictionary<string, object?>();
        foreach (var p in draftParams)
        {
            if (p.Required || !p.HasDefault) continue;
            if (TryParseDefault(p.Type, p.HasDefault, p.DefaultText, out var parsed) && parsed != null)
                defaults[p.Name] = parsed;
        }
        DebugArgs.Text = defaults.Count == 0 ? "{}" : JsonSerializer.Serialize(defaults, new JsonSerializerOptions { WriteIndented = true });
    }

    private void UpdatePropertiesButtonText()
    {
        if (PropertiesButton == null) return;
        var extra = new List<string>();
        if (draftParams.Count > 0) extra.Add($"{draftParams.Count}参");
        if (!draftPolicy.IsAllInherit) extra.Add("策略");
        if (draftHotkey != null) extra.Add(draftHotkey);
        PropertiesButton.Content = extra.Count == 0 ? "脚本属性" : $"脚本属性 ({string.Join("·", extra)})";
    }

    private void EditorSized(object sender, SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < 680;
        Grid.SetColumnSpan(ScriptName, narrow ? 3 : 1);
        Grid.SetRow(ModeSwitch, narrow ? 1 : 0); Grid.SetColumn(ModeSwitch, narrow ? 0 : 1);
        Grid.SetRow(LibraryPicker, narrow ? 1 : 0); Grid.SetColumn(LibraryPicker, narrow ? 1 : 2);
        ModeSwitch.HorizontalAlignment = HorizontalAlignment.Left;
    }

    private void SetLua(string value)
    {
        ClearSyntaxResult();
        luaSource = value; Source.Text = value; displayedLua = Source.Text;
    }
    private void ClearSyntaxResult()
    {
        syntaxSource = null;
        SyntaxResult.Text = "";
    }
    private string LuaText => Source.Text == displayedLua ? luaSource : ScriptAssembly.MergeEditorText(luaSource, Source.Text);
    private string Draft => ModeSwitch.IsOn ? LuaText : Assembly.Source;
    private void SwitchMode(object s, RoutedEventArgs e)
    {
        if (loading || Assembly == null) return;
        if (ModeSwitch.IsOn) SetLua(Assembly.Source); else Assembly.LoadSource(LuaText, targets);
        ShowMode();
    }
    private void ShowMode()
    {
        LuaPanel.Visibility = ModeSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;
        Assembly.Visibility = ModeSwitch.IsOn ? Visibility.Collapsed : Visibility.Visible;
        RefreshExport();
    }
    private void RefreshExport()
    {
        if (ExportOptions == null || work == null) return;
        ExportOptions.Visibility = ScriptAssembly.OcrUsage(Draft).Export ? Visibility.Visible : Visibility.Collapsed;
        ExportPath.Text = work.OutputPathFor(outputDraft) ?? (editing == null ? null : work.OutputPathFor(editing.Id)) ?? "可在开始工作时选择";
        ToolTipService.SetToolTip(ExportPath, ExportPath.Text);
    }
    private async void ChooseExportFile(object s, RoutedEventArgs e) => await session.Run(async () => {
        await work.ChooseOutput(outputDraft);
        RefreshExport();
    });

    private async void CheckSyntax(object s, RoutedEventArgs e) => await session.Run(async () => {
        var source = LuaText;
        ClearSyntaxResult();
        syntaxSource = source;
        var result = await session.Call("validate_script", new { source });
        bool current = ModeSwitch.IsOn && syntaxSource == source && LuaText == source;
        if (Environment.GetEnvironmentVariable("ST_IPC_TRACE") == "1")
            Console.Error.WriteLine($"[script-syntax] current={current} diagnostics={result.GetProperty("diagnostics").GetArrayLength()}");
        if (!current) return;
        var diagnostics = result.GetProperty("diagnostics").EnumerateArray().ToList();
        SyntaxResult.Text = diagnostics.Count == 0 ? "语法检查通过" : string.Join("\n",
            diagnostics.Select(d => $"第 {d.GetProperty("line")} 行 · {d.GetProperty("message")}"));
        if (diagnostics.Count > 0 && diagnostics[0].TryGetProperty("line", out var lineProp) && lineProp.ValueKind == JsonValueKind.Number)
            SelectSourceLine(lineProp.GetInt32());
    });

    private void SelectSourceLine(int lineOneBased)
    {
        var text = Source.Text ?? "";
        int line = 1, start = 0;
        while (line < lineOneBased && start < text.Length)
        {
            if (text[start++] == '\r')
            {
                if (start < text.Length && text[start] == '\n') start++;
                line++;
            }
            else if (text[start - 1] == '\n') line++;
        }
        int end = start;
        while (end < text.Length && text[end] is not ('\r' or '\n')) end++;
        Source.Focus(FocusState.Programmatic);
        Source.Select(start, Math.Max(0, end - start));
    }

    private void ListLuaTargets(object sender, object e)
    {
        var menu = (MenuFlyout)sender;
        menu.Items.Clear();
        string? group = Assembly.Filter();
        foreach (var target in targets.Where(t => group == "*" || t.Document.GetProperty("group_id").GetString() == group))
        {
            var item = new MenuFlyoutItem { Text = target.Label };
            item.Click += (_, _) => {
                Source.SelectedText = new StepField("目标", FieldKind.Target).Literal(target.Id!);
                Source.Focus(FocusState.Programmatic);
            };
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuFlyoutItem { Text = "所选分组暂无目标", IsEnabled = false });
    }
    private void SourceChanged(object s, TextChangedEventArgs e)
    {
        // TextChanged from SetLua can arrive after validation of that same draft.
        if (syntaxSource != null && LuaText != syntaxSource) ClearSyntaxResult();
        if (!loading && ModeSwitch?.IsOn == true) RefreshExport();
    }
    private async void NewScript(object s, RoutedEventArgs e) => await session.Run(() => OpenEditor(null, ""));
    private async void EditScript(object s, RoutedEventArgs e)
    {
        if (((Button)s).DataContext is not ScriptRow row) return;
        await session.Run(async () => {
            var loaded = await session.Call("load_script", new { script_id = row.Id });
            await OpenEditor(new(loaded.GetProperty("script")), loaded.GetProperty("source").GetString()!);
        });
    }

    private static bool TryParseDefault(string type, bool hasDefault, string raw, out object? parsed)
    {
        parsed = null;
        if (!hasDefault) return true;
        if (type == "string") { parsed = raw; return true; }
        var text = raw.Trim();
        if (string.IsNullOrEmpty(text)) return false;
        switch (type)
        {
            case "number":
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    if (doc.RootElement.ValueKind != JsonValueKind.Number) return false;
                    if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double num) || !double.IsFinite(num))
                        return false;
                    parsed = doc.RootElement.Clone();
                    return true;
                }
                catch { return false; }
            case "boolean":
                if (bool.TryParse(text.ToLowerInvariant(), out bool b)) { parsed = b; return true; }
                return false;
            case "object":
            case "array":
                try
                {
                    var elem = JsonSerializer.Deserialize<JsonElement>(text);
                    if (type == "object" && elem.ValueKind != JsonValueKind.Object) return false;
                    if (type == "array" && elem.ValueKind != JsonValueKind.Array) return false;
                    parsed = elem;
                    return true;
                }
                catch { return false; }
            default: return false;
        }
    }

    private async void EditProperties(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        var panel = new StackPanel { Spacing = 12, MinWidth = 440 };

        // 1. Hotkey
        var hotkeyChoices = new List<CatalogItem> { new(null, "未绑定") };
        hotkeyChoices.AddRange(ScriptRow.Hotkeys.Select(k => new CatalogItem(k, k)));
        var hotkeyBox = new ComboBox
        {
            Header = "窗口内运行快捷键（仅限窗口激活且焦点不在输入框时）",
            ItemsSource = hotkeyChoices,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedItem = hotkeyChoices.FirstOrDefault(h => h.Id == draftHotkey) ?? hotkeyChoices[0]
        };
        panel.Children.Add(hotkeyBox);

        // 2. Parameters
        var paramRowsHost = new StackPanel { Spacing = 8 };
        var workingParams = draftParams.Select(p => p.CloneForEdit()).ToList();

        void RebuildParamRows()
        {
            paramRowsHost.Children.Clear();
            foreach (var p in workingParams)
            {
                var card = new Border { Style = (Style)Application.Current.Resources["Card"], Padding = new Thickness(10) };
                var stack = new StackPanel { Spacing = 6 };
                var top = new Grid { ColumnSpacing = 6 };
                top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(108) });
                top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var nameBox = new TextBox { PlaceholderText = "参数名", Text = p.Name };
                nameBox.TextChanged += (_, _) => p.Name = nameBox.Text;
                var typeBox = new ComboBox { ItemsSource = ParamTypes, SelectedItem = ParamTypes.Contains(p.Type) ? p.Type : "string", HorizontalAlignment = HorizontalAlignment.Stretch };
                var delBtn = new Button { Content = "删除" };
                delBtn.Click += (_, _) => { workingParams.Remove(p); RebuildParamRows(); };
                Grid.SetColumn(nameBox, 0); Grid.SetColumn(typeBox, 1); Grid.SetColumn(delBtn, 2);
                top.Children.Add(nameBox); top.Children.Add(typeBox); top.Children.Add(delBtn);

                var bottom = new Grid { ColumnSpacing = 8 };
                bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var reqBox = new CheckBox { Content = "必填", IsChecked = p.Required, VerticalAlignment = VerticalAlignment.Center };
                var hasDefBox = new CheckBox
                {
                    Content = "指定默认值",
                    IsChecked = !p.Required && p.HasDefault,
                    IsEnabled = !p.Required,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var defBox = new TextBox
                {
                    PlaceholderText = p.Required ? "必填项无默认值 (null)" : p.HasDefault ? "默认值" : "默认 null",
                    Text = !p.Required && p.HasDefault ? p.DefaultText : "",
                    IsEnabled = !p.Required && p.HasDefault
                };
                defBox.TextChanged += (_, _) =>
                {
                    p.DefaultText = defBox.Text;
                    if (!p.Required && !string.IsNullOrEmpty(defBox.Text) && !p.HasDefault)
                    {
                        p.HasDefault = true;
                        hasDefBox.IsChecked = true;
                        defBox.PlaceholderText = "默认值";
                    }
                };
                hasDefBox.Checked += (_, _) =>
                {
                    if (p.Required) return;
                    p.HasDefault = true;
                    defBox.IsEnabled = true;
                    defBox.PlaceholderText = p.Type == "string" ? "字符串默认值（可为空串或空格）" : "默认值";
                };
                hasDefBox.Unchecked += (_, _) =>
                {
                    p.HasDefault = false;
                    p.DefaultText = "";
                    defBox.Text = "";
                    defBox.IsEnabled = false;
                    defBox.PlaceholderText = p.Required ? "必填项无默认值 (null)" : "默认 null";
                };
                reqBox.Checked += (_, _) =>
                {
                    p.Required = true;
                    p.HasDefault = false;
                    p.DefaultText = "";
                    hasDefBox.IsChecked = false;
                    hasDefBox.IsEnabled = false;
                    defBox.Text = "";
                    defBox.IsEnabled = false;
                    defBox.PlaceholderText = "必填项无默认值 (null)";
                };
                reqBox.Unchecked += (_, _) =>
                {
                    p.Required = false;
                    hasDefBox.IsEnabled = true;
                    hasDefBox.IsChecked = p.HasDefault;
                    defBox.IsEnabled = p.HasDefault;
                    defBox.PlaceholderText = p.HasDefault ? (p.Type == "string" ? "字符串默认值（可为空串或空格）" : "默认值") : "默认 null";
                };
                typeBox.SelectionChanged += (_, _) =>
                {
                    p.Type = typeBox.SelectedItem as string ?? "string";
                    if (!p.Required && p.HasDefault)
                        defBox.PlaceholderText = p.Type == "string" ? "字符串默认值（可为空串或空格）" : "默认值";
                };
                Grid.SetColumn(reqBox, 0); Grid.SetColumn(hasDefBox, 1); Grid.SetColumn(defBox, 2);
                bottom.Children.Add(reqBox); bottom.Children.Add(hasDefBox); bottom.Children.Add(defBox);

                var descBox = new TextBox { PlaceholderText = "参数说明（可选）", Text = p.Description };
                descBox.TextChanged += (_, _) => p.Description = descBox.Text;

                stack.Children.Add(top);
                stack.Children.Add(bottom);
                stack.Children.Add(descBox);
                card.Child = stack;
                paramRowsHost.Children.Add(card);
            }
            if (workingParams.Count == 0)
            {
                paramRowsHost.Children.Add(new TextBlock { Text = "尚未声明参数。",
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });
            }
        }
        RebuildParamRows();
        var addParam = new Button { Content = "+ 添加声明参数" };
        addParam.Click += (_, _) => { workingParams.Add(new ParamDraft { Name = $"arg{workingParams.Count + 1}" }); RebuildParamRows(); };
        var paramSection = new StackPanel { Spacing = 8 };
        paramSection.Children.Add(paramRowsHost);
        paramSection.Children.Add(addParam);
        panel.Children.Add(new Expander { Header = "声明运行参数 (Script.parameters)", Content = paramSection, HorizontalAlignment = HorizontalAlignment.Stretch, IsExpanded = workingParams.Count > 0 });

        // 3. Action Policy
        var (policyPanel, readPolicy) = ActionPolicyEditor.BuildEditorPanel(true, true, draftPolicy, "继承全局设置");
        panel.Children.Add(new Expander { Header = "脚本级默认拟人策略 (action_policy)", Content = policyPanel, HorizontalAlignment = HorizontalAlignment.Stretch, IsExpanded = !draftPolicy.IsAllInherit });

        var error = new TextBlock { TextWrapping = TextWrapping.Wrap,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"] };
        panel.Children.Add(error);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = "脚本属性与元数据",
            Content = new ScrollViewer { Content = panel, MaxHeight = 520 },
            PrimaryButtonText = "应用", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary
        };
        ActionPolicySpec? nextPolicy = null;
        dialog.PrimaryButtonClick += (dlgSender, args) =>
        {
            try
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var p in workingParams)
                {
                    var name = p.Name.Trim();
                    if (string.IsNullOrEmpty(name)) throw new FormatException("参数名不能为空。");
                    if (!names.Add(name)) throw new FormatException($"参数名「{name}」重复。");
                    if (!p.Required && p.HasDefault && !TryParseDefault(p.Type, p.HasDefault, p.DefaultText, out _))
                        throw new FormatException($"参数「{name}」的默认值不符合类型 {p.Type}。");
                }
                nextPolicy = readPolicy();
            }
            catch (FormatException ex) { args.Cancel = true; error.Text = ex.Message; }
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || nextPolicy == null) return;

        draftHotkey = (hotkeyBox.SelectedItem as CatalogItem)?.Id;
        draftParams = workingParams;
        draftPolicy = nextPolicy;
        paramsTouched = editing == null
            ? draftParams.Count > 0
            : draftParams.Count != originalParams.Count || draftParams.Any(p => !p.MatchesOriginal());
        policyTouched = !Equals(nextPolicy, originalPolicy);
        PrefillDebugArgs();
        UpdatePropertiesButtonText();
    });

    private List<object> SerializeDraftParameters() => draftParams.Select(p =>
    {
        if (editing != null && p.MatchesOriginal() && p.OriginalElement is { } untouched)
            return (object)untouched;
        object? defVal = null;
        if (!p.Required && p.HasDefault)
            TryParseDefault(p.Type, true, p.DefaultText, out defVal);
        return (object)new { name = p.Name.Trim(), type = p.Type, required = p.Required, @default = defVal, description = p.Description.Trim() };
    }).ToList();

    private void ShowLibrary()
    {
        ClearSyntaxResult();
        editing = null; recordingDraft = false; debugRunId = null;
        ResetDebugUi();
        Editor.Visibility = Visibility.Collapsed; Library.Visibility = Visibility.Visible;
        DispatcherQueue.TryEnqueue(() => { if (IsLoaded && Library.Visibility == Visibility.Visible) NewButton.Focus(FocusState.Programmatic); });
    }

    private bool IsEditorDirty() =>
        recordingDraft || originalName != ScriptName.Text || originalSource != Draft || paramsTouched || policyTouched || originalHotkey != draftHotkey;

    private async Task SaveDraft()
    {
        if (string.IsNullOrWhiteSpace(ScriptName.Text)) throw new InvalidOperationException("请填写脚本名称。");
        string source = Draft;
        if (source.Contains("--[[ScreenTrigger.v2:", StringComparison.Ordinal) ||
            source.Contains("--[[ScreenTrigger.flow:", StringComparison.Ordinal))
        {
            var parsedSteps = ScriptAssembly.Read(source);
            AutomationOptions.ValidatePairs(parsedSteps);
            FlowValidator.ValidateAll(parsedSteps, Rows);
            if (source != originalSource)
            {
                var check = await session.Call("validate_script", new { source });
                var errors = check.GetProperty("diagnostics");
                if (errors.GetArrayLength() > 0)
                    throw new InvalidOperationException($"第 {errors[0].GetProperty("line")} 行 · {errors[0].GetProperty("message")}");
                if (source != Draft) throw new InvalidOperationException("检查期间草稿已更改，请再次保存。");
            }
        }
        string? targetHotkey = draftHotkey;
        bool needsDocumentSave = editing == null || recordingDraft || originalName != ScriptName.Text ||
            originalSource != source || paramsTouched || policyTouched;
        bool documentSavedThisAttempt = false;

        if (needsDocumentSave)
        {
            var draft = new Dictionary<string, object?>
            {
                ["name"] = ScriptName.Text.Trim(),
                ["source"] = source,
                ["parameters"] = paramsTouched || editing == null
                    ? SerializeDraftParameters()
                    : editing.Document.GetProperty("parameters")
            };
            if (!draftPolicy.IsAllInherit || (policyTouched && hadExistingPolicy))
                draft["action_policy"] = draftPolicy.ToJsonObject(clearAllWhenInherit: hadExistingPolicy);
            if (editing != null) { draft["script_id"] = editing.Id; draft["expected_revision"] = editing.Revision; }
            else if (recordingDraft && originalName == ScriptName.Text) draft["number_recording"] = true;
            var result = await session.Call("save_script", draft);
            editing = new ScriptRow(result.GetProperty("script"));
            originalName = ScriptName.Text; originalSource = source;
            recordingDraft = false;
            InitMetadataState(editing, preserveDraftHotkey: true, pendingHotkey: targetHotkey);
            documentSavedThisAttempt = true;

            if (ScriptAssembly.OcrUsage(source).Export || LuaSyntax.Lex(source).Any(t => t.Text == "save_png")) await work.AssignOutput(outputDraft, editing.Id);
            else { await work.DiscardOutput(outputDraft); await work.DiscardOutput(editing.Id); }
            session.Log($"已保存脚本「{editing.Name}」（修订 {editing.Revision}）");
        }

        if (targetHotkey != editing!.Hotkey)
        {
            try
            {
                var hotkeyRes = await session.Call("set_script_hotkey", new { script_id = editing.Id, expected_revision = editing.Revision, hotkey = targetHotkey });
                editing = new ScriptRow(hotkeyRes.GetProperty("script"));
                session.Log(targetHotkey == null ? $"已清除「{editing.Name}」快捷键" : $"已绑定「{editing.Name}」快捷键 {targetHotkey}");
            }
            catch (Exception ex) when (documentSavedThisAttempt)
            {
                try { await Reload(); } catch { /* Best-effort refresh so committed revision is reflected. */ }
                throw new InvalidOperationException(
                    $"部分保存成功：脚本属性与正文已提交（修订 {editing.Revision}），但快捷键保存失败：{ex.Message}。再次点击「保存」将仅重试快捷键更新。",
                    ex);
            }
        }
        originalHotkey = draftHotkey = editing.Hotkey;
        UpdatePropertiesButtonText();
        await Reload();

        if (DebugDrawer.Visibility == Visibility.Visible) await RefreshBreakpointsAsync();
    }
    private async void Save(object s, RoutedEventArgs e) => await session.Run(async () => { await SaveDraft(); ShowLibrary(); });
    private async void Back(object s, RoutedEventArgs e) => await session.Run(async () => { await LeaveEditor(); });

    internal void RestoreFocus()
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!IsLoaded) return;
            if (Editor.Visibility == Visibility.Visible) ScriptName.Focus(FocusState.Programmatic);
            else if (Library.Visibility == Visibility.Visible) NewButton.Focus(FocusState.Programmatic);
        });
    }

    internal async Task<bool> LeaveEditor()
    {
        if (recording != null)
        {
            var prompt = new ContentDialog { XamlRoot = XamlRoot, Title = "取消本次录制？", PrimaryButtonText = "取消录制并离开", CloseButtonText = "留在此页" };
            if (await prompt.ShowAsync() != ContentDialogResult.Primary) { RestoreFocus(); return false; }
            await DiscardRecording();
        }
        if (Editor.Visibility != Visibility.Visible) return true;
        if (IsEditorDirty())
        {
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "是否保存并退出？", Content = "脚本有尚未保存的修改。",
                PrimaryButtonText = "保存并退出", SecondaryButtonText = "放弃修改", CloseButtonText = "继续编辑", DefaultButton = ContentDialogButton.Primary };
            var choice = await dialog.ShowAsync();
            if (choice == ContentDialogResult.None) { RestoreFocus(); return false; }
            if (choice == ContentDialogResult.Primary) await SaveDraft();
        }
        await work.DiscardOutput(outputDraft);
        ShowLibrary();
        return true;
    }
    private async void DeleteScript(object s, RoutedEventArgs e)
    {
        if (((Button)s).DataContext is not ScriptRow row) return;
        await session.Run(async () => {
            await session.Call("delete_script", new { script_id = row.Id, expected_revision = row.Revision });
            await work.DiscardOutput(row.Id);
            session.Log($"已删除脚本「{row.Name}」"); await Reload();
        });
    }

    // --- Debugger ---
    private void ResetDebugUi()
    {
        debugRevision++;
        if (DebugStepPanel == null) return;
        StartDebugButton.IsEnabled = true;
        StopDebugButton.Visibility = Visibility.Collapsed;
        DebugStepPanel.Visibility = Visibility.Collapsed;
        DebugInspectPanel.Visibility = Visibility.Collapsed;
        DebugFeedback.Text = "";
        DebugTargets.Children.Clear();
        DebugCodeLines.Text = DebugVariables.Text = DebugLogs.Text = "";
        BreakpointList.ItemsSource = null;
    }

    private async void ToggleDebug(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        bool open = DebugToggle.IsChecked == true;
        DebugDrawer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (!open) return;
        if (editing == null)
        {
            DebugFeedback.Text = "保存脚本后可添加断点并运行调试。";
            BreakpointList.ItemsSource = null;
            return;
        }
        await RefreshBreakpointsAsync();
        if (debugRunId != null) await RefreshDebugStateAsync();
    });

    private async Task RefreshBreakpointsAsync()
    {
        if (editing == null) { BreakpointList.ItemsSource = null; return; }
        var data = await session.Call("list_breakpoints", new { script_id = editing.Id });
        BreakpointList.ItemsSource = data.GetProperty("items").EnumerateArray().Select(p => new CatalogItem(
            p.GetProperty("id").GetString(),
            $"第 {p.GetProperty("line")} 行" + (p.GetProperty("enabled").GetBoolean() ? "" : " · 源码已改变"), p)).ToList();
    }

    private async void AddBreakpoint(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (editing == null || IsEditorDirty()) await SaveDraft();
        if (editing == null) return;
        int line = double.IsFinite(BreakpointLine.Value) && BreakpointLine.Value >= 1 ? (int)BreakpointLine.Value : 1;
        await session.Call("add_breakpoint", new
        {
            script_id = editing.Id,
            source_hash = editing.Document.GetProperty("source_sha256").GetString(),
            line
        });
        await RefreshBreakpointsAsync();
    });

    private async void RemoveBreakpoint(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (BreakpointList.SelectedItem is not CatalogItem bp) return;
        await session.Call("remove_breakpoint", new { breakpoint_id = bp.Id });
        await RefreshBreakpointsAsync();
    });

    private void BreakpointSelected(object sender, SelectionChangedEventArgs e)
    {
        if (BreakpointList.SelectedItem is CatalogItem bp && bp.Document.TryGetProperty("line", out var l) && l.ValueKind == JsonValueKind.Number)
            SelectSourceLine(l.GetInt32());
    }

    private async void StartDebug(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (hub != null && hub.Active.Count >= ExecutionHub.MaxConcurrentRoots)
            throw new InvalidOperationException("已有 3 个任务在运行，请先停止其中一个再启动调试。");
        if (editing == null || IsEditorDirty()) await SaveDraft();
        if (editing == null) return;
        string source = Draft;
        if (hub != null && !await OcrModelDialog.EnsureAsync(session, XamlRoot, source))
        {
            DebugFeedback.Text = "已取消选择 OCR 模型。";
            return;
        }
        var (proceed, token) = await work.AcquireDebugOutputTokenAsync(editing.Id, source);
        if (!proceed) { DebugFeedback.Text = "已取消选择 TXT 文件。"; return; }

        var args = ExecutionHub.ParseJsonObject(DebugArgs.Text, "调试参数");
        var req = await work.BuildDebugContextAsync();
        req["script_id"] = editing.Id;
        req["args"] = args;
        req["debug"] = true;
        req["client_run_id"] = Guid.NewGuid().ToString();
        if (token != null) req["output_token"] = token;

        try
        {
            var reply = await session.Call("execute_script", req);
            debugRunId = reply.GetProperty("execution_id").GetString()!;
            if (hub != null) await hub.TrackStartedAsync(debugRunId, "script", editing.Name, editing.Id);
            await RefreshDebugStateAsync();
        }
        catch (HostException ex) when (ex.Error.Code != "INTERNAL_ERROR")
        {
            if (token != null && session.Host?.Events.Session is string sid)
                await session.Host.CallAsync(new { op = "discard_text_output", session_id = sid, output_token = token });
            throw;
        }
    });

    private async void StopDebug(object s, RoutedEventArgs e)
    {
        if (debugRunId is not string id) return;
        try
        {
            if (hub != null) await hub.ControlAsync(id, "stop_script");
            else await session.Call("stop_script", new { execution_id = id });
        }
        catch (Exception ex) { session.Error(ex); }
    }

    private async void DebugStep(object s, RoutedEventArgs e) => await session.Run(async () =>
    {
        if (debugRunId == null || ((Button)s).Tag is not string cmd) return;
        await session.Call(cmd, new { execution_id = debugRunId });
        await RefreshDebugStateAsync();
    });

    private void OnHubStateUpdated(ActiveExecution item)
    {
        if (item.Id == debugRunId && Editor.Visibility == Visibility.Visible && DebugDrawer.Visibility == Visibility.Visible)
            _ = RefreshDebugStateAsync();
    }

    private void OnHubLogReceived(string executionId, string message)
    {
        if (executionId == debugRunId && DebugInspectPanel?.Visibility == Visibility.Visible)
            DebugLogs.Text = (DebugLogs.Text + "\n" + message).TrimStart();
    }

    private async Task RefreshDebugStateAsync()
    {
        if (debugRunId is not string id || !session.Ready) return;
        int ticket = ++debugRevision;
        try
        {
            var state = (await session.Call("get_script_state", new { execution_id = id })).GetProperty("state");
            if (ticket != debugRevision || id != debugRunId) return;
            var status = state.GetProperty("status").GetString() ?? "";
            bool terminal = status is "completed" or "cancelled" or "failed";
            bool paused = status == "debug_paused";

            DebugFeedback.Text = Status.RunFeedback.State(state, NameForId);
            StartDebugButton.IsEnabled = terminal;
            StopDebugButton.Visibility = terminal ? Visibility.Collapsed : Visibility.Visible;
            DebugStepPanel.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
            DebugInspectPanel.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
            if (!paused) { DebugTargets.Children.Clear(); DebugCodeLines.Text = DebugVariables.Text = ""; return; }

            var stack = (await session.Call("get_stack", new { execution_id = id })).GetProperty("frames");
            if (ticket != debugRevision) return;
            var frames = stack.EnumerateArray().Select(f =>
            {
                var sid = f.GetProperty("script_id").GetString() ?? "";
                var title = NameForId(sid) ?? sid;
                return new CatalogItem(f.GetProperty("frame_id").GetString(), $"{title} · 第 {f.GetProperty("line")} 行", f);
            }).ToList();
            updatingFrames = true;
            DebugFrames.ItemsSource = frames;
            DebugFrames.SelectedIndex = frames.Count > 0 ? 0 : -1;
            updatingFrames = false;
            await ReadDebugVariablesAsync(ticket);
            var logs = await session.Call("get_execution_logs", new { execution_id = id, limit = 100 });
            if (ticket == debugRevision)
                DebugLogs.Text = string.Join("\n", logs.GetProperty("items").EnumerateArray().Select(l => l.GetProperty("message").GetString()));
        }
        catch (Exception ex) { if (ticket == debugRevision) DebugFeedback.Text = ex.Message; }
    }

    private async void SelectDebugFrame(object sender, SelectionChangedEventArgs e)
    {
        if (updatingFrames || DebugInspectPanel.Visibility != Visibility.Visible) return;
        try { await ReadDebugVariablesAsync(debugRevision); }
        catch (Exception ex) { DebugFeedback.Text = ex.Message; }
    }

    private async Task ReadDebugVariablesAsync(int ticket)
    {
        if (DebugFrames.SelectedItem is not CatalogItem frame || debugRunId == null) return;
        var data = await session.Call("get_variables", new { execution_id = debugRunId, frame_id = frame.Id });
        if (ticket != debugRevision || !Equals(DebugFrames.SelectedItem, frame)) return;
        variableData = data; variablePage = 0; ShowDebugVariables();

        string frameScriptId = frame.Document.GetProperty("script_id").GetString()!;
        var loaded = await session.Call("load_script", new { script_id = frameScriptId });
        if (ticket != debugRevision || !Equals(DebugFrames.SelectedItem, frame)) return;
        int line = frame.Document.GetProperty("line").GetInt32();
        if (editing != null && frameScriptId == editing.Id && !IsEditorDirty())
        {
            SelectSourceLine(line);
            if (!ModeSwitch.IsOn) Assembly.SelectStepForLine(line);
        }

        var script = loaded.GetProperty("script");
        if (script.GetProperty("source_sha256").GetString() != frame.Document.GetProperty("source_hash").GetString())
        {
            DebugCodeLines.Text = "已保存的源码已改变，当前调用帧运行在启动时版本。";
            return;
        }
        string[] lines = loaded.GetProperty("source").GetString()!.ReplaceLineEndings("\n").Split('\n');
        DebugCodeLines.Text = string.Join("\n", lines
            .Select((value, index) => (value, number: index + 1))
            .Where(row => Math.Abs(row.number - line) <= 2)
            .Select(row => $"{(row.number == line ? "▶" : " ")} {row.number,4}  {row.value}"));
    }

    private void PageVariables(object sender, RoutedEventArgs e)
    {
        variablePage += int.Parse((string)((Button)sender).Tag, CultureInfo.InvariantCulture);
        ShowDebugVariables();
    }

    private void ShowDebugVariables()
    {
        var items = variableData.GetProperty("variables");
        var page = items.EnumerateArray().Skip(variablePage * 10).Take(10).ToArray();
        DebugTargets.Children.Clear();
        foreach (var variable in page)
            foreach (var (title, detail) in Status.RunFeedback.DebugTargets(variable.GetProperty("value")))
                DebugTargets.Children.Add(new Expander {
                    Header = $"{variable.GetProperty("name")} · {title}", HorizontalAlignment = HorizontalAlignment.Stretch,
                    Content = new TextBlock { Text = detail.TrimEnd(), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
                });
        DebugVariables.Text = string.Join("\n", page
            .Select(v => $"{v.GetProperty("name")} ({v.GetProperty("type")}) = " +
                Status.RunFeedback.VariableReceipt(v.GetProperty("value")) +
                (v.TryGetProperty("result_preview", out var p)
                    ? Status.RunFeedback.DebugMetrics(v.GetProperty("value")) + p.ToString() + "\n" : "") + v.GetProperty("value"))) +
            (variableData.GetProperty("truncated").GetBoolean() ? "\n已达快照预算，部分变量已截断。" : "");
        PrevVars.IsEnabled = variablePage > 0;
        NextVars.IsEnabled = (variablePage + 1) * 10 < items.GetArrayLength();
    }

    // --- Recording ---
    private void ShowRecording(bool active)
    {
        RecordButton.IsEnabled = NewButton.IsEnabled = ScriptList.IsEnabled = !active;
        RecordingPanel.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        PauseRecording.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        ContinueRecording.Visibility = Visibility.Collapsed;
        if (active) recordingTimer.Start(); else recordingTimer.Stop();
    }
    private async void PollRecording(object? sender, object args)
    {
        if (recording is not string id || pollingRecording || session.Busy) return;
        pollingRecording = true;
        try
        {
            var state = await session.Call("get_recording_state", new { recording_id = id });
            if (recording != id || session.Busy) return;
            var status = state.GetProperty("status").GetString();
            PauseRecording.Visibility = status == "recording" ? Visibility.Visible : Visibility.Collapsed;
            ContinueRecording.Visibility = status == "paused" ? Visibility.Visible : Visibility.Collapsed;
            var label = status switch { "paused" => "已暂停", "finished" => "录制已结束", _ => "正在录制" };
            RecordingStatus.Text = $"{label} · {state.GetProperty("action_count")} 个动作";
        }
        catch (HostException ex) when (ex.Error.Code is "INVALID_STATE" or "INVALID_PARAMS")
        {
            if (recording == id && !session.Busy) { EndEngineSession(); session.Error(ex); }
        }
        catch (Exception e) { if (recording == id) RecordingStatus.Text = e.Message; }
        finally { pollingRecording = false; }
    }
    private async void PauseRecordingClick(object s, RoutedEventArgs e) => await session.Run(async () => {
        if (recording != null) await session.Call("pause_recording", new { recording_id = recording });
    });
    private async void ResumeRecording(object s, RoutedEventArgs e) => await session.Run(async () => {
        if (recording != null) await session.Call("resume_recording", new { recording_id = recording });
    });
    private async void StartRecording(object s, RoutedEventArgs e) => await session.Run(async () => {
        var picked = await work.RecordingContext(XamlRoot);
        if (picked == null) return;
        recording = Guid.NewGuid().ToString();
        try
        {
            var payload = new Dictionary<string, object?> { ["recording_id"] = recording, ["context"] = picked.Value.Context };
            if (picked.Value.IsolatedApp != null) payload["isolated_app"] = picked.Value.IsolatedApp;
            await session.Call("start_recording", payload);
            RecordingStatus.Text = picked.Value.IsolatedApp != null ? "正在隔离桌面录制" : "正在录制";
        }
        catch (HostException ex) when (ex.Error.Code == "INTERNAL_ERROR")
        { RecordingStatus.Text = "启动结果待核对，请结束或取消本次录制。"; }
        catch { recording = null; throw; }
        ShowRecording(true);
    });
    private async void FinishRecording(object s, RoutedEventArgs e) => await session.Run(async () => {
        if (recording is not string id) return;
        var draft = await session.Call("finish_recording", new { recording_id = id });
        var compiled = await session.Call("compile_recording", new { scope = draft.GetProperty("scope"), actions = draft.GetProperty("actions"),
            interrupted = draft.GetProperty("interrupted"), suggest_name = true });
        int count = compiled.GetProperty("action_count").GetInt32();
        var omittedList = compiled.GetProperty("omitted");
        int omitted = omittedList.GetArrayLength();
        if (count == 0)
        {
            await ReleaseRecording(id);
            throw new InvalidOperationException($"本次录制没有完整动作（{omitted} 处中止）。");
        }
        if (omitted > 0)
        {
            var reasons = string.Join("\n", omittedList.EnumerateArray().Take(6).Select(o =>
                $"• 第 {o.GetProperty("after")} 步后 · {o.GetProperty("reason").GetString()}"));
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "录制包含中止的动作",
                Content = $"已录到 {count} 个完整动作，另有 {omitted} 处中止：\n{reasons}",
                PrimaryButtonText = "编辑完整动作", CloseButtonText = "放弃录制" };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) { await ReleaseRecording(id); return; }
        }
        await OpenEditor(null, compiled.GetProperty("source").GetString()!, recorded: true,
            suggestedName: compiled.GetProperty("suggested_name").GetString());
        await ReleaseRecording(id);
    });
    private async void CancelRecording(object s, RoutedEventArgs e) => await session.Run(DiscardRecording);
    private async Task DiscardRecording()
    {
        if (recording is not string id) return;
        var state = await session.Call("get_recording_state", new { recording_id = id });
        if (state.GetProperty("status").GetString() is "recording" or "paused")
            await session.Call("cancel_recording", new { recording_id = id });
        await ReleaseRecording(id);
    }
    private async Task ReleaseRecording(string id)
    {
        await session.Call("release_recording_draft", new { recording_id = id });
        recording = null; ShowRecording(false);
    }
    internal void EndEngineSession() { recording = null; debugRunId = null; ResetDebugUi(); ShowRecording(false); }
}
