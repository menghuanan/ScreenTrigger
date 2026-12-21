using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace ScreenTrigger.User;

public sealed record AssemblyRow(string Number, string Title, string Detail)
{
    public Visibility DetailVisibility => Detail.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public override string ToString() => $"{Number} {Title} {Detail}".TrimEnd();
}

internal sealed record VisualRow(
    int StepIndex,
    int VisualDepth,
    int InsertAt,
    int InsertDepth,
    bool IsVirtualEmptySlot,
    bool IsCollapsedHeader,
    string BlockKey,
    AssemblyRow Row);

internal readonly record struct InsertPlan(int At, int Depth, bool InsideBlock);

public sealed partial class AssemblyView : UserControl
{
    private List<ScriptStep> steps = [];
    private List<VisualRow> visuals = [];
    private readonly HashSet<string> collapsedKeys = new(StringComparer.Ordinal);
    private IReadOnlyList<CatalogItem> targets = [];
    internal Func<string?> Filter { get; set; } = () => "*";
    internal Func<RecordingPoint?, Task<(int X, int Y)?>>? PickPoint { get; set; }
    internal Func<Task<FlowRegion?>>? PickRect { get; set; }
    internal Func<IReadOnlyList<ScriptRow>> Scripts { get; set; } = () => [];
    internal Func<string?> CurrentScriptId { get; set; } = () => null;
    internal event Action? Changed;
    internal event Action<int>? SelectedLineChanged;
    private string trailing = "";
    internal Func<Func<Task>, Task> Run { get; set; } = action => action();
    internal string Source { get; private set; } = "";
    internal bool OnlyCustomLua => steps.Count != 0 && steps.All(s => s.Action == null && s.Variable == null && s.Flow == null);
    internal IReadOnlyList<LineSpan> LineMap { get; private set; } = [];

    public AssemblyView()
    {
        InitializeComponent();
        BuildPalette();
    }

    private void BuildPalette()
    {
        void AddHeader(string title) => Palette.Children.Add(new TextBlock
        {
            Text = title,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Margin = new(0, 7, 0, 2),
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });

        void AddFlowButton(string label, Func<Task> handler, string? autoId = null)
        {
            var button = new Button
            {
                Content = label,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left
            };
            AutomationProperties.SetAutomationId(button, "AddStep_" + (autoId ?? label));
            button.Click += async (_, _) => await Run(handler);
            Palette.Children.Add(button);
        }

        foreach (var label in new[] { "保存识别结果", "设置变量", "比较与逻辑" })
            AddFlowButton(label, () => ConfigureVariable(label));

        AddHeader("变量处理");
        foreach (var group in DataOptions.Groups.Keys)
            AddFlowButton(group, () => ConfigureData(group));
        AddFlowButton("遍历列表与识别明细", () => ConfigureFor(traverse: true));

        AddHeader("流程编排与分支");
        AddFlowButton("条件分支 (如果)", () => ConfigureIfOrElseIf(FlowKind.If));
        AddFlowButton("否则如果 (ElseIf)", () => InsertElseBranch(isElse: false), "否则如果");
        AddFlowButton("否则分支 (Else)", () => InsertElseBranch(isElse: true), "否则");
        AddFlowButton("多状态分支 Switch", () => ConfigureSwitch(), "多分支 Switch");
        AddFlowButton("增加 Case 分支", () => ConfigureSwitchCase(), "增加 Case");
        AddFlowButton("增加默认 Default", () => InsertSwitchDefault(), "增加 Default");
        AddFlowButton("定次循环 (For)", () => ConfigureFor());
        AddFlowButton("条件循环 (While)", () => ConfigureLoop(FlowKind.While));
        AddFlowButton("后测循环 (Repeat)", () => ConfigureLoop(FlowKind.Repeat));
        AddFlowButton("等待满足再向下", () => ConfigureLoop(FlowKind.WaitUntil));
        AddFlowButton("跳出循环 (Break)", () => InsertBreak());
        AddFlowButton("跳过本次循环 (Continue)", () => InsertContinue(), "跳过本次循环");
        AddFlowButton("定义标签 (Label)", () => ConfigureLabel(), "标签");
        AddFlowButton("跳转到步骤 (Goto)", () => ConfigureGoto(), "跳转");
        AddFlowButton("调用子脚本", () => ConfigureCallScript());
        AddFlowButton("返回调用结果 (Return)", () => ConfigureStopOrReturn(FlowKind.ReturnValue), "返回结果");
        AddFlowButton("主动结束脚本 (Stop)", () => ConfigureStopOrReturn(FlowKind.StopScript), "结束执行");

        AddHeader("常用识别与断言");
        AddFlowButton("OCR 文字定位", () => ConfigureFindText());
        AddFlowButton("OCR 文字点击", () => ConfigureClickText());
        AddFlowButton("等待目标出现/消失", () => ConfigureWaitTarget(), "等待目标出现或消失");
        AddFlowButton("等待文字出现/消失", () => ConfigureWaitText(), "等待文字出现或消失");
        AddFlowButton("视觉断言", () => ConfigureVisualAssert());

        AddHeader("画面变化与进度");
        foreach (var kind in new[] { FlowKind.WaitColor, FlowKind.WaitChange, FlowKind.WaitStable, FlowKind.Progress })
            AddFlowButton(SamplingOptions.Title(kind), () => ConfigureSampling(kind));

        AddHeader("多目标与相对定位");
        foreach (var (op, name) in AutomationOptions.Titles)
        {
            if (op == "pointer") AddHeader("键鼠与动作属性");
            AddFlowButton(name, () => ConfigureAutomation(op), "Automation_" + op);
        }

        AddFlowButton("选中步骤的前置间隔", ConfigureDelay);
        foreach (var group in ScriptAssembly.Actions.GroupBy(a => a.Category))
        {
            AddHeader(group.Key);
            if (group.Key == "鼠标与键盘")
                AddFlowButton("组合快捷键", () => ConfigureHotkey());
            foreach (var action in group)
            {
                var button = new Button
                {
                    Content = action.Name,
                    Tag = action,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left
                };
                AutomationProperties.SetAutomationId(button, "AddStep_" + action.Name);
                button.Click += Add;
                Palette.Children.Add(button);
            }
        }
    }

    internal void LoadSource(string source, IReadOnlyList<CatalogItem> library)
    {
        Source = source;
        targets = library;
        collapsedKeys.Clear();
        steps = ScriptAssembly.Read(source, out trailing);
        Render(steps.Count == 0 ? -1 : 0);
    }

    private string StepBlockKey(int index)
    {
        var s = steps[index];
        return s.Flow?.Id is { Length: > 0 } id ? "F:" + id : $"R:{index}:{s.Label}";
    }

    private void RebuildVisuals()
    {
        LineMap = FlowValidator.BuildLineMap(steps, trailing);
        visuals = [];
        int visualDepth = 0;
        int skipUntil = -1;
        int stepNum = 0;
        var wrapperStack = new Stack<bool>(); // true = internal Switch/TimedDo/WaitWhile wrapper not rendered visibly

        for (int i = 0; i < steps.Count; i++)
        {
            var s = steps[i];
            if (i <= skipUntil) continue;

            if (s.IsScaffold)
            {
                if (s.Boundary)
                {
                    var head = LuaSyntax.Lex(s.Source).FirstOrDefault().Text;
                    if (head is "do" or "while" or "if" or "for" or "repeat" or "function") wrapperStack.Push(true);
                    else if (head is "end" or "until" && wrapperStack.Count > 0) wrapperStack.Pop();
                }
                continue;
            }

            string bHead = s.Boundary ? LuaSyntax.Lex(s.Source).FirstOrDefault().Text : "";
            int myDepth = visualDepth;
            bool isClose = s.Boundary && bHead is "end" or "until";
            bool isBranchHead = s.Boundary && (bHead is "elseif" or "else" || s.Flow?.Kind is FlowKind.SwitchCase or FlowKind.SwitchDefault);

            if (isClose)
            {
                if (visualDepth > 0) visualDepth--;
                myDepth = visualDepth;
            }
            else if (isBranchHead)
            {
                myDepth = Math.Max(0, visualDepth - 1);
            }

            bool isContainerOpen = s.Boundary && !isClose && !isBranchHead;
            string blockKey = isContainerOpen ? StepBlockKey(i) : "";
            bool collapsed = isContainerOpen && collapsedKeys.Contains(blockKey);

            var (_, blockEnd) = collapsed ? ScriptAssembly.BlockSpan(steps, i) : (i, i);
            int hiddenCount = collapsed ? CountVisibleInside(i, blockEnd) : 0;

            stepNum++;
            string prefixGlyph = collapsed ? "▶ " : isContainerOpen ? "▼ " : "";
            string indent = new('　', Math.Min(myDepth, 5));
            string title = indent + prefixGlyph + s.Title + (collapsed ? $"（已折叠 {hiddenCount} 步）" : "");
            string sum = s.Summary(id => targets.FirstOrDefault(t => t.Id == id)?.Label);
            if (s.Before is { } delay) sum = (delay.IsAllInherit ? "继承前置间隔" : delay.SummaryTag) + " · " + sum;
            string lineTag = i < LineMap.Count
                ? (LineMap[i].StartLine == LineMap[i].EndLine ? $"行 {LineMap[i].StartLine}" : $"行 {LineMap[i].StartLine}-{LineMap[i].EndLine}")
                : "";
            string detail = collapsed ? lineTag : string.Join(" · ", new[] { lineTag, sum }.Where(x => !string.IsNullOrEmpty(x)));

            visuals.Add(new VisualRow(
                StepIndex: i,
                VisualDepth: myDepth,
                InsertAt: i + 1,
                InsertDepth: s.Depth,
                IsVirtualEmptySlot: false,
                IsCollapsedHeader: collapsed,
                BlockKey: blockKey,
                Row: new AssemblyRow($"{stepNum:00}", title, detail)));

            if (collapsed)
            {
                skipUntil = blockEnd;
                continue;
            }

            if (isContainerOpen) visualDepth++;

            // Inject virtual empty branch slot right after an empty container/branch header (except Switch container itself whose children are Cases).
            bool expectsDirectUserChildren = (isContainerOpen && s.Flow?.Kind != FlowKind.Switch) || isBranchHead;
            if (expectsDirectUserChildren)
            {
                var (bodyInsertAt, bodyDepth, hasVisibleChildren) = InspectBranchBody(i);
                if (!hasVisibleChildren)
                {
                    string slotIndent = new('　', Math.Min(visualDepth, 5));
                    visuals.Add(new VisualRow(
                        StepIndex: -1,
                        VisualDepth: visualDepth,
                        InsertAt: bodyInsertAt,
                        InsertDepth: bodyDepth,
                        IsVirtualEmptySlot: true,
                        IsCollapsedHeader: false,
                        BlockKey: "",
                        Row: new AssemblyRow("··", $"{slotIndent}＋（此处为空 · 选中后点击右侧添加步骤）", "新步骤将插入此分支内部")));
                }
            }
        }
    }

    private int CountVisibleInside(int openIdx, int closeIdx)
    {
        int n = 0;
        for (int k = openIdx + 1; k <= closeIdx && k < steps.Count; k++)
            if (!steps[k].IsScaffold) n++;
        return n;
    }

    private (int InsertAt, int ChildDepth, bool HasVisible) InspectBranchBody(int headerIndex)
    {
        int cursor = headerIndex + 1;
        // For WaitUntil, descend past WaitClock & WaitWhile & WaitAttempt into WaitWhile's body!
        if (steps[headerIndex].Flow?.Kind == FlowKind.WaitUntil)
        {
            while (cursor < steps.Count && steps[cursor].Flow?.Kind is FlowKind.WaitClock or FlowKind.WaitWhile or FlowKind.WaitAttempt)
                cursor++;
        }
        // Scan until next branch boundary or end/until
        int nested = 0;
        int firstNonScaffold = -1;
        int insertAt = cursor;
        int childDepth = steps[headerIndex].Flow?.Kind == FlowKind.WaitUntil && cursor > 0 && cursor - 1 < steps.Count
            ? steps[Math.Max(0, cursor - 1)].Depth
            : steps[headerIndex].Depth + 1;

        for (int i = cursor; i < steps.Count; i++)
        {
            var s = steps[i];
            if (s.Boundary)
            {
                var tok = LuaSyntax.Lex(s.Source).FirstOrDefault().Text;
                if (tok is "if" or "for" or "while" or "repeat" or "do" or "function"
                    || (tok == "local" && s.Source.Contains("function", StringComparison.Ordinal)))
                {
                    if (!s.IsScaffold && nested == 0 && firstNonScaffold < 0) firstNonScaffold = i;
                    nested++;
                    continue;
                }
                if ((tok is "elseif" or "else") && nested == 0)
                {
                    insertAt = i;
                    break;
                }
                if (tok is "end" or "until")
                {
                    if (nested == 0)
                    {
                        insertAt = i;
                        if (i - 1 >= cursor && steps[i - 1].Flow?.Kind is FlowKind.TimedLoopWait or FlowKind.WaitPacing)
                            insertAt = i - 1;
                        if (insertAt - 1 >= cursor && steps[insertAt - 1].Flow?.Kind == FlowKind.ContinueAnchor)
                            insertAt--;
                        break;
                    }
                    nested--;
                }
            }
            else if (!s.IsScaffold && nested == 0 && firstNonScaffold < 0)
            {
                firstNonScaffold = i;
            }
        }
        if (steps[headerIndex].Boundary)
        {
            // Adjust childDepth cleanly to match enclosing sibling depth
            if (steps[headerIndex].Flow?.Kind is FlowKind.SwitchCase or FlowKind.SwitchDefault)
                childDepth = steps[headerIndex].Depth + 1;
            else if (LuaSyntax.Lex(steps[headerIndex].Source).FirstOrDefault().Text is "elseif" or "else")
                childDepth = steps[headerIndex].Depth + 1;
        }
        return (insertAt, childDepth, firstNonScaffold >= 0);
    }

    private void Render(int selectStepIndex, bool preferVirtualSlotAfter = false)
    {
        RebuildVisuals();
        Steps.ItemsSource = visuals.Select(v => v.Row).ToList();
        int visibleCount = steps.Count(s => !s.IsScaffold);
        StepCount.Text = $"{visibleCount} 步";
        Empty.Visibility = steps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        int vIndex = -1;
        if (selectStepIndex >= 0)
        {
            vIndex = visuals.FindIndex(v => v.StepIndex == selectStepIndex);
            if (preferVirtualSlotAfter && vIndex >= 0 && vIndex + 1 < visuals.Count && visuals[vIndex + 1].IsVirtualEmptySlot)
                vIndex++;
        }
        Steps.SelectedIndex = vIndex;
        if (vIndex >= 0) Steps.ScrollIntoView(Steps.Items[vIndex]);
        UpdateButtons();
    }

    private void RestoreStepFocus()
    {
        // Dialog commands re-enable the workspace when UserSession.Run returns.
        // Replacing ItemsSource also invalidates every previous row container.
        var root = XamlRoot;
        if (root == null) return;
        var rows = visuals;
        var selected = Steps.SelectedItem;
        var origin = FocusManager.GetFocusedElement(root);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!IsLoaded || XamlRoot != root || Visibility != Visibility.Visible || !Steps.IsEnabled ||
                !ReferenceEquals(rows, visuals) || !ReferenceEquals(selected, Steps.SelectedItem))
                return;
            var current = FocusManager.GetFocusedElement(root);
            if (current != null && !ReferenceEquals(current, origin) && !ReferenceEquals(current, Steps)) return;
            if (selected != null)
            {
                Steps.ScrollIntoView(selected);
                Steps.UpdateLayout();
                if (Steps.ContainerFromIndex(Steps.SelectedIndex) is ListViewItem { IsSelected: true } item &&
                    item.Focus(FocusState.Programmatic)) return;
            }
            Steps.Focus(FocusState.Programmatic);
        });
    }

    private bool Commit(List<ScriptStep> candidate, string candidateTrailing, int selectStepIndex, bool selectVirtualInside = false)
    {
        string nextSource, nextTrailing;
        List<ScriptStep> reparsed;
        try
        {
            FlowValidator.Reconcile(candidate);
            FlowValidator.ValidateAll(candidate, Scripts());
            nextSource = ScriptAssembly.Write(candidate, candidateTrailing);
            reparsed = ScriptAssembly.Read(nextSource, out nextTrailing);
            static IEnumerable<string> Ids(List<ScriptStep> rows) =>
                rows.Where(s => s.Flow is { PlainSource: false }).Select(s => s.Flow!.Id);
            if (ScriptAssembly.Write(reparsed, nextTrailing) != nextSource ||
                !Ids(candidate).SequenceEqual(Ids(reparsed)) ||
                candidate.Count(s => s.Variable != null) != reparsed.Count(s => s.Variable != null))
                throw new FormatException("步骤边界或标记无法无损还原，请在 Lua 模式检查源码。");
            FlowValidator.ValidateAll(reparsed, Scripts());
        }
        catch (FormatException error)
        {
            _ = new ContentDialog { XamlRoot = XamlRoot, Title = "无法应用步骤", Content = error.Message, CloseButtonText = "返回" }.ShowAsync();
            return false;
        }
        if (selectStepIndex >= 0 && selectStepIndex < candidate.Count)
        {
            // Keep focus aligned cleanly after Reconcile/Read
            string? trackId = candidate[selectStepIndex].Flow?.Id;
            if (!string.IsNullOrEmpty(trackId))
            {
                int found = reparsed.FindIndex(s => s.Flow?.Id == trackId);
                if (found >= 0) selectStepIndex = found;
            }
        }
        Source = nextSource;
        trailing = nextTrailing;
        steps = reparsed;
        Render(Math.Min(selectStepIndex, steps.Count - 1), selectVirtualInside);
        Changed?.Invoke();
        RestoreStepFocus();
        return true;
    }

    private VisualRow? SelectedVisual =>
        Steps.SelectedIndex >= 0 && Steps.SelectedIndex < visuals.Count ? visuals[Steps.SelectedIndex] : null;

    private void SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private void UpdateButtons()
    {
        var vr = SelectedVisual;
        if (EditStep == null) return;
        bool hasStep = vr is { StepIndex: >= 0 } && vr.StepIndex < steps.Count;
        var step = hasStep ? steps[vr!.StepIndex] : null;

        bool canEdit = false;
        if (step != null)
        {
            if (step.Flow is { } f)
                canEdit = f.Kind is not (FlowKind.Break or FlowKind.Continue or FlowKind.Else or FlowKind.SwitchDefault);
            else if (step.Action is { } a)
                canEdit = a.Fields.Length > 0;
            else if (!step.Boundary)
                canEdit = true;
            else
                canEdit = false;
        }
        EditStep.IsEnabled = canEdit;
        EditStep.Content = step is { Action: null, Variable: null, Flow: null } ? "编辑 Lua" : "编辑";

        bool isCloseBoundary = step is { Boundary: true } && LuaSyntax.Lex(step.Source).FirstOrDefault().Text is "end" or "until";
        bool isBranchBoundary = step is { Boundary: true } && (step.Flow?.Kind is FlowKind.SwitchCase or FlowKind.SwitchDefault
            || LuaSyntax.Lex(step.Source).FirstOrDefault().Text is "elseif" or "else");

        Up.IsEnabled = hasStep && !isCloseBoundary && !isBranchBoundary && vr!.StepIndex > 0;
        Down.IsEnabled = hasStep && !isCloseBoundary && !isBranchBoundary && vr!.StepIndex < steps.Count - 1;
        RemoveStep.IsEnabled = hasStep && (!isCloseBoundary) && step!.Flow?.Kind is not FlowKind.If;
        if (step is { Boundary: true } && !isCloseBoundary && !isBranchBoundary)
        {
            // Whole container deletion (including If, Switch, For, While, Repeat, WaitUntil, plain if/for) is supported!
            RemoveStep.IsEnabled = true;
        }
        DuplicateButton.IsEnabled = hasStep && !isCloseBoundary && !isBranchBoundary;
        bool collapsible = hasStep && step!.Boundary && !isCloseBoundary && !isBranchBoundary;
        CollapseToggle.IsEnabled = collapsible;
        CollapseToggle.Content = vr is { IsCollapsedHeader: true } ? "展开" : "折叠";
        if (hasStep && vr!.StepIndex < LineMap.Count)
            SelectedLineChanged?.Invoke(LineMap[vr.StepIndex].StartLine);
    }

    internal void SelectStepForLine(int luaLine)
    {
        int stepIdx = FlowValidator.StepIndexForLine(steps, trailing, luaLine);
        if (stepIdx < 0) return;
        int vIdx = visuals.FindIndex(v => v.StepIndex == stepIdx);
        if (vIdx >= 0)
        {
            Steps.SelectedIndex = vIdx;
            Steps.ScrollIntoView(Steps.Items[vIdx]);
        }
    }

    private InsertPlan ResolveInsertion()
    {
        var vr = SelectedVisual;
        if (vr != null)
        {
            if (vr.IsVirtualEmptySlot)
                return new(vr.InsertAt, vr.InsertDepth, true);

            if (vr.StepIndex >= 0 && vr.StepIndex < steps.Count)
            {
                var sel = steps[vr.StepIndex];
                if (InsertIntoToggle.IsChecked == true && sel.Boundary)
                {
                    var bHead = LuaSyntax.Lex(sel.Source).FirstOrDefault().Text;
                    if (bHead is not ("end" or "until") && sel.Flow?.Kind != FlowKind.Switch)
                    {
                        var (at, depth, _) = InspectBranchBody(vr.StepIndex);
                        return new(at, depth, true);
                    }
                }
                if (sel.Depth > 0)
                {
                    var (_, end) = ScriptAssembly.BlockSpan(steps, vr.StepIndex);
                    return new(end + 1, sel.Depth, true);
                }
            }
        }
        int rootAt = steps.FindIndex(s => s.Depth == 0 && (s.Label == "返回结果" || s.Flow?.Kind == FlowKind.ReturnValue));
        if (rootAt < 0) rootAt = steps.Count;
        return new(rootAt, 0, false);
    }

    private static int InsertIntoList(List<ScriptStep> list, ref string candidateTrailing, InsertPlan plan, IReadOnlyList<ScriptStep> items)
        => ScriptAssembly.InsertSteps(list, ref candidateTrailing, plan.At, plan.Depth, items);

    private void InsertFlowSteps(IReadOnlyList<ScriptStep> newSteps, bool selectVirtualInside = false)
    {
        var plan = ResolveInsertion();
        var copy = steps.ToList();
        string nextTrailing = trailing;
        int at = InsertIntoList(copy, ref nextTrailing, plan, newSteps);
        int focusOffset = newSteps.TakeWhile(s => s.IsScaffold).Count();
        Commit(copy, nextTrailing, at + focusOffset, selectVirtualInside);
    }

    private void Move(object s, RoutedEventArgs e)
    {
        var vr = SelectedVisual;
        if (vr is not { StepIndex: >= 0 }) return;
        int dir = ReferenceEquals(s, Up) ? -1 : 1;
        try
        {
            var (moved, newIdx) = ScriptAssembly.MoveBlock(steps, vr.StepIndex, dir, Scripts());
            Commit(moved, trailing, newIdx);
        }
        catch (FormatException ex)
        {
            _ = new ContentDialog { XamlRoot = XamlRoot, Title = "已撤销非法移动", Content = ex.Message, CloseButtonText = "确定" }.ShowAsync();
        }
    }

    private void Remove(object s, RoutedEventArgs e)
    {
        var vr = SelectedVisual;
        if (vr is not { StepIndex: >= 0 }) return;
        try
        {
            var (start, end) = steps[vr.StepIndex].Boundary &&
                steps[vr.StepIndex].Flow?.Kind is not (FlowKind.ElseIf or FlowKind.Else or FlowKind.SwitchCase or FlowKind.SwitchDefault)
                ? ScriptAssembly.BlockSpan(steps, vr.StepIndex)
                : (vr.StepIndex, vr.StepIndex);
            var next = ScriptAssembly.DeleteRange(steps, start, end, Scripts());
            Commit(next, trailing, Math.Min(start, next.Count - 1));
        }
        catch (FormatException ex)
        {
            _ = new ContentDialog { XamlRoot = XamlRoot, Title = "无法删除", Content = ex.Message, CloseButtonText = "返回" }.ShowAsync();
        }
    }

    private void Duplicate(object s, RoutedEventArgs e)
    {
        var vr = SelectedVisual;
        if (vr is not { StepIndex: >= 0 }) return;
        try
        {
            var (start, end) = ScriptAssembly.BlockSpan(steps, vr.StepIndex);
            var next = ScriptAssembly.DuplicateBlock(steps, start, end, Scripts());
            Commit(next, trailing, end + 1);
        }
        catch (FormatException ex)
        {
            _ = new ContentDialog { XamlRoot = XamlRoot, Title = "无法复制", Content = ex.Message, CloseButtonText = "返回" }.ShowAsync();
        }
    }

    private void ToggleCollapse(object s, RoutedEventArgs e)
    {
        var vr = SelectedVisual;
        if (vr is not { StepIndex: >= 0 } || !steps[vr.StepIndex].Boundary) return;
        string key = StepBlockKey(vr.StepIndex);
        if (!collapsedKeys.Add(key)) collapsedKeys.Remove(key);
        Render(vr.StepIndex);
        RestoreStepFocus();
    }

    private async void Add(object s, RoutedEventArgs e) => await Run(async () =>
    {
        var action = (AssemblyAction)((Button)s).Tag;
        var step = await Configure(action, null);
        if (step == null) return;
        Insert(step);
    });

    private void Insert(ScriptStep step)
    {
        var plan = ResolveInsertion();
        var copy = steps.ToList();
        string nextTrailing = trailing;
        int at = InsertIntoList(copy, ref nextTrailing, plan, (ScriptStep[])[step with { Depth = plan.Depth }]);
        Commit(copy, nextTrailing, at);
    }

    private async void Edit(object s, RoutedEventArgs e) => await Run(async () =>
    {
        var vr = SelectedVisual;
        if (vr is not { StepIndex: >= 0 }) return;
        int i = vr.StepIndex;
        if (steps[i].Variable is { } variable)
        {
            if (variable.Data != null)
            {
                await ConfigureData(DataOptions.Group(variable.Operation), i);
                return;
            }
            await ConfigureVariable(variable.Query ? "保存识别结果" :
                VariableStep.Tests.Contains(variable.Operation) ? "比较与逻辑" : "设置变量", i);
            return;
        }
        if (steps[i].Flow is { } flow)
        {
            await EditFlowStep(i, flow);
            return;
        }
        if (steps[i].Action is not { } action)
        {
            var raw = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinWidth = 320, MaxHeight = 280 };
            raw.Text = steps[i].Source.ReplaceLineEndings("\r");
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = steps[i].Title, Content = raw, PrimaryButtonText = "应用", CloseButtonText = "取消" };
            string initial = raw.Text;
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && raw.Text != initial)
            {
                var copy = steps.ToList();
                copy[i] = copy[i] with { Source = ScriptAssembly.MergeEditorText(steps[i].Source, raw.Text) };
                Commit(copy, trailing, i);
            }
            return;
        }
        var edited = await Configure(action, steps[i]);
        if (edited != null)
        {
            var copy = steps.ToList();
            copy[i] = edited;
            Commit(copy, trailing, i);
        }
    });

    private async Task<ScriptStep?> Configure(AssemblyAction action, ScriptStep? prior)
    {
        if (action.Fields.Length == 0) return action.Create([]);
        var panel = new StackPanel { Spacing = 8 };
        var values = new List<Func<string>>();
        var inputs = new Dictionary<int, TextBox>();
        foreach (var (field, index) in action.Fields.Select((field, i) => (field, i)))
        {
            string initial = prior?.Values[index] ?? field.Initial;
            if (field.Kind is FieldKind.Key or FieldKind.Button or FieldKind.Target or FieldKind.Scope or FieldKind.Strategy)
            {
                var group = Filter();
                var choices = field.Kind switch
                {
                    FieldKind.Key => StepField.Keys.Select(k => new CatalogItem(k, k)).ToList(),
                    FieldKind.Button => [new("left", "左键"), new("right", "右键"), new("middle", "中键")],
                    FieldKind.Scope => [new("display", "显示器"), new("window", "窗口"), new("region", "选区")],
                    FieldKind.Strategy => [new("relative", "相对尺寸"), new("offset", "像素偏移")],
                    _ => targets.Where(t => t.Id == initial || group == "*" || t.Document.GetProperty("group_id").GetString() == group).ToList()
                };
                var picker = new ComboBox
                {
                    Header = field.Label,
                    ItemsSource = choices,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    PlaceholderText = "请先在所选分组中添加目标",
                    SelectedItem = choices.Find(c => c.Id == initial) ?? (prior == null ? choices.FirstOrDefault() : null)
                };
                panel.Children.Add(picker);
                values.Add(() => (picker.SelectedItem as CatalogItem)?.Id ?? "");
            }
            else
            {
                bool multiline = field.Kind == FieldKind.Text || field.Table;
                var input = new TextBox
                {
                    Header = field.Label,
                    AcceptsReturn = multiline,
                    MaxHeight = 152,
                    TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap
                };
                input.Text = multiline ? initial.ReplaceLineEndings("\r") : initial;
                AutomationProperties.SetAutomationId(input, $"StepParameter{index}");
                inputs[index] = input;
                panel.Children.Add(input);
                values.Add(() => input.Text.ReplaceLineEndings("\n"));
            }
        }
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = action.Name,
            Content = new ScrollViewer { Content = panel },
            PrimaryButtonText = prior == null ? "添加步骤" : "应用",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        bool picking = false;
        dialog.Closing += (_, args) => { if (picking) args.Cancel = true; };
        void AddPick(string title, string id, int index, bool last = false)
        {
            var button = new Button { Content = title };
            AutomationProperties.SetAutomationId(button, id);
            button.Click += async (_, _) =>
            {
                if (picking) return;
                picking = true;
                panel.IsHitTestVisible = false;
                dialog.IsPrimaryButtonEnabled = false;
                try
                {
                    bool path = action.First == "drag_anchor";
                    string[] lines = path ? inputs[0].Text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries) : [];
                    int line = last ? lines.Length - 1 : 0;
                    RecordingPoint? anchor = path
                        ? (lines.Length >= 2 ? RecordingPoint.Parse(lines[line]) : throw new FormatException("拖拽至少需要两个轨迹点。"))
                        : action.First is "click_anchor" or "scroll_anchor" ? RecordingPoint.Parse(string.Join(" ", values.Take(6).Select(f => f()))) : null;
                    var point = await PickPoint!(anchor);
                    if (point is not { } p) return;
                    if (path) { lines[line] = (anchor! with { X = p.X, Y = p.Y }).Row; inputs[0].Text = string.Join("\r", lines); }
                    else { inputs[index].Text = p.X.ToString(); inputs[index + 1].Text = p.Y.ToString(); }
                    error.Text = "";
                }
                catch (Exception ex) { error.Text = ex.Message; }
                finally { picking = false; panel.IsHitTestVisible = true; dialog.IsPrimaryButtonEnabled = true; }
            };
            buttons.Children.Add(button);
        }
        if (PickPoint != null)
        {
            if (action.First is "click_at" or "move_to") AddPick("快速取点", "StepPickXY", 0);
            if (action.First is "click_anchor" or "scroll_anchor") AddPick("快速取点", "StepPickXY", 4);
            if (action.First is "drag" or "drag_anchor") { AddPick("取起点", "StepPickStart", 0); AddPick("取终点", "StepPickEnd", 2, true); }
        }
        bool switchToHotkey = false;
        if (action.First == "press_key")
        {
            var comboBtn = new Button { Content = "切换到多键组合模式 (hotkey)" };
            AutomationProperties.SetAutomationId(comboBtn, "StepSwitchToHotkey");
            comboBtn.Click += (_, _) => { switchToHotkey = true; dialog.Hide(); };
            buttons.Children.Add(comboBtn);
        }
        if (buttons.Children.Count > 0) panel.Children.Add(buttons);
        Func<ActionPolicySpec>? readPolicy = null;
        if (ActionPolicyCodec.Supports(action.First, out bool hasCurve, out bool hasOffset))
        {
            var (policyPanel, reader) = ActionPolicyEditor.BuildEditorPanel(hasCurve, hasOffset, prior?.Policy, "继承脚本/全局策略");
            readPolicy = reader;
            panel.Children.Add(new Expander
            {
                Header = "单步拟人策略（高级）",
                Content = policyPanel,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsExpanded = prior?.Policy is { IsAllInherit: false }
            });
        }
        panel.Children.Add(error);
        ScriptStep? result = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try
            {
                var policy = readPolicy != null ? readPolicy() : new ActionPolicySpec();
                result = action.Create(values.Select(read => read()).ToArray(), prior, policy);
            }
            catch (FormatException ex) { args.Cancel = true; error.Text = ex.Message; }
        };
        var outcome = await dialog.ShowAsync();
        if (switchToHotkey)
        {
            int editIdx = prior != null ? steps.IndexOf(prior) : -1;
            var seedKeys = prior?.Values is { Length: > 0 } pv && !string.IsNullOrEmpty(pv[0]) ? new[] { pv[0] } : null;
            var seedFlow = seedKeys != null ? new FlowStep { Kind = FlowKind.Hotkey, Id = FlowStep.NewId(), Keys = seedKeys } : null;
            await ConfigureHotkey(editIdx, seedFlow);
            return null;
        }
        return outcome == ContentDialogResult.Primary ? result : null;
    }
}
