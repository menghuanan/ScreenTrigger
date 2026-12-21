using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace ScreenTrigger.User;

public sealed partial class AssemblyView
{
    private static ComboBox MakeCombo(string header, IEnumerable<string> items, string? selected = null, string? autoId = null)
    {
        var box = new ComboBox
        {
            Header = header,
            ItemsSource = items.ToArray(),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = 0
        };
        if (selected != null) box.SelectedItem = selected;
        if (autoId != null) AutomationProperties.SetAutomationId(box, autoId);
        return box;
    }

    private static TextBox MakeBox(string header, string initial = "", string? autoId = null, string? placeholder = null)
    {
        var box = new TextBox { Header = header, Text = initial };
        if (placeholder != null) box.PlaceholderText = placeholder;
        if (autoId != null) AutomationProperties.SetAutomationId(box, autoId);
        return box;
    }

    private async Task<bool> RunValidatedDialogAsync(string title, StackPanel panel, string primaryText, Func<Action<bool>, Task> validateAndPrepare)
    {
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        AutomationProperties.SetAutomationId(error, "FlowValidationError");
        panel.Children.Add(error);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new ScrollViewer { Content = panel, MaxHeight = 520 },
            PrimaryButtonText = primaryText,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                bool cancel = false;
                await validateAndPrepare(c => cancel = c);
                args.Cancel = cancel;
            }
            catch (FormatException ex) { args.Cancel = true; error.Text = ex.Message; }
            catch (Exception ex) { args.Cancel = true; error.Text = ex.Message; }
            finally { deferral.Complete(); }
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private Task EditFlowStep(int index, FlowStep flow) => flow.Kind switch
    {
        FlowKind.If or FlowKind.ElseIf => ConfigureIfOrElseIf(flow.Kind, index, flow),
        FlowKind.Switch => ConfigureSwitch(index, flow),
        FlowKind.SwitchCase => ConfigureSwitchCase(index, flow),
        FlowKind.For => ConfigureFor(index, flow),
        FlowKind.While or FlowKind.WaitUntil => ConfigureLoop(flow.Kind, index, flow),
        FlowKind.Repeat => ConfigureLoop(FlowKind.Repeat, index, flow),
        FlowKind.RepeatUntil => EditOwningRepeat(index, flow),
        FlowKind.StopScript or FlowKind.ReturnValue => ConfigureStopOrReturn(flow.Kind, index, flow),
        FlowKind.Label => ConfigureLabel(index, flow),
        FlowKind.Goto => ConfigureGoto(index, flow),
        FlowKind.CallScript => ConfigureCallScript(index, flow),
        FlowKind.Hotkey => ConfigureHotkey(index, flow),
        FlowKind.FindText => ConfigureFindText(index, flow),
        FlowKind.ClickText => ConfigureClickText(index, flow),
        FlowKind.WaitTarget => ConfigureWaitTarget(index, flow),
        FlowKind.WaitText => ConfigureWaitText(index, flow),
        FlowKind.WaitColor or FlowKind.WaitChange or FlowKind.WaitStable or FlowKind.Progress =>
            ConfigureSampling(flow.Kind, index, flow),
        FlowKind.Automation when flow.Automation != null => ConfigureAutomation(flow.Automation.Op, index, flow),
        FlowKind.VisualAssert => ConfigureVisualAssert(index, flow),
        _ => Task.CompletedTask
    };

    private Task EditOwningRepeat(int untilIndex, FlowStep untilFlow)
    {
        for (int i = untilIndex - 1; i >= 0; i--)
        {
            if (steps[i].Flow is { Kind: FlowKind.Repeat } r && (r.Id == untilFlow.PairId || r.LoopId == untilFlow.LoopId))
                return ConfigureLoop(FlowKind.Repeat, i, r);
        }
        return Task.CompletedTask;
    }

    // --- Shared Condition Editor (reused by If, ElseIf, While, Repeat, WaitUntil, VisualAssert) ---
    private Func<ConditionExpr> BuildConditionEditor(
        StackPanel parent,
        IReadOnlyDictionary<string, string> scopeVars,
        ConditionExpr? initial,
        string? noteText = null)
    {
        var boxPanel = new StackPanel { Spacing = 8 };
        if (!string.IsNullOrEmpty(noteText))
            boxPanel.Children.Add(new TextBlock { Text = noteText, TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"] });

        var combine = MakeCombo("多条件组合方式", (string[])["满足全部条件 (and)", "满足任一条件 (or)"],
            initial?.Combine == "or" ? "满足任一条件 (or)" : "满足全部条件 (and)", "FlowCondCombine");
        var invertWhole = new CheckBox { Content = "整体结果取反 (not)", IsChecked = initial?.Negated ?? false };
        boxPanel.Children.Add(combine);
        boxPanel.Children.Add(invertWhole);

        var clauseHost = new StackPanel { Spacing = 8 };
        boxPanel.Children.Add(clauseHost);
        var clauseReaders = new List<(Border Host, Func<ConditionClause> Read)>();
        var varNames = scopeVars.Keys.ToList();
        var ops = VariableStep.Tests.Where(t => t != "取反").ToArray();

        void AddClauseUi(ConditionClause? seed = null)
        {
            var card = new Border
            {
                Padding = new Thickness(8),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["DividerStrokeColorDefaultBrush"]
            };
            var inner = new StackPanel { Spacing = 6 };
            var varPick = MakeCombo("已保存变量", varNames.Prepend("选择变量…"));
            var fieldPick = MakeCombo("快捷字段", VariableStep.Paths.Prepend("整变量 / 手填"));
            var opBox = MakeCombo("比较 / 判断", ops, seed?.Op ?? "为真", "FlowClauseOp");
            var defaultResultVar = scopeVars.LastOrDefault(kv => kv.Value == "result").Key;
            string defaultLeft = seed?.LeftPath ?? (!string.IsNullOrEmpty(defaultResultVar) ? defaultResultVar + ".found" : varNames.LastOrDefault() ?? "");
            var leftBox = MakeBox("左值（变量或字段路径）", defaultLeft, "FlowClauseLeft");
            var rightTypeBox = MakeCombo("右值类型", (string[])["数值", "文本", "布尔", "引用字段"], seed?.RightType ?? "数值", "FlowClauseRightType");
            var rightBox = MakeBox("右值", seed?.Right ?? "", "FlowClauseRight");
            var clauseNeg = new CheckBox { Content = "本条取反", IsChecked = seed?.Negated ?? false };
            var removeBtn = new Button { Content = "删除此条条件" };

            void RefreshVisibility()
            {
                string op = (string)opBox.SelectedItem;
                bool bin = VariableStep.BinaryOps.Contains(op);
                rightTypeBox.Visibility = bin ? Visibility.Visible : Visibility.Collapsed;
                rightBox.Visibility = bin ? Visibility.Visible : Visibility.Collapsed;
            }
            void ApplyQuickPath()
            {
                if (varPick.SelectedIndex <= 0) return;
                string v = (string)varPick.SelectedItem;
                string f = fieldPick.SelectedIndex > 0 ? (string)fieldPick.SelectedItem : "";
                leftBox.Text = string.IsNullOrEmpty(f) ? v : $"{v}.{f}";
            }
            varPick.SelectionChanged += (_, _) => ApplyQuickPath();
            fieldPick.SelectionChanged += (_, _) => ApplyQuickPath();
            opBox.SelectionChanged += (_, _) => RefreshVisibility();
            RefreshVisibility();

            inner.Children.Add(varPick);
            inner.Children.Add(fieldPick);
            inner.Children.Add(leftBox);
            inner.Children.Add(opBox);
            inner.Children.Add(rightTypeBox);
            inner.Children.Add(rightBox);
            inner.Children.Add(clauseNeg);
            inner.Children.Add(removeBtn);
            card.Child = inner;

            ConditionClause ReadClause()
            {
                string left = leftBox.Text.Trim();
                string rt = (string)rightTypeBox.SelectedItem;
                string right = rightBox.Text;
                bool lCustom = scopeVars.TryGetValue(VariableStep.Root(left), out var lt) && lt == "任意";
                bool rCustom = rt == "引用字段" && scopeVars.TryGetValue(VariableStep.Root(right.Trim()), out var rtp) && rtp == "任意";
                return new ConditionClause((string)opBox.SelectedItem, left, rt, rt == "引用字段" ? right.Trim() : right,
                    clauseNeg.IsChecked == true, lCustom, rCustom);
            }

            var entry = (card, (Func<ConditionClause>)ReadClause);
            removeBtn.Click += (_, _) =>
            {
                if (clauseReaders.Count <= 1) return;
                clauseReaders.Remove(entry);
                clauseHost.Children.Remove(card);
            };
            clauseReaders.Add(entry);
            clauseHost.Children.Add(card);
        }

        if (initial?.Clauses is { Count: > 0 } existing)
            foreach (var c in existing) AddClauseUi(c);
        else
            AddClauseUi();

        var addBtn = new Button { Content = "＋ 追加一条判断规则" };
        AutomationProperties.SetAutomationId(addBtn, "FlowAddClause");
        addBtn.Click += (_, _) => AddClauseUi();
        boxPanel.Children.Add(addBtn);
        parent.Children.Add(boxPanel);

        return () => new ConditionExpr(
            ((string)combine.SelectedItem).Contains("or", StringComparison.Ordinal) ? "or" : "and",
            clauseReaders.Select(r => r.Read()).ToArray(),
            invertWhole.IsChecked == true);
    }

    // --- Shared Region Editor (reused by FindText, ClickText, WaitText, VisualAssert) ---
    private Func<FlowRegion?> BuildRegionEditor(StackPanel parent, FlowRegion? initial, out bool isPickingFlagOut)
    {
        isPickingFlagOut = false;
        var enable = new CheckBox { Content = "限定识别区域 (screen/window sub-rect)", IsChecked = initial != null };
        AutomationProperties.SetAutomationId(enable, "FlowRegionEnable");
        var grid = new StackPanel { Spacing = 6, Visibility = initial != null ? Visibility.Visible : Visibility.Collapsed };
        var rx = MakeBox("X", (initial?.X ?? 0).ToString(CultureInfo.InvariantCulture), "FlowRegionX");
        var ry = MakeBox("Y", (initial?.Y ?? 0).ToString(CultureInfo.InvariantCulture), "FlowRegionY");
        var rw = MakeBox("宽度 Width", (initial?.Width ?? 200).ToString(CultureInfo.InvariantCulture), "FlowRegionW");
        var rh = MakeBox("高度 Height", (initial?.Height ?? 80).ToString(CultureInfo.InvariantCulture), "FlowRegionH");
        grid.Children.Add(rx); grid.Children.Add(ry); grid.Children.Add(rw); grid.Children.Add(rh);

        var errText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        if (PickRect != null)
        {
            var pickBtn = new Button { Content = "在当前作用域屏幕框选" };
            AutomationProperties.SetAutomationId(pickBtn, "FlowRegionPick");
            pickBtn.Click += async (_, _) =>
            {
                pickBtn.IsEnabled = false;
                try
                {
                    var picked = await PickRect();
                    if (picked is { } r)
                    {
                        enable.IsChecked = true;
                        grid.Visibility = Visibility.Visible;
                        rx.Text = r.X.ToString(CultureInfo.InvariantCulture);
                        ry.Text = r.Y.ToString(CultureInfo.InvariantCulture);
                        rw.Text = r.Width.ToString(CultureInfo.InvariantCulture);
                        rh.Text = r.Height.ToString(CultureInfo.InvariantCulture);
                        errText.Text = "";
                    }
                }
                catch (Exception ex) { errText.Text = ex.Message; }
                finally { pickBtn.IsEnabled = true; }
            };
            grid.Children.Add(pickBtn);
            grid.Children.Add(errText);
        }
        enable.Checked += (_, _) => grid.Visibility = Visibility.Visible;
        enable.Unchecked += (_, _) => grid.Visibility = Visibility.Collapsed;
        parent.Children.Add(enable);
        parent.Children.Add(grid);

        return () =>
        {
            if (enable.IsChecked != true) return null;
            if (!int.TryParse(rx.Text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int x) ||
                !int.TryParse(ry.Text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int y) ||
                !int.TryParse(rw.Text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int w) ||
                !int.TryParse(rh.Text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int h))
                throw new FormatException("识别区域坐标和尺寸必须是整数。");
            var r = new FlowRegion(x, y, w, h);
            r.Validate();
            return r;
        };
    }

    private string SuggestVarName(IReadOnlyDictionary<string, string> scopeVars, string prefix)
    {
        if (!scopeVars.ContainsKey(prefix)) return prefix;
        for (int n = 2; ; n++)
        {
            string candidate = prefix + n;
            if (!scopeVars.ContainsKey(candidate)) return candidate;
        }
    }

    // --- 069 Conditional Branch (If / ElseIf / Else) ---
    private async Task ConfigureIfOrElseIf(FlowKind kind, int editIndex = -1, FlowStep? prior = null)
    {
        var plan = editIndex < 0 ? ResolveInsertion() : default;
        int scopeAt;
        if (kind == FlowKind.ElseIf)
        {
            int anchor = editIndex >= 0 ? editIndex : (FindSelectedIfChain(steps)?.IfIndex ?? -1);
            if (anchor < 0)
            {
                _ = new ContentDialog { XamlRoot = XamlRoot, Title = "无法插入分支", Content = "请先在步骤列表中选中「如果 (If)」或其内部行。", CloseButtonText = "返回" }.ShowAsync();
                return;
            }
            scopeAt = anchor;
        }
        else
        {
            scopeAt = editIndex >= 0 ? editIndex : plan.At;
        }
        var scopeVars = FlowValidator.CollectVisibleVariables(steps, scopeAt, branchCondition: kind == FlowKind.ElseIf);

        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        var readCond = BuildConditionEditor(panel, scopeVars, prior?.Condition,
            "条件只读取上方已保存变量，不会触发额外采样；若前序识别发生故障将直接中断，不会进入未命中分支。");

        List<ScriptStep>? nextSteps = null;
        string? nextTrailing = null;
        int focusIdx = editIndex;
        bool openVirtual = false;

        bool ok = await RunValidatedDialogAsync(
            kind == FlowKind.ElseIf ? "否则如果 (ElseIf)" : "条件分支 (如果)",
            panel, prior == null ? "添加分支" : "应用",
            _ =>
            {
                var cond = readCond();
                cond.ToLua();
                var copy = steps.ToList();
                string candTrailing = trailing;
                var flow = (prior ?? new FlowStep { Kind = kind, Id = FlowStep.NewId() }) with { Condition = cond };
                if (prior != null)
                {
                    copy[editIndex] = flow.Row(steps[editIndex]);
                }
                else if (kind == FlowKind.If)
                {
                    var ifStep = flow.Row() with { Depth = plan.Depth };
                    var endStep = new ScriptStep(null, [], "end") { Label = "结束", Boundary = true, Depth = plan.Depth, Prefix = "\n" + new string(' ', plan.Depth * 2) };
                    focusIdx = InsertIntoList(copy, ref candTrailing, plan, (ScriptStep[])[ifStep, endStep]);
                    openVirtual = true;
                }
                else
                {
                    var ifChain = FindSelectedIfChain(copy);
                    if (ifChain == null) throw new FormatException("请先选中一个「如果 (If)」或「否则如果」代码块再追加分支。");
                    int insertPos = ifChain.Value.InsertBranchAt;
                    int d = copy[ifChain.Value.IfIndex].Depth;
                    string nl = ScriptAssembly.DetectNewline(copy, candTrailing);
                    var elseIfStep = flow.Row() with { Depth = d, Prefix = nl + new string(' ', d * 2) };
                    copy.Insert(insertPos, elseIfStep);
                    focusIdx = insertPos;
                    openVirtual = true;
                }
                FlowValidator.Reconcile(copy);
                FlowValidator.ValidateAll(copy, Scripts());
                nextSteps = copy;
                nextTrailing = candTrailing;
                return Task.CompletedTask;
            });
        if (!ok || nextSteps == null || nextTrailing == null) return;
        Commit(nextSteps, nextTrailing, focusIdx, openVirtual);
    }

    private (int IfIndex, int ElseIndex, int EndIndex, int InsertBranchAt)? FindSelectedIfChain(IReadOnlyList<ScriptStep> list)
    {
        var vr = SelectedVisual;
        int idx = vr is { StepIndex: >= 0 } ? vr.StepIndex : (vr?.InsertAt ?? 0) - 1;
        if (idx < 0 || idx >= list.Count) return null;

        // Walk outwards / backwards to enclosing or selected If
        int candidateIf = idx;
        while (candidateIf >= 0)
        {
            if (list[candidateIf].Boundary)
            {
                var head = LuaSyntax.Lex(list[candidateIf].Source).FirstOrDefault().Text;
                if (head == "if" && list[candidateIf].Flow?.Kind != FlowKind.SwitchCase)
                {
                    int close = FlowValidator.FindMatchingClose(list, candidateIf);
                    if (close >= idx || candidateIf == idx)
                    {
                        int elsePos = -1;
                        int nested = 0;
                        for (int k = candidateIf + 1; k < close; k++)
                        {
                            if (!list[k].Boundary) continue;
                            var kHead = LuaSyntax.Lex(list[k].Source).FirstOrDefault().Text;
                            if (kHead is "if" or "for" or "while" or "repeat" or "do" or "function"
                                || (kHead == "local" && list[k].Source.Contains("function", StringComparison.Ordinal))) nested++;
                            else if (kHead is "end" or "until") nested--;
                            else if (kHead == "else" && nested == 0) { elsePos = k; break; }
                        }
                        return (candidateIf, elsePos, close, elsePos >= 0 ? elsePos : close);
                    }
                }
            }
            candidateIf--;
        }
        return null;
    }

    private Task InsertElseBranch(bool isElse)
    {
        if (!isElse)
        {
            var chainPre = FindSelectedIfChain(steps);
            if (chainPre == null)
            {
                _ = new ContentDialog { XamlRoot = XamlRoot, Title = "无法插入分支", Content = "请先在步骤列表中选中「如果 (If)」或其内部行。", CloseButtonText = "返回" }.ShowAsync();
                return Task.CompletedTask;
            }
            return ConfigureIfOrElseIf(FlowKind.ElseIf);
        }
        var copy = steps.ToList();
        var chain = FindSelectedIfChain(copy);
        if (chain == null)
        {
            _ = new ContentDialog { XamlRoot = XamlRoot, Title = "无法插入分支", Content = "请先在步骤列表中选中「如果 (If)」或其内部行。", CloseButtonText = "返回" }.ShowAsync();
            return Task.CompletedTask;
        }
        if (chain.Value.ElseIndex >= 0)
        {
            _ = new ContentDialog { XamlRoot = XamlRoot, Title = "已有否则分支", Content = "该条件块已经包含「否则 (else)」分支。", CloseButtonText = "返回" }.ShowAsync();
            return Task.CompletedTask;
        }
        int d = copy[chain.Value.IfIndex].Depth;
        int at = chain.Value.EndIndex;
        string nl = ScriptAssembly.DetectNewline(copy, trailing);
        var elseRow = new FlowStep { Kind = FlowKind.Else, Id = FlowStep.NewId() }.Row() with { Depth = d, Prefix = nl + new string(' ', d * 2) };
        copy.Insert(at, elseRow);
        Commit(copy, trailing, at, selectVirtualInside: true);
        return Task.CompletedTask;
    }

    // --- 077 Switch / Case / Default ---
    private async Task ConfigureSwitch(int editIndex = -1, FlowStep? prior = null)
    {
        var plan = editIndex < 0 ? ResolveInsertion() : default;
        var scopeVars = FlowValidator.CollectVisibleVariables(steps, editIndex >= 0 ? editIndex : plan.At);

        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        var srcMode = MakeCombo("Switch 表达式来源（每次进入只求值一次）", (string[])["已保存变量或字段", "目标识别结果(found)", "OCR 文字查找(found)"],
            prior?.SwitchSourceMode switch { "target" => "目标识别结果(found)", "text" => "OCR 文字查找(found)", _ => "已保存变量或字段" });
        var varPick = MakeCombo("可见变量", scopeVars.Keys.Prepend("选择变量…"));
        var varBox = MakeBox("变量 / 字段路径", prior?.SwitchVar ?? (scopeVars.Keys.FirstOrDefault() ?? ""), "FlowSwitchVar");
        var targetCombo = new ComboBox
        {
            Header = "目标",
            ItemsSource = targets,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedItem = targets.FirstOrDefault(t => t.Id == prior?.SwitchQueryInput) ?? targets.FirstOrDefault()
        };
        var textBox = MakeBox("OCR 查找文字", prior?.SwitchQueryInput ?? "");
        var matchMode = MakeCombo("OCR 匹配模式", (string[])["exact", "contains", "fuzzy"], prior?.SwitchMatchMode ?? "exact");
        var initCaseType = MakeCombo("首个 Case 类型（可后续再增删）", (string[])["文本", "数值", "布尔"], "文本");
        var initCaseVal = MakeBox("首个 Case 匹配值", "完成", "FlowSwitchCaseInit");
        var includeDefault = new CheckBox { Content = "同时包含默认分支 (Default)", IsChecked = true };

        panel.Children.Add(srcMode);
        panel.Children.Add(varPick);
        panel.Children.Add(varBox);
        panel.Children.Add(targetCombo);
        panel.Children.Add(textBox);
        panel.Children.Add(matchMode);
        if (prior == null)
        {
            panel.Children.Add(initCaseType);
            panel.Children.Add(initCaseVal);
            panel.Children.Add(includeDefault);
        }

        void RefreshVis()
        {
            string m = (string)srcMode.SelectedItem;
            varPick.Visibility = varBox.Visibility = m.StartsWith("已保存", StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;
            targetCombo.Visibility = m.StartsWith("目标", StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;
            textBox.Visibility = matchMode.Visibility = m.StartsWith("OCR", StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;
        }
        srcMode.SelectionChanged += (_, _) => RefreshVis();
        varPick.SelectionChanged += (_, _) => { if (varPick.SelectedIndex > 0) varBox.Text = (string)varPick.SelectedItem; };
        RefreshVis();

        List<ScriptStep>? nextSteps = null;
        string? nextTrailing = null;
        int focusIdx = editIndex;
        bool openVirt = false;
        bool ok = await RunValidatedDialogAsync(prior == null ? "新建多分支 Switch" : "编辑 Switch 表达式", panel,
            prior == null ? "添加 Switch" : "应用", _ =>
            {
                string mStr = (string)srcMode.SelectedItem;
                string mode = mStr.StartsWith("目标", StringComparison.Ordinal) ? "target"
                            : mStr.StartsWith("OCR", StringComparison.Ordinal) ? "text" : "var";
                string sv = varBox.Text.Trim();
                bool allowCustom = mode == "var" && scopeVars.TryGetValue(VariableStep.Root(sv), out var st) && st == "任意";
                string qInput = mode == "target" ? ((targetCombo.SelectedItem as CatalogItem)?.Id ?? throw new FormatException("请选择目标。"))
                              : mode == "text" ? textBox.Text : "";
                string switchId = prior?.Id ?? FlowStep.NewId();
                var swStep = new FlowStep
                {
                    Kind = FlowKind.Switch,
                    Id = switchId,
                    PairId = switchId,
                    SwitchSourceMode = mode,
                    SwitchVar = sv,
                    SwitchVarAllowCustom = allowCustom,
                    SwitchQueryInput = qInput,
                    SwitchMatchMode = (string)matchMode.SelectedItem
                };
                var evalStep = swStep with { Kind = FlowKind.SwitchEval, Id = FlowStep.NewId(), PairId = switchId };

                var copy = steps.ToList();
                string candTrailing = trailing;
                if (prior != null)
                {
                    copy[editIndex] = swStep.Row(steps[editIndex]);
                    if (editIndex + 1 >= copy.Count ||
                        copy[editIndex + 1].Flow is not { Kind: FlowKind.SwitchEval } oldEval || oldEval.PairId != switchId)
                        throw new FormatException("Switch 求值步骤已被手动修改，请先在 Lua 中核对。");
                    copy[editIndex + 1] = (evalStep with { Id = oldEval.Id }).Row(copy[editIndex + 1]);
                }
                else
                {
                    int d = plan.Depth;
                    string ind = new(' ', d * 2);
                    string ind1 = ind + "  ";
                    var c1 = new FlowStep
                    {
                        Kind = FlowKind.SwitchCase,
                        Id = FlowStep.NewId(),
                        PairId = switchId,
                        CaseType = (string)initCaseType.SelectedItem,
                        CaseValue = initCaseVal.Text,
                        IsFirstBranch = true
                    };
                    var seq = new List<ScriptStep>
                    {
                        swStep.Row() with { Depth = d },
                        evalStep.Row() with { Depth = d + 1, Prefix = "\n" + ind1 },
                        c1.Row() with { Depth = d + 1, Prefix = "\n" + ind1 }
                    };
                    if (includeDefault.IsChecked == true)
                    {
                        seq.Add(new FlowStep { Kind = FlowKind.SwitchDefault, Id = FlowStep.NewId(), PairId = switchId, IsFirstBranch = false }
                            .Row() with { Depth = d + 1, Prefix = "\n" + ind1 });
                    }
                    seq.Add(new FlowStep { Kind = FlowKind.SwitchIfEnd, Id = FlowStep.NewId(), PairId = switchId }
                        .Row() with { Depth = d + 1, Prefix = "\n" + ind1 });
                    seq.Add(new ScriptStep(null, [], "end") { Label = "结束 Switch", Boundary = true, Depth = d, Prefix = "\n" + ind });

                    focusIdx = InsertIntoList(copy, ref candTrailing, plan, seq);
                    focusIdx += 2; // focus Case 1 so virtual slot right under Case 1 gets selected!
                    openVirt = true;
                }
                FlowValidator.Reconcile(copy);
                FlowValidator.ValidateAll(copy, Scripts());
                nextSteps = copy;
                nextTrailing = candTrailing;
                return Task.CompletedTask;
            });
        if (!ok || nextSteps == null || nextTrailing == null) return;
        Commit(nextSteps, nextTrailing, focusIdx, openVirt);
    }

    private (int SwitchIndex, int IfEndIndex, int DefaultIndex, int OuterEndIndex)? FindSelectedSwitch(IReadOnlyList<ScriptStep> list)
    {
        var vr = SelectedVisual;
        int idx = vr is { StepIndex: >= 0 } ? vr.StepIndex : (vr?.InsertAt ?? 0) - 1;
        if (idx < 0 || idx >= list.Count) return null;
        for (int s = idx; s >= 0; s--)
        {
            if (list[s].Flow?.Kind != FlowKind.Switch) continue;
            int outerEnd = FlowValidator.FindMatchingClose(list, s);
            if (outerEnd >= idx || s == idx)
            {
                string pid = list[s].Flow!.Id;
                int defIdx = -1, ifEndIdx = -1;
                for (int k = s + 1; k < outerEnd; k++)
                {
                    if (list[k].Flow?.PairId == pid && list[k].Flow?.Kind == FlowKind.SwitchDefault) defIdx = k;
                    if (list[k].Flow?.PairId == pid && list[k].Flow?.Kind == FlowKind.SwitchIfEnd) ifEndIdx = k;
                }
                return (s, ifEndIdx, defIdx, outerEnd);
            }
        }
        return null;
    }

    private async Task ConfigureSwitchCase(int editIndex = -1, FlowStep? prior = null)
    {
        (int SwitchIndex, int IfEndIndex, int DefaultIndex, int OuterEndIndex)? sw = FindSelectedSwitch(steps);
        if (prior == null && sw == null)
        {
            _ = new ContentDialog { XamlRoot = XamlRoot, Title = "未选中 Switch", Content = "请先在步骤列表中选中「多分支 Switch」或其内部行。", CloseButtonText = "返回" }.ShowAsync();
            return;
        }
        var panel = new StackPanel { Spacing = 8, MinWidth = 340 };
        var typeBox = MakeCombo("Case 匹配类型", (string[])["文本", "数值", "布尔"], prior?.CaseType ?? "文本", "FlowCaseType");
        var valBox = MakeBox("Case 匹配值（布尔填 true 或 false）", prior?.CaseValue ?? "", "FlowCaseValue");
        panel.Children.Add(typeBox);
        panel.Children.Add(valBox);

        List<ScriptStep>? nextSteps = null;
        int focusIdx = editIndex;
        bool openVirt = false;
        bool ok = await RunValidatedDialogAsync(prior == null ? "增加 Case 分支" : "编辑 Case 分支", panel,
            prior == null ? "添加 Case" : "应用", _ =>
            {
                var copy = steps.ToList();
                string cType = (string)typeBox.SelectedItem;
                string cVal = valBox.Text;
                if (prior != null)
                {
                    var updated = prior with { CaseType = cType, CaseValue = cVal };
                    copy[editIndex] = updated.Row(copy[editIndex]);
                }
                else
                {
                    var curSw = FindSelectedSwitch(copy)!;
                    string pid = copy[curSw.Value.SwitchIndex].Flow!.Id;
                    int d = copy[curSw.Value.SwitchIndex].Depth + 1;
                    string ind = new(' ', d * 2);
                    string nl = ScriptAssembly.DetectNewline(copy, trailing);
                    int insertPos = curSw.Value.DefaultIndex >= 0 ? curSw.Value.DefaultIndex
                                  : curSw.Value.IfEndIndex >= 0 ? curSw.Value.IfEndIndex
                                  : curSw.Value.OuterEndIndex;
                    bool hadIf = curSw.Value.IfEndIndex >= 0;
                    var caseStep = new FlowStep
                    {
                        Kind = FlowKind.SwitchCase,
                        Id = FlowStep.NewId(),
                        PairId = pid,
                        CaseType = cType,
                        CaseValue = cVal,
                        IsFirstBranch = !hadIf
                    }.Row() with { Depth = d, Prefix = nl + ind };
                    copy.Insert(insertPos, caseStep);
                    if (!hadIf)
                    {
                        copy.Insert(insertPos + 1, new FlowStep { Kind = FlowKind.SwitchIfEnd, Id = FlowStep.NewId(), PairId = pid }
                            .Row() with { Depth = d, Prefix = nl + ind });
                    }
                    focusIdx = insertPos;
                    openVirt = true;
                }
                FlowValidator.Reconcile(copy);
                FlowValidator.ValidateAll(copy, Scripts());
                nextSteps = copy;
                return Task.CompletedTask;
            });
        if (!ok || nextSteps == null) return;
        Commit(nextSteps, trailing, focusIdx, openVirt);
    }

    private Task InsertSwitchDefault()
    {
        var copy = steps.ToList();
        var sw = FindSelectedSwitch(copy);
        if (sw == null)
        {
            _ = new ContentDialog { XamlRoot = XamlRoot, Title = "未选中 Switch", Content = "请先在步骤列表中选中一个 Switch 容器。", CloseButtonText = "返回" }.ShowAsync();
            return Task.CompletedTask;
        }
        if (sw.Value.DefaultIndex >= 0)
        {
            _ = new ContentDialog { XamlRoot = XamlRoot, Title = "已有 Default 分支", Content = "该 Switch 已包含默认分支 Default。", CloseButtonText = "返回" }.ShowAsync();
            return Task.CompletedTask;
        }
        string pid = copy[sw.Value.SwitchIndex].Flow!.Id;
        int d = copy[sw.Value.SwitchIndex].Depth + 1;
        string ind = new(' ', d * 2);
        string nl = ScriptAssembly.DetectNewline(copy, trailing);
        bool hadIf = sw.Value.IfEndIndex >= 0;
        int at = hadIf ? sw.Value.IfEndIndex : sw.Value.OuterEndIndex;
        copy.Insert(at, new FlowStep { Kind = FlowKind.SwitchDefault, Id = FlowStep.NewId(), PairId = pid, IsFirstBranch = !hadIf }
            .Row() with { Depth = d, Prefix = nl + ind });
        if (!hadIf)
            copy.Insert(at + 1, new FlowStep { Kind = FlowKind.SwitchIfEnd, Id = FlowStep.NewId(), PairId = pid }
                .Row() with { Depth = d, Prefix = nl + ind });
        Commit(copy, trailing, at, selectVirtualInside: true);
        return Task.CompletedTask;
    }

    // --- 070 Fixed For Loop ---
    private async Task ConfigureFor(int editIndex = -1, FlowStep? prior = null, bool traverse = false)
    {
        traverse |= prior?.CountMode == "list";
        var plan = editIndex < 0 ? ResolveInsertion() : default;
        var scopeVars = FlowValidator.CollectVisibleVariables(steps, editIndex >= 0 ? editIndex : plan.At);

        var panel = new StackPanel { Spacing = 8, MinWidth = 340 };
        panel.Children.Add(new TextBlock
        {
            Text = traverse ? "输入列表或识别明细，如 result.matches。按顺序从 1 开始，空列表跳过，json_null 占一项。可在循环内读取 item.text 等字段。"
                : "局部定次循环仅控制当前脚本代码块（0 次不执行，负数或非整数将被拒绝），独立于工作页的“整脚本运行次数”。",
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"]
        });
        var modeBox = MakeCombo("循环次数来源", (string[])["固定非负整数", "已保存数值变量"], prior?.CountMode == "variable" ? "已保存数值变量" : "固定非负整数");
        var literalBox = MakeBox("循环次数 (0 或正整数)", prior?.CountLiteral ?? "3", "FlowForCount");
        var varPick = MakeCombo("可见次数变量", scopeVars.Keys.Prepend("选择变量…"));
        var varBox = MakeBox("变量 / 字段路径", prior?.CountVar ?? "", "FlowForVar");
        var idxBox = MakeBox("循环索引变量名（可选，留空用 _，如 i）", prior?.IndexVar ?? "", "FlowForIndex");
        var itemBox = MakeBox("元素变量名", prior?.ResultVar ?? "item", "FlowForItem");
        if (traverse)
        {
            modeBox.Visibility = Visibility.Collapsed;
            varPick.Header = "可见变量";
            idxBox.Header = "索引变量名";
            idxBox.Text = prior?.IndexVar ?? "i";
        }

        void RefreshVis()
        {
            bool useVar = traverse || ((string)modeBox.SelectedItem).Contains("变量", StringComparison.Ordinal);
            literalBox.Visibility = useVar ? Visibility.Collapsed : Visibility.Visible;
            varPick.Visibility = varBox.Visibility = useVar ? Visibility.Visible : Visibility.Collapsed;
        }
        modeBox.SelectionChanged += (_, _) => RefreshVis();
        varPick.SelectionChanged += (_, _) => { if (varPick.SelectedIndex > 0) varBox.Text = (string)varPick.SelectedItem; };
        RefreshVis();
        panel.Children.Add(modeBox); panel.Children.Add(literalBox); panel.Children.Add(varPick); panel.Children.Add(varBox); panel.Children.Add(idxBox);
        if (traverse) panel.Children.Add(itemBox);

        List<ScriptStep>? nextSteps = null;
        string? nextTrailing = null;
        int focusIdx = editIndex;
        bool openVirt = false;
        bool ok = await RunValidatedDialogAsync(traverse ? "遍历列表与识别明细" : prior == null ? "定次循环 (For)" : "编辑定次循环", panel,
            prior == null ? "添加循环" : "应用", _ =>
            {
                bool useVar = ((string)modeBox.SelectedItem).Contains("变量", StringComparison.Ordinal);
                string cVar = varBox.Text.Trim();
                bool cCustom = useVar && scopeVars.TryGetValue(VariableStep.Root(cVar), out var ct) && ct == "任意";
                string id = prior?.Id ?? FlowStep.NewId();
                var flow = new FlowStep
                {
                    Kind = FlowKind.For,
                    Id = id,
                    LoopId = prior?.LoopId ?? id,
                    CountMode = traverse ? "list" : useVar ? "variable" : "literal",
                    ResultVar = traverse ? itemBox.Text.Trim() : null,
                    CountLiteral = literalBox.Text.Trim(),
                    CountVar = cVar,
                    CountAllowCustom = cCustom,
                    IndexVar = idxBox.Text.Trim()
                };
                var copy = steps.ToList();
                string candTrailing = trailing;
                if (prior != null)
                {
                    copy[editIndex] = flow.Row(copy[editIndex]);
                }
                else
                {
                    int d = plan.Depth;
                    var endRow = new ScriptStep(null, [], "end") { Label = "结束循环", Boundary = true, Depth = d, Prefix = "\n" + new string(' ', d * 2) };
                    focusIdx = InsertIntoList(copy, ref candTrailing, plan, (ScriptStep[])[flow.Row() with { Depth = d }, endRow]);
                    openVirt = true;
                }
                FlowValidator.Reconcile(copy);
                FlowValidator.ValidateAll(copy, Scripts());
                nextSteps = copy;
                nextTrailing = candTrailing;
                return Task.CompletedTask;
            });
        if (!ok || nextSteps == null || nextTrailing == null) return;
        Commit(nextSteps, nextTrailing, focusIdx, openVirt);
    }

    // --- 071 Conditional Loops (While / Repeat / WaitUntil) ---
    private async Task ConfigureLoop(FlowKind kind, int editIndex = -1, FlowStep? prior = null)
    {
        var plan = editIndex < 0 ? ResolveInsertion() : default;
        var scopeVars = FlowValidator.CollectVisibleVariables(steps, editIndex >= 0 ? editIndex : plan.At);
        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        string help = kind switch
        {
            FlowKind.Repeat => "先执行循环体，每轮结尾检查条件，直到条件成立才退出；至少执行 1 次。超时或停止均退出，暂停期间不耗超时预算。",
            FlowKind.WaitUntil => "进入前先判断：若已满足则零轮跳过；否则每轮运行体并间隔等待，直到条件成立或超时退出（暂停期间不消耗等待预算）。",
            _ => "每次进入前判断条件为真时执行；超时或手动停止均可退出。"
        };

        ConditionExpr? initCond = prior?.Condition;
        if (kind == FlowKind.Repeat && prior != null && editIndex >= 0)
        {
            int close = FlowValidator.FindMatchingClose(steps, editIndex);
            if (close > editIndex && steps[close].Flow?.Kind == FlowKind.RepeatUntil) initCond = steps[close].Flow!.Condition;
        }
        var readCond = BuildConditionEditor(panel, scopeVars, initCond, help);

        var intervalBox = MakeBox("每轮采样/等待间隔（ms，0 表示无等待）", (prior?.IntervalMs ?? (kind == FlowKind.WaitUntil ? 200 : 0)).ToString(CultureInfo.InvariantCulture), "FlowLoopInterval");
        var timeoutBox = MakeBox("超时退出时间（ms，0 表示无限不限时）", (prior?.TimeoutMs ?? (kind == FlowKind.WaitUntil ? 5000 : 0)).ToString(CultureInfo.InvariantCulture), "FlowLoopTimeout");
        panel.Children.Add(intervalBox);
        panel.Children.Add(timeoutBox);

        TextBox? resVarBox = null, stopReasonBox = null;
        CheckBox? resAssign = null;
        ComboBox? onTimeoutBox = null;
        if (kind == FlowKind.WaitUntil)
        {
            resVarBox = MakeBox("可选结果变量名（保存 condition_met / attempts / elapsed_ms）", prior?.ResultVar ?? "", "FlowWaitResultVar");
            resAssign = new CheckBox { Content = "赋值给已有结果变量", IsChecked = prior?.ResultAssign ?? false };
            onTimeoutBox = MakeCombo("超时后的行为", (string[])["仅退出等待继续向下", "终止执行 (stop_script)"],
                prior?.OnTimeout == "stop" ? "终止执行 (stop_script)" : "仅退出等待继续向下", "FlowWaitOnTimeout");
            stopReasonBox = MakeBox("超时停止原因（stop_script）", prior?.TimeoutReason ?? "等待条件超时");
            onTimeoutBox.SelectionChanged += (_, _) =>
                stopReasonBox.Visibility = ((string)onTimeoutBox.SelectedItem).Contains("stop_script", StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;
            stopReasonBox.Visibility = prior?.OnTimeout == "stop" ? Visibility.Visible : Visibility.Collapsed;
            panel.Children.Add(resVarBox); panel.Children.Add(resAssign); panel.Children.Add(onTimeoutBox); panel.Children.Add(stopReasonBox);
        }

        List<ScriptStep>? nextSteps = null;
        string? nextTrailing = null;
        int focusIdx = editIndex;
        bool openVirt = false;
        string title = kind switch { FlowKind.Repeat => "后测循环 (Repeat .. Until)", FlowKind.WaitUntil => "等待满足再向下", _ => "条件循环 (While)" };

        bool ok = await RunValidatedDialogAsync(title, panel, prior == null ? "添加" : "应用", _ =>
        {
            if (!int.TryParse(intervalBox.Text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int iv) || iv < 0)
                throw new FormatException("间隔毫秒数须为非负整数。");
            if (!int.TryParse(timeoutBox.Text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int to) || to < 0)
                throw new FormatException("超时毫秒数须为非负整数。");
            var cond = readCond();
            cond.ToLua();

            var copy = steps.ToList();
            string candTrailing = trailing;
            string nl = ScriptAssembly.DetectNewline(copy, candTrailing);
            if (kind == FlowKind.WaitUntil)
            {
                string rVar = resVarBox!.Text.Trim();
                bool rAssign = resAssign!.IsChecked == true;
                if (rVar.Length > 0 && !LuaSyntax.Identifier(rVar)) throw new FormatException("结果变量名不是合法的 Lua 标识符。");
                string onTo = ((string)onTimeoutBox!.SelectedItem).Contains("stop_script", StringComparison.Ordinal) ? "stop" : "continue";
                string id = prior?.Id ?? FlowStep.NewId();
                var wu = new FlowStep
                {
                    Kind = FlowKind.WaitUntil, Id = id, PairId = id, LoopId = id, Condition = cond,
                    IntervalMs = iv, TimeoutMs = to, OnTimeout = onTo, TimeoutReason = stopReasonBox!.Text,
                    ResultVar = rVar, ResultAssign = rAssign
                };
                if (prior != null)
                {
                    focusIdx = ScriptAssembly.RebuildWaitUntilBlock(copy, editIndex, prior, wu, nl);
                }
                else
                {
                    var rebuilt = ScriptAssembly.BuildWaitUntilSequence(wu, plan.Depth, [], nl);
                    focusIdx = InsertIntoList(copy, ref candTrailing, plan, rebuilt);
                    focusIdx += rebuilt.TakeWhile(s => s.IsScaffold).Count();
                    openVirt = true;
                }
            }
            else
            {
                string id = prior?.Id ?? FlowStep.NewId();
                string loopId = prior?.LoopId ?? id;
                var headFlow = new FlowStep
                {
                    Kind = kind, Id = id, PairId = id, LoopId = loopId, Condition = cond, IntervalMs = iv, TimeoutMs = to
                };
                if (prior != null)
                {
                    focusIdx = ScriptAssembly.RebuildTimedLoopBlock(copy, editIndex, prior, headFlow, nl);
                }
                else
                {
                    var rebuilt = ScriptAssembly.BuildWhileOrRepeatSequence(headFlow, plan.Depth, [], nl);
                    focusIdx = InsertIntoList(copy, ref candTrailing, plan, rebuilt);
                    focusIdx += rebuilt.TakeWhile(s => s.IsScaffold).Count();
                    openVirt = true;
                }
            }

            FlowValidator.Reconcile(copy);
            FlowValidator.ValidateAll(copy, Scripts());
            nextSteps = copy;
            nextTrailing = candTrailing;
            return Task.CompletedTask;
        });

        if (!ok || nextSteps == null || nextTrailing == null) return;
        Commit(nextSteps, nextTrailing, focusIdx, openVirt);
    }

    // --- 072 Break & 073 Continue ---
    private Task InsertBreak()
    {
        var plan = ResolveInsertion();
        var step = new FlowStep { Kind = FlowKind.Break, Id = FlowStep.NewId() }.Row() with { Depth = plan.Depth };
        var copy = steps.ToList();
        string candTrailing = trailing;
        int at = InsertIntoList(copy, ref candTrailing, plan, (ScriptStep[])[step]);
        Commit(copy, candTrailing, at);
        return Task.CompletedTask;
    }

    private Task InsertContinue()
    {
        var plan = ResolveInsertion();
        var step = new FlowStep { Kind = FlowKind.Continue, Id = FlowStep.NewId(), LoopId = "pending" }.Row() with { Depth = plan.Depth };
        var copy = steps.ToList();
        string candTrailing = trailing;
        int at = InsertIntoList(copy, ref candTrailing, plan, (ScriptStep[])[step]);
        Commit(copy, candTrailing, at);
        return Task.CompletedTask;
    }

    // --- 074 StopScript & Return ---
    private async Task ConfigureStopOrReturn(FlowKind kind, int editIndex = -1, FlowStep? prior = null)
    {
        var plan = editIndex < 0 ? ResolveInsertion() : default;
        var scopeVars = FlowValidator.CollectVisibleVariables(steps, editIndex >= 0 ? editIndex : plan.At);
        var panel = new StackPanel { Spacing = 8, MinWidth = 340 };

        if (kind == FlowKind.StopScript)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "stop_script 会立即终止整棵执行树（包括父/子脚本调用及工作页多轮循环），标记终态为 cancelled 并释放当前执行持有的全部按键。",
                TextWrapping = TextWrapping.Wrap,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"]
            });
            var reasonBox = MakeBox("停止原因说明", prior?.StopReason ?? "script_requested", "FlowStopReason");
            panel.Children.Add(reasonBox);

            List<ScriptStep>? nextSteps = null;
            string? nextTrailing = null;
            int focusIdx = editIndex;
            bool ok = await RunValidatedDialogAsync("主动结束执行 (stop_script)", panel, prior == null ? "添加" : "应用", _ =>
            {
                var flow = (prior ?? new FlowStep { Kind = FlowKind.StopScript, Id = FlowStep.NewId() }) with { StopReason = reasonBox.Text.Trim() };
                var copy = steps.ToList();
                string candTrailing = trailing;
                if (prior != null) copy[editIndex] = flow.Row(copy[editIndex]);
                else focusIdx = InsertIntoList(copy, ref candTrailing, plan, (ScriptStep[])[flow.Row() with { Depth = plan.Depth }]);
                FlowValidator.ValidateAll(copy, Scripts());
                nextSteps = copy;
                nextTrailing = candTrailing;
                return Task.CompletedTask;
            });
            if (ok && nextSteps != null && nextTrailing != null) Commit(nextSteps, nextTrailing, focusIdx);
            return;
        }

        panel.Children.Add(new TextBlock
        {
            Text = "return 只正常结束当前这一次脚本或子脚本调用并将单值结果返回给父调用；若工作页设为多次运行，下一轮仍会按设定继续启动（与 stop_script 终止全部轮次不同）。",
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"]
        });
        string modeInit = prior?.ReturnMode switch { "var" => "引用变量/字段", "数值" => "数值常量", "文本" => "文本常量", "布尔" => "布尔常量", "空数组" => "空数组 []", _ => "无返回值" };
        var modeBox = MakeCombo("返回形式", (string[])["无返回值", "引用变量/字段", "数值常量", "文本常量", "布尔常量", "空数组 []"], modeInit);
        var varPick = MakeCombo("可见变量", scopeVars.Keys.Prepend("选择变量…"));
        var valBox = MakeBox("返回值 / 字段路径", prior?.ReturnValue ?? "", "FlowReturnValue");
        void RefreshVis()
        {
            string m = (string)modeBox.SelectedItem;
            varPick.Visibility = m == "引用变量/字段" ? Visibility.Visible : Visibility.Collapsed;
            valBox.Visibility = m is "无返回值" or "空数组 []" ? Visibility.Collapsed : Visibility.Visible;
        }
        modeBox.SelectionChanged += (_, _) => RefreshVis();
        varPick.SelectionChanged += (_, _) => { if (varPick.SelectedIndex > 0) valBox.Text = (string)varPick.SelectedItem; };
        RefreshVis();
        panel.Children.Add(modeBox); panel.Children.Add(varPick); panel.Children.Add(valBox);

        List<ScriptStep>? nextRet = null;
        string? nextRetTrailing = null;
        int retFocus = editIndex;
        bool okRet = await RunValidatedDialogAsync("返回调用结果 (return)", panel, prior == null ? "添加" : "应用", _ =>
        {
            string m = (string)modeBox.SelectedItem switch
            {
                "引用变量/字段" => "var",
                "数值常量" => "数值",
                "文本常量" => "文本",
                "布尔常量" => "布尔",
                "空数组 []" => "空数组",
                _ => "void"
            };
            string v = valBox.Text.Trim();
            bool rCustom = m == "var" && scopeVars.TryGetValue(VariableStep.Root(v), out var rt) && rt == "任意";
            var flow = (prior ?? new FlowStep { Kind = FlowKind.ReturnValue, Id = FlowStep.NewId() }) with
            {
                ReturnMode = m, ReturnValue = v, ReturnAllowCustom = rCustom
            };
            var copy = steps.ToList();
            string candTrailing = trailing;
            if (prior != null) copy[editIndex] = flow.Row(copy[editIndex]);
            else retFocus = InsertIntoList(copy, ref candTrailing, plan, (ScriptStep[])[flow.Row() with { Depth = plan.Depth }]);
            FlowValidator.ValidateAll(copy, Scripts());
            nextRet = copy;
            nextRetTrailing = candTrailing;
            return Task.CompletedTask;
        });
        if (okRet && nextRet != null && nextRetTrailing != null) Commit(nextRet, nextRetTrailing, retFocus);
    }

    // --- 075 Label & Goto ---
    private async Task ConfigureLabel(int editIndex = -1, FlowStep? prior = null)
    {
        var plan = editIndex < 0 ? ResolveInsertion() : default;
        var panel = new StackPanel { Spacing = 8, MinWidth = 320 };
        var nameBox = MakeBox("标签名称（合法 Lua 标识符，改名后自动更新引用它的跳转）", prior?.LabelName ?? "retry_step", "FlowLabelName");
        panel.Children.Add(nameBox);

        List<ScriptStep>? nextSteps = null;
        string? nextTrailing = null;
        int focusIdx = editIndex;
        bool ok = await RunValidatedDialogAsync(prior == null ? "定义标签 (::label::)" : "编辑标签名称", panel, prior == null ? "添加" : "应用", _ =>
        {
            string lbl = nameBox.Text.Trim();
            if (!LuaSyntax.Identifier(lbl)) throw new FormatException("标签名必须是合法的 Lua 标识符。");
            var flow = (prior ?? new FlowStep { Kind = FlowKind.Label, Id = FlowStep.NewId() }) with { LabelName = lbl };
            var copy = steps.ToList();
            string candTrailing = trailing;
            if (prior != null) copy[editIndex] = flow.Row(copy[editIndex]);
            else focusIdx = InsertIntoList(copy, ref candTrailing, plan, (ScriptStep[])[flow.Row() with { Depth = plan.Depth }]);
            FlowValidator.Reconcile(copy);
            FlowValidator.ValidateAll(copy, Scripts());
            nextSteps = copy;
            nextTrailing = candTrailing;
            return Task.CompletedTask;
        });
        if (ok && nextSteps != null && nextTrailing != null) Commit(nextSteps, nextTrailing, focusIdx);
    }

    private async Task ConfigureGoto(int editIndex = -1, FlowStep? prior = null)
    {
        var plan = editIndex < 0 ? ResolveInsertion() : default;
        int atIndex = editIndex >= 0 ? editIndex : plan.At;
        var copyPre = steps.ToList();
        if (editIndex < 0)
        {
            // Collect reachable labels assuming placement at plan.At
            copyPre.Insert(atIndex, new FlowStep { Kind = FlowKind.Label, Id = "__probe", LabelName = "__probe" }.Row() with { Depth = plan.Depth });
        }
        var reachable = FlowValidator.CollectReachableLabels(editIndex >= 0 ? steps : copyPre, atIndex)
            .Where(l => l.Id != "__probe")
            .Select(l => new CatalogItem(l.Id, $"::{l.LabelName}:: (第 {l.Index + 1} 步)"))
            .ToList();

        var panel = new StackPanel { Spacing = 8, MinWidth = 340 };
        if (reachable.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "当前作用域内暂无可跳转的目标标签（不能跨函数或跳入更内层块；请先在同级或外层定义标签）。",
                TextWrapping = TextWrapping.Wrap
            });
        }
        var targetCombo = new ComboBox
        {
            Header = "目标标签（使用稳定 ID 绑定，前插步骤或改名均不失效）",
            ItemsSource = reachable,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedItem = reachable.FirstOrDefault(r => r.Id == prior?.TargetId) ?? reachable.FirstOrDefault()
        };
        AutomationProperties.SetAutomationId(targetCombo, "FlowGotoTarget");
        panel.Children.Add(targetCombo);

        List<ScriptStep>? nextSteps = null;
        string? nextTrailing = null;
        int focusIdx = editIndex;
        bool ok = await RunValidatedDialogAsync("跳转到指定步骤 (goto)", panel, prior == null ? "添加跳转" : "应用", _ =>
        {
            if (targetCombo.SelectedItem is not CatalogItem sel || string.IsNullOrEmpty(sel.Id))
                throw new FormatException("没有可选择的合法目标标签。");
            var targetLabel = steps.FirstOrDefault(s => s.Flow?.Id == sel.Id)?.Flow;
            var flow = (prior ?? new FlowStep { Kind = FlowKind.Goto, Id = FlowStep.NewId() }) with
            {
                TargetId = sel.Id, LabelName = targetLabel?.LabelName ?? ""
            };
            var copy = steps.ToList();
            string candTrailing = trailing;
            if (prior != null) copy[editIndex] = flow.Row(copy[editIndex]);
            else focusIdx = InsertIntoList(copy, ref candTrailing, plan, (ScriptStep[])[flow.Row() with { Depth = plan.Depth }]);
            FlowValidator.Reconcile(copy);
            FlowValidator.ValidateAll(copy, Scripts());
            nextSteps = copy;
            nextTrailing = candTrailing;
            return Task.CompletedTask;
        });
        if (ok && nextSteps != null && nextTrailing != null) Commit(nextSteps, nextTrailing, focusIdx);
    }

    // --- 076 CallScript ---
    private async Task ConfigureCallScript(int editIndex = -1, FlowStep? prior = null)
    {
        var plan = editIndex < 0 ? ResolveInsertion() : default;
        int scopeAt = editIndex >= 0 ? editIndex : plan.At;
        var scopeVars = FlowValidator.CollectVisibleVariables(steps, scopeAt);
        var scriptRows = Scripts();
        string? curId = CurrentScriptId();
        var scriptChoices = scriptRows.Select(s => new CatalogItem(s.Id, s.Id == curId ? $"{s.Name}（当前脚本）" : s.Name, s.Document)).ToList();

        var panel = new StackPanel { Spacing = 8, MinWidth = 380 };
        var scriptPicker = new ComboBox
        {
            Header = "目标已保存子脚本（按 script_id 绑定）",
            ItemsSource = scriptChoices,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = scriptChoices.Count == 0 ? "暂无已保存脚本" : "请选择子脚本",
            SelectedItem = scriptChoices.FirstOrDefault(c => c.Id == prior?.ScriptId) ?? scriptChoices.FirstOrDefault()
        };
        AutomationProperties.SetAutomationId(scriptPicker, "FlowCallScriptTarget");
        panel.Children.Add(scriptPicker);

        var paramHost = new StackPanel { Spacing = 8 };
        panel.Children.Add(paramHost);
        var argReaders = new Dictionary<string, (string Type, Func<CallArgSpec> Read)>();

        void RebuildParamFields()
        {
            paramHost.Children.Clear();
            argReaders.Clear();
            if (scriptPicker.SelectedItem is not CatalogItem sel) return;
            var doc = sel.Document;
            if (!doc.TryGetProperty("parameters", out var parms) || parms.GetArrayLength() == 0)
            {
                paramHost.Children.Add(new TextBlock { Text = "该子脚本未声明输入参数。", Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"] });
                return;
            }
            foreach (var p in parms.EnumerateArray())
            {
                string pName = p.GetProperty("name").GetString() ?? "";
                string pType = p.GetProperty("type").GetString() ?? "string";
                bool req = p.TryGetProperty("required", out var rEl) && rEl.GetBoolean();
                p.TryGetProperty("default", out var defEl);
                bool hasDefault = !req && defEl.ValueKind != System.Text.Json.JsonValueKind.Null && defEl.ValueKind != System.Text.Json.JsonValueKind.Undefined;

                CallArgSpec? prev = null;
                prior?.CallArgs?.TryGetValue(pName, out prev);
                List<string> modes = hasDefault ? ["使用默认值", "填写字面值", "传入已有变量/字段"] : ["填写字面值", "传入已有变量/字段"];
                string initMode = prev?.Mode switch { "var" => "传入已有变量/字段", "default" when hasDefault => "使用默认值", "literal" => "填写字面值", _ => hasDefault ? "使用默认值" : "填写字面值" };
                string initVal = prev?.Value ?? (hasDefault ? (defEl.ValueKind == System.Text.Json.JsonValueKind.String ? defEl.GetString() ?? "" : defEl.GetRawText()) : "");

                var card = new StackPanel { Spacing = 4 };
                card.Children.Add(new TextBlock { Text = $"{pName}（{pType}）{(req ? " *必填" : hasDefault ? $" 默认: {initVal}" : " 可选")}", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                var mCombo = MakeCombo("传参方式", modes, initMode);
                var vPick = MakeCombo("可见变量", scopeVars.Keys.Prepend("选择变量…"));
                var vBox = MakeBox("参数值", initVal, "FlowCallArg_" + pName);
                void SyncVis()
                {
                    string m = (string)mCombo.SelectedItem;
                    vPick.Visibility = m == "传入已有变量/字段" ? Visibility.Visible : Visibility.Collapsed;
                    vBox.Visibility = m == "使用默认值" ? Visibility.Collapsed : Visibility.Visible;
                    vBox.PlaceholderText = m == "传入已有变量/字段" ? "变量或字段路径，如 r.matches[1].text" : $"按 {pType} 类型填写";
                }
                mCombo.SelectionChanged += (_, _) => SyncVis();
                vPick.SelectionChanged += (_, _) => { if (vPick.SelectedIndex > 0) vBox.Text = (string)vPick.SelectedItem; };
                SyncVis();
                card.Children.Add(mCombo); card.Children.Add(vPick); card.Children.Add(vBox);
                paramHost.Children.Add(card);

                argReaders[pName] = (pType, () =>
                {
                    string m = (string)mCombo.SelectedItem switch { "使用默认值" => "default", "传入已有变量/字段" => "var", _ => "literal" };
                    return new CallArgSpec(pType, m, m == "var" ? vBox.Text.Trim() : vBox.Text);
                });
            }
        }
        scriptPicker.SelectionChanged += (_, _) => RebuildParamFields();
        RebuildParamFields();

        var resVar = MakeBox("保存返回值到变量（可选，留空忽略返回值）", prior?.ResultVar ?? SuggestVarName(scopeVars, "sub_res"), "FlowCallResultVar");
        var resAssign = new CheckBox { Content = "赋值给已有变量", IsChecked = prior?.ResultAssign ?? false };
        panel.Children.Add(resVar); panel.Children.Add(resAssign);

        List<ScriptStep>? nextSteps = null;
        string? nextTrailing = null;
        int focusIdx = editIndex;
        bool ok = await RunValidatedDialogAsync(prior == null ? "调用已保存的子脚本" : "编辑子脚本调用", panel, prior == null ? "添加调用" : "应用", _ =>
        {
            if (scriptPicker.SelectedItem is not CatalogItem sel || string.IsNullOrEmpty(sel.Id))
                throw new FormatException("请选择目标子脚本。");
            var argsMap = new Dictionary<string, CallArgSpec>(StringComparer.Ordinal);
            var customMap = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var (k, (_, read)) in argReaders)
            {
                var spec = read();
                argsMap[k] = spec;
                if (spec.Mode == "var" && scopeVars.TryGetValue(VariableStep.Root(spec.Value), out var vt) && vt == "任意")
                    customMap[k] = true;
            }
            string rv = resVar.Text.Trim();
            var flow = (prior ?? new FlowStep { Kind = FlowKind.CallScript, Id = FlowStep.NewId() }) with
            {
                ScriptId = sel.Id,
                ScriptName = sel.Label,
                CallArgs = argsMap,
                CallArgCustomVars = customMap,
                ResultVar = rv,
                ResultAssign = resAssign.IsChecked == true
            };
            var copy = steps.ToList();
            string candTrailing = trailing;
            if (prior != null) copy[editIndex] = flow.Row(copy[editIndex]);
            else focusIdx = InsertIntoList(copy, ref candTrailing, plan, (ScriptStep[])[flow.Row() with { Depth = plan.Depth }]);
            FlowValidator.Reconcile(copy);
            FlowValidator.ValidateAll(copy, Scripts());
            nextSteps = copy;
            nextTrailing = candTrailing;
            return Task.CompletedTask;
        });
        if (ok && nextSteps != null && nextTrailing != null) Commit(nextSteps, nextTrailing, focusIdx);
    }

    // --- 078 Hotkey Combo ---
    private async Task ConfigureHotkey(int editIndex = -1, FlowStep? prior = null)
    {
        var plan = editIndex < 0 ? ResolveInsertion() : default;
        var panel = new StackPanel { Spacing = 8, MinWidth = 340 };
        var keys = (prior?.Keys ?? ["ctrl", "c"]).Select(k => k.ToLowerInvariant()).ToList();
        var listHost = new StackPanel { Spacing = 6 };
        var orderPreview = new TextBlock { TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"] };
        AutomationProperties.SetAutomationId(orderPreview, "FlowHotkeyOrder");
        var addKeyBtn = new Button { Content = "＋ 添加按键（最多 5 个不重复键）" };
        AutomationProperties.SetAutomationId(addKeyBtn, "FlowHotkeyAddKey");
        int generation = 0;

        void RebuildKeysUi()
        {
            int current = ++generation;
            listHost.Children.Clear();
            addKeyBtn.IsEnabled = keys.Count < 5;
            for (int k = 0; k < keys.Count; k++)
            {
                int slot = k;
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var cb = new ComboBox
                {
                    Header = $"第 {slot + 1} 键",
                    ItemsSource = StepField.Keys,
                    SelectedItem = StepField.Keys.FirstOrDefault(x => x == keys[slot]) ?? "ctrl",
                    MinWidth = 150
                };
                AutomationProperties.SetAutomationId(cb, $"FlowHotkeyKey{slot + 1}");
                cb.SelectionChanged += (_, _) =>
                {
                    if (generation != current || cb.SelectedItem is not string key) return;
                    keys[slot] = key;
                    UpdatePreview();
                };
                var del = new Button { Content = "移除", IsEnabled = keys.Count > 1, VerticalAlignment = VerticalAlignment.Bottom };
                AutomationProperties.SetAutomationId(del, $"FlowHotkeyRemove{slot + 1}");
                del.Click += (_, _) =>
                {
                    if (generation != current || keys.Count <= 1) return;
                    keys.RemoveAt(slot);
                    RebuildKeysUi();
                };
                row.Children.Add(cb); row.Children.Add(del);
                listHost.Children.Add(row);
            }
            UpdatePreview();
        }
        void UpdatePreview()
        {
            orderPreview.Text = keys.Count > 0
                ? $"按下顺序：{string.Join(" → ", keys)}    |    逆序释放：{string.Join(" → ", ((IEnumerable<string>)keys).Reverse())}"
                : "";
        }
        addKeyBtn.Click += (_, _) =>
        {
            if (keys.Count >= 5) return;
            var next = StepField.Keys.FirstOrDefault(x => !keys.Contains(x, StringComparer.OrdinalIgnoreCase)) ?? "a";
            keys.Add(next);
            RebuildKeysUi();
        };
        RebuildKeysUi();
        panel.Children.Add(listHost);
        panel.Children.Add(addKeyBtn);
        panel.Children.Add(orderPreview);

        var (policyPanel, readPolicy) = ActionPolicyEditor.BuildEditorPanel(false, false, editIndex >= 0 ? steps[editIndex].Policy : null, "继承脚本/全局策略");
        panel.Children.Add(new Expander { Header = "单步拟人策略（高级）", Content = policyPanel, HorizontalAlignment = HorizontalAlignment.Stretch });

        List<ScriptStep>? nextSteps = null;
        string? nextTrailing = null;
        int focusIdx = editIndex;
        bool ok = await RunValidatedDialogAsync("组合快捷键 (hotkey)", panel, prior == null ? "添加快捷键" : "应用", _ =>
        {
            var policy = readPolicy();
            FlowStep.ValidateHotkeyKeys(keys);
            string hkId = prior == null || prior.PlainSource ? FlowStep.NewId() : prior.Id;
            var flow = (prior ?? new FlowStep { Kind = FlowKind.Hotkey, Id = hkId }) with { Id = hkId, PlainSource = false, Keys = [.. keys] };
            var copy = steps.ToList();
            string candTrailing = trailing;
            var step = flow.Row(editIndex >= 0 ? copy[editIndex] : null, policy: policy);
            if (prior != null) copy[editIndex] = step;
            else focusIdx = InsertIntoList(copy, ref candTrailing, plan, (ScriptStep[])[step with { Depth = plan.Depth }]);
            FlowValidator.ValidateAll(copy, Scripts());
            nextSteps = copy;
            nextTrailing = candTrailing;
            return Task.CompletedTask;
        });
        if (ok && nextSteps != null && nextTrailing != null) Commit(nextSteps, nextTrailing, focusIdx);
    }

    // --- 079 FindText ---
    private async Task ConfigureFindText(int editIndex = -1, FlowStep? prior = null)
    {
        var plan = editIndex < 0 ? ResolveInsertion() : default;
        var scopeVars = FlowValidator.CollectVisibleVariables(steps, editIndex >= 0 ? editIndex : plan.At);
        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        panel.Children.Add(new TextBlock
        {
            Text = "OCR 只读定位（不导出 TXT）；命中块按从上到下、从左到右阅读顺序排列；包含/模糊匹配返回整块文字范围（不支持子串字符坐标）。越界序号返回未命中而非回落首项。",
            TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"]
        });

        var textBox = MakeBox("查找文字", prior?.TextQuery ?? "", "FlowOcrText");
        var modeBox = MakeCombo("匹配模式", (string[])["exact", "contains", "fuzzy"], prior?.MatchMode ?? "exact", "FlowOcrMode");
        var confBox = MakeBox("最低置信度 (0–1，可选留空)", prior?.MinConfidence?.ToString("G29", CultureInfo.InvariantCulture) ?? "", "FlowOcrMinConf");
        var idxBox = MakeBox("匹配序号 (>=1，阅读顺序)", (prior?.MatchIndex ?? 1).ToString(CultureInfo.InvariantCulture), "FlowOcrMatchIndex");
        var resBox = MakeBox("保存结果到变量", prior?.ResultVar ?? SuggestVarName(scopeVars, "ocr_hit"), "FlowOcrResultVar");
        var resAssign = new CheckBox { Content = "赋值给已有变量", IsChecked = prior?.ResultAssign ?? false };
        panel.Children.Add(textBox); panel.Children.Add(modeBox); panel.Children.Add(confBox); panel.Children.Add(idxBox);
        var readRegion = BuildRegionEditor(panel, prior?.Region, out _);
        panel.Children.Add(resBox); panel.Children.Add(resAssign);

        List<ScriptStep>? nextSteps = null;
        string? nextTrailing = null;
        int focusIdx = editIndex;
        bool ok = await RunValidatedDialogAsync("OCR 文字定位 (find_text_v2)", panel, prior == null ? "添加" : "应用", _ =>
        {
            double? minConf = null;
            if (!string.IsNullOrWhiteSpace(confBox.Text))
            {
                if (!double.TryParse(confBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var mc) || !double.IsFinite(mc) || mc < 0 || mc > 1)
                    throw new FormatException("最低置信度须在 0 到 1 之间。");
                minConf = mc;
            }
            if (!int.TryParse(idxBox.Text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int mIdx) || mIdx < 1)
                throw new FormatException("匹配序号必须是大于等于 1 的整数。");

            var flow = (prior ?? new FlowStep { Kind = FlowKind.FindText, Id = FlowStep.NewId() }) with
            {
                TextQuery = textBox.Text,
                MatchMode = (string)modeBox.SelectedItem,
                MinConfidence = minConf,
                MatchIndex = mIdx,
                Granularity = "block",
                Region = readRegion(),
                ResultVar = resBox.Text.Trim(),
                ResultAssign = resAssign.IsChecked == true
            };
            var copy = steps.ToList();
            string candTrailing = trailing;
            if (prior != null) copy[editIndex] = flow.Row(copy[editIndex]);
            else focusIdx = InsertIntoList(copy, ref candTrailing, plan, (ScriptStep[])[flow.Row() with { Depth = plan.Depth }]);
            FlowValidator.Reconcile(copy);
            FlowValidator.ValidateAll(copy, Scripts());
            nextSteps = copy;
            nextTrailing = candTrailing;
            return Task.CompletedTask;
        });
        if (ok && nextSteps != null && nextTrailing != null) Commit(nextSteps, nextTrailing, focusIdx);
    }

    // --- 080 ClickText ---
    private async Task ConfigureClickText(int editIndex = -1, FlowStep? prior = null)
    {
        var plan = editIndex < 0 ? ResolveInsertion() : default;
        var scopeVars = FlowValidator.CollectVisibleVariables(steps, editIndex >= 0 ? editIndex : plan.At);
        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        var textBox = MakeBox("点击文字", prior?.TextQuery ?? "", "FlowClickText");
        var modeBox = MakeCombo("匹配模式", (string[])["exact", "contains", "fuzzy"], prior?.MatchMode ?? "exact");
        var btnBox = MakeCombo("鼠标按钮", (string[])["left", "right", "middle"], prior?.Button ?? "left");
        var clicksBox = MakeCombo("点击次数", (string[])["1", "2"], (prior?.Clicks ?? 1).ToString(CultureInfo.InvariantCulture));
        var oxBox = MakeBox("中心 X 偏移", (prior?.OffsetX ?? 0).ToString(CultureInfo.InvariantCulture));
        var oyBox = MakeBox("中心 Y 偏移", (prior?.OffsetY ?? 0).ToString(CultureInfo.InvariantCulture));
        var confBox = MakeBox("最低置信度 (0–1，可选留空)", prior?.MinConfidence?.ToString("G29", CultureInfo.InvariantCulture) ?? "");
        var idxBox = MakeBox("匹配序号 (>=1)", (prior?.MatchIndex ?? 1).ToString(CultureInfo.InvariantCulture));
        var resBox = MakeBox("保存结果与派发回执到变量（可选）", prior?.ResultVar ?? SuggestVarName(scopeVars, "click_res"), "FlowClickTextVar");
        var resAssign = new CheckBox { Content = "赋值给已有变量", IsChecked = prior?.ResultAssign ?? false };
        CheckBox? missBranch = null;
        if (prior == null)
        {
            missBranch = new CheckBox { Content = "自动添加「未命中」处理分支 (if not found)", IsChecked = false };
            AutomationProperties.SetAutomationId(missBranch, "FlowClickTextMissBranch");
        }

        panel.Children.Add(textBox); panel.Children.Add(modeBox); panel.Children.Add(btnBox); panel.Children.Add(clicksBox);
        panel.Children.Add(oxBox); panel.Children.Add(oyBox); panel.Children.Add(confBox); panel.Children.Add(idxBox);
        var readRegion = BuildRegionEditor(panel, prior?.Region, out _);
        panel.Children.Add(resBox); panel.Children.Add(resAssign);
        if (missBranch != null) panel.Children.Add(missBranch);

        var (policyPanel, readPolicy) = ActionPolicyEditor.BuildEditorPanel(true, true, editIndex >= 0 ? steps[editIndex].Policy : null, "继承脚本/全局策略");
        panel.Children.Add(new Expander { Header = "单步拟人策略（高级）", Content = policyPanel, HorizontalAlignment = HorizontalAlignment.Stretch });

        List<ScriptStep>? nextSteps = null;
        string? nextTrailing = null;
        int focusIdx = editIndex;
        bool openVirt = false;
        bool ok = await RunValidatedDialogAsync("OCR 文字点击 (click_text_v2)", panel, prior == null ? "添加点击" : "应用", _ =>
        {
            double? minConf = null;
            if (!string.IsNullOrWhiteSpace(confBox.Text))
            {
                if (!double.TryParse(confBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var mc) || !double.IsFinite(mc) || mc < 0 || mc > 1)
                    throw new FormatException("最低置信度须在 0 到 1 之间。");
                minConf = mc;
            }
            if (!int.TryParse(idxBox.Text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int mIdx) || mIdx < 1)
                throw new FormatException("匹配序号必须是 >= 1 的整数。");
            if (!int.TryParse(oxBox.Text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int ox) ||
                !int.TryParse(oyBox.Text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int oy))
                throw new FormatException("偏移坐标必须是整数。");

            var policy = readPolicy();
            string rVar = resBox.Text.Trim();
            if (missBranch?.IsChecked == true && string.IsNullOrEmpty(rVar))
                throw new FormatException("启用「未命中」分支时需填写保存结果的变量名。");

            var flow = (prior ?? new FlowStep { Kind = FlowKind.ClickText, Id = FlowStep.NewId() }) with
            {
                TextQuery = textBox.Text, MatchMode = (string)modeBox.SelectedItem, Button = (string)btnBox.SelectedItem,
                Clicks = int.Parse((string)clicksBox.SelectedItem, CultureInfo.InvariantCulture), OffsetX = ox, OffsetY = oy,
                MinConfidence = minConf, MatchIndex = mIdx, Granularity = "block", Region = readRegion(),
                ResultVar = rVar, ResultAssign = resAssign.IsChecked == true
            };
            var copy = steps.ToList();
            string candTrailing = trailing;
            if (prior != null)
            {
                copy[editIndex] = flow.Row(copy[editIndex], policy: policy);
            }
            else
            {
                int d = plan.Depth;
                var toInsert = new List<ScriptStep> { flow.Row(policy: policy) with { Depth = d } };
                if (missBranch?.IsChecked == true)
                {
                    string ind = new(' ', d * 2);
                    var ifMiss = new FlowStep
                    {
                        Kind = FlowKind.If, Id = FlowStep.NewId(),
                        Condition = new ConditionExpr("and", (ConditionClause[])[new ConditionClause("为假", $"{rVar}.found")])
                    };
                    toInsert.Add(ifMiss.Row() with { Depth = d, Prefix = "\n" + ind });
                    toInsert.Add(new ScriptStep(null, [], "end") { Label = "结束", Boundary = true, Depth = d, Prefix = "\n" + ind });
                }
                focusIdx = InsertIntoList(copy, ref candTrailing, plan, toInsert);
                if (missBranch?.IsChecked == true) { focusIdx++; openVirt = true; }
            }
            FlowValidator.Reconcile(copy);
            FlowValidator.ValidateAll(copy, Scripts());
            nextSteps = copy;
            nextTrailing = candTrailing;
            return Task.CompletedTask;
        });
        if (ok && nextSteps != null && nextTrailing != null) Commit(nextSteps, nextTrailing, focusIdx, openVirt);
    }

    // --- 081 WaitTarget (appear / disappear) ---
    private async Task ConfigureWaitTarget(int editIndex = -1, FlowStep? prior = null)
    {
        var plan = editIndex < 0 ? ResolveInsertion() : default;
        var scopeVars = FlowValidator.CollectVisibleVariables(steps, editIndex >= 0 ? editIndex : plan.At);
        var panel = new StackPanel { Spacing = 8, MinWidth = 340 };
        var waitMode = MakeCombo("等待类型", (string[])["等待出现 (wait_for_target_v2)", "等待消失 (wait_until_target_disappear_v2)"],
            prior?.WaitMode == "disappear" ? "等待消失 (wait_until_target_disappear_v2)" : "等待出现 (wait_for_target_v2)", "FlowWaitTargetMode");
        var tgtCombo = new ComboBox
        {
            Header = "目标",
            ItemsSource = targets,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedItem = targets.FirstOrDefault(t => t.Id == prior?.TargetIdInput) ?? targets.FirstOrDefault()
        };
        var toBox = MakeBox("超时秒数（0 表示无限可取消）", (prior?.TimeoutSec ?? 30).ToString("G29", CultureInfo.InvariantCulture));
        var ivBox = MakeBox("采样间隔秒数（可选留空按执行频率）", prior?.IntervalSec?.ToString("G29", CultureInfo.InvariantCulture) ?? "");
        var resBox = MakeBox("保存结果到变量（推荐保留以判断超时路径）", prior?.ResultVar ?? SuggestVarName(scopeVars, "wait_t"), "FlowWaitTargetVar");
        var resAssign = new CheckBox { Content = "赋值给已有变量", IsChecked = prior?.ResultAssign ?? false };
        var onTimeout = prior == null ? MakeCombo("到期后路径", (string[])["继续向下（不强制停止）", "插入超时分支 (if not condition_met)", "超时停止脚本 (stop_script)"], "插入超时分支 (if not condition_met)") : null;
        panel.Children.Add(waitMode); panel.Children.Add(tgtCombo); panel.Children.Add(toBox); panel.Children.Add(ivBox);
        panel.Children.Add(resBox); panel.Children.Add(resAssign);
        if (onTimeout != null) panel.Children.Add(onTimeout);

        await CommitWaitStepAsync("等待目标出现/消失", panel, prior, editIndex, plan, scopeVars,
            () =>
            {
                if (tgtCombo.SelectedItem is not CatalogItem sel || string.IsNullOrEmpty(sel.Id))
                    throw new FormatException("请选择等待的目标。");
                double t = ParseNonNegDouble(toBox.Text, "超时秒数");
                double? iv = string.IsNullOrWhiteSpace(ivBox.Text) ? null : ParseNonNegDouble(ivBox.Text, "采样间隔");
                string mode = ((string)waitMode.SelectedItem).Contains("消失", StringComparison.Ordinal) ? "disappear" : "appear";
                return (prior ?? new FlowStep { Kind = FlowKind.WaitTarget, Id = FlowStep.NewId() }) with
                {
                    WaitMode = mode, TargetIdInput = sel.Id, TimeoutSec = t, IntervalSec = iv,
                    ResultVar = resBox.Text.Trim(), ResultAssign = resAssign.IsChecked == true
                };
            },
            onTimeout != null ? () => (string)onTimeout.SelectedItem : null);
    }

    // --- 082 WaitText (appear / disappear) ---
    private async Task ConfigureWaitText(int editIndex = -1, FlowStep? prior = null)
    {
        var plan = editIndex < 0 ? ResolveInsertion() : default;
        var scopeVars = FlowValidator.CollectVisibleVariables(steps, editIndex >= 0 ? editIndex : plan.At);
        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        var waitMode = MakeCombo("等待类型", (string[])["等待出现 (wait_for_text_v2)", "等待消失 (wait_until_text_disappear_v2)"],
            prior?.WaitMode == "disappear" ? "等待消失 (wait_until_text_disappear_v2)" : "等待出现 (wait_for_text_v2)", "FlowWaitTextMode");
        var textBox = MakeBox("查找文字", prior?.TextQuery ?? "", "FlowWaitTextQuery");
        var matchMode = MakeCombo("匹配模式", (string[])["exact", "contains", "fuzzy"], prior?.MatchMode ?? "exact");
        var toBox = MakeBox("超时秒数（0 表示无限可取消）", (prior?.TimeoutSec ?? 30).ToString("G29", CultureInfo.InvariantCulture));
        var ivBox = MakeBox("采样间隔秒数（可选留空按执行频率）", prior?.IntervalSec?.ToString("G29", CultureInfo.InvariantCulture) ?? "");
        var confBox = MakeBox("最低置信度 (0–1，可选留空)", prior?.MinConfidence?.ToString("G29", CultureInfo.InvariantCulture) ?? "");
        var idxBox = MakeBox("匹配序号 (>=1)", (prior?.MatchIndex ?? 1).ToString(CultureInfo.InvariantCulture));
        panel.Children.Add(waitMode); panel.Children.Add(textBox); panel.Children.Add(matchMode);
        panel.Children.Add(toBox); panel.Children.Add(ivBox); panel.Children.Add(confBox); panel.Children.Add(idxBox);
        var readRegion = BuildRegionEditor(panel, prior?.Region, out _);
        var resBox = MakeBox("保存结果到变量", prior?.ResultVar ?? SuggestVarName(scopeVars, "wait_txt"), "FlowWaitTextVar");
        var resAssign = new CheckBox { Content = "赋值给已有变量", IsChecked = prior?.ResultAssign ?? false };
        var onTimeout = prior == null ? MakeCombo("到期后路径", (string[])["继续向下（不强制停止）", "插入超时分支 (if not condition_met)", "超时停止脚本 (stop_script)"], "继续向下（不强制停止）") : null;
        panel.Children.Add(resBox); panel.Children.Add(resAssign);
        if (onTimeout != null) panel.Children.Add(onTimeout);

        await CommitWaitStepAsync("等待文字出现/消失", panel, prior, editIndex, plan, scopeVars,
            () =>
            {
                double t = ParseNonNegDouble(toBox.Text, "超时秒数");
                double? iv = string.IsNullOrWhiteSpace(ivBox.Text) ? null : ParseNonNegDouble(ivBox.Text, "采样间隔");
                double? minConf = null;
                if (!string.IsNullOrWhiteSpace(confBox.Text))
                {
                    if (!double.TryParse(confBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var mc) || !double.IsFinite(mc) || mc < 0 || mc > 1)
                        throw new FormatException("最低置信度须在 0 到 1 之间。");
                    minConf = mc;
                }
                if (!int.TryParse(idxBox.Text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int mIdx) || mIdx < 1)
                    throw new FormatException("匹配序号必须是 >= 1 的整数。");
                string mode = ((string)waitMode.SelectedItem).Contains("消失", StringComparison.Ordinal) ? "disappear" : "appear";
                return (prior ?? new FlowStep { Kind = FlowKind.WaitText, Id = FlowStep.NewId() }) with
                {
                    WaitMode = mode, TextQuery = textBox.Text, MatchMode = (string)matchMode.SelectedItem,
                    TimeoutSec = t, IntervalSec = iv, Region = readRegion(), MinConfidence = minConf,
                    MatchIndex = mIdx, Granularity = "block", ResultVar = resBox.Text.Trim(), ResultAssign = resAssign.IsChecked == true
                };
            },
            onTimeout != null ? () => (string)onTimeout.SelectedItem : null);
    }

    private static double ParseNonNegDouble(string text, string label)
    {
        if (!double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v) || v < 0)
            throw new FormatException($"{label}必须是非负数。");
        return v;
    }

    private async Task CommitWaitStepAsync(
        string title, StackPanel panel, FlowStep? prior, int editIndex, InsertPlan plan,
        IReadOnlyDictionary<string, string> scopeVars, Func<FlowStep> buildFlow, Func<string>? getTimeoutMode)
    {
        List<ScriptStep>? nextSteps = null;
        string? nextTrailing = null;
        int focusIdx = editIndex;
        bool openVirt = false;
        bool ok = await RunValidatedDialogAsync(title, panel, prior == null ? "添加步骤" : "应用", _ =>
        {
            var flow = buildFlow();
            string tMode = getTimeoutMode?.Invoke() ?? "";
            bool needsVar = tMode.Contains("分支", StringComparison.Ordinal) || tMode.Contains("stop_script", StringComparison.Ordinal);
            if (needsVar && string.IsNullOrEmpty(flow.ResultVar))
                throw new FormatException("需要到期处理路径时请保留结果变量名。");
            var copy = steps.ToList();
            string candTrailing = trailing;
            if (prior != null)
            {
                copy[editIndex] = flow.Row(copy[editIndex]);
            }
            else
            {
                int d = plan.Depth;
                var toInsert = new List<ScriptStep> { flow.Row() with { Depth = d } };
                if (tMode.Contains("分支", StringComparison.Ordinal) || tMode.Contains("stop_script", StringComparison.Ordinal))
                {
                    string ind = new(' ', d * 2);
                    string field = flow.Automation switch
                    {
                        { Op: "drag" } => "data.ready",
                        { Op: "batch", Mode: not "一次查全" } or null => "condition_met",
                        _ => "found"
                    };
                    var ifTimeout = new FlowStep
                    {
                        Kind = FlowKind.If, Id = FlowStep.NewId(),
                        Condition = new ConditionExpr("and", (ConditionClause[])[new ConditionClause("为假", $"{flow.ResultVar}.{field}")])
                    };
                    toInsert.Add(ifTimeout.Row() with { Depth = d, Prefix = "\n" + ind });
                    if (tMode.Contains("stop_script", StringComparison.Ordinal))
                        toInsert.Add(new FlowStep { Kind = FlowKind.StopScript, Id = FlowStep.NewId(), StopReason = flow.Automation == null ? "wait_timeout" : "target_missing" }.Row() with { Depth = d + 1, Prefix = "\n" + ind + "  " });
                    toInsert.Add(new ScriptStep(null, [], "end") { Label = "结束", Boundary = true, Depth = d, Prefix = "\n" + ind });
                }
                focusIdx = InsertIntoList(copy, ref candTrailing, plan, toInsert);
                if (tMode.Contains("分支", StringComparison.Ordinal)) { focusIdx++; openVirt = true; }
            }
            FlowValidator.Reconcile(copy);
            FlowValidator.ValidateAll(copy, Scripts());
            nextSteps = copy;
            nextTrailing = candTrailing;
            return Task.CompletedTask;
        });
        if (ok && nextSteps != null && nextTrailing != null) Commit(nextSteps, nextTrailing, focusIdx, openVirt);
    }

    // --- 083 VisualAssert ---
    private async Task ConfigureVisualAssert(int editIndex = -1, FlowStep? prior = null)
    {
        var plan = editIndex < 0 ? ResolveInsertion() : default;
        var scopeVars = FlowValidator.CollectVisibleVariables(steps, editIndex >= 0 ? editIndex : plan.At);
        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        string initSrc = prior?.AssertMode switch { "target" => "显式新采样：目标识别", "text" => "显式新采样：OCR 文字", _ => "对已保存结果断言（零额外采样）" };
        var srcMode = MakeCombo("断言数据来源", (string[])["对已保存结果断言（零额外采样）", "显式新采样：目标识别", "显式新采样：OCR 文字"], initSrc, "FlowAssertSource");
        var condHost = new StackPanel { Spacing = 6 };
        var readCond = BuildConditionEditor(condHost, scopeVars, prior?.Condition, "断言成立时继续执行；不成立则立即记录脚本与行号中止后续输入。");

        var freshHost = new StackPanel { Spacing = 6 };
        var expectBox = MakeCombo("期望结果", (string[])["found (期望存在)", "missing (期望缺失)", "min_confidence (期望存在且达标)"],
            prior?.AssertExpect switch { "missing" => "missing (期望缺失)", "min_confidence" => "min_confidence (期望存在且达标)", _ => "found (期望存在)" });
        var tgtCombo = new ComboBox
        {
            Header = "目标", ItemsSource = targets, HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedItem = targets.FirstOrDefault(t => t.Id == prior?.TargetIdInput) ?? targets.FirstOrDefault()
        };
        var txtBox = MakeBox("查找文字", prior?.TextQuery ?? "");
        var txtMode = MakeCombo("匹配模式", (string[])["exact", "contains", "fuzzy"], prior?.MatchMode ?? "exact");
        var confBox = MakeBox("最低置信度 (0–1)", (prior?.MinConfidence ?? 0.85).ToString("G29", CultureInfo.InvariantCulture));
        freshHost.Children.Add(expectBox); freshHost.Children.Add(tgtCombo);
        freshHost.Children.Add(txtBox); freshHost.Children.Add(txtMode); freshHost.Children.Add(confBox);
        var readRegion = BuildRegionEditor(freshHost, prior?.Region, out _);

        var msgBox = MakeBox("断言失败提示消息", prior?.Message ?? "视觉断言未通过", "FlowAssertMessage");

        void SyncVis()
        {
            string m = (string)srcMode.SelectedItem;
            bool saved = m.Contains("已保存", StringComparison.Ordinal);
            bool target = m.Contains("目标", StringComparison.Ordinal);
            condHost.Visibility = saved ? Visibility.Visible : Visibility.Collapsed;
            freshHost.Visibility = saved ? Visibility.Collapsed : Visibility.Visible;
            tgtCombo.Visibility = target ? Visibility.Visible : Visibility.Collapsed;
            txtBox.Visibility = txtMode.Visibility = target ? Visibility.Collapsed : Visibility.Visible;
            confBox.Visibility = ((string)expectBox.SelectedItem).Contains("min_confidence", StringComparison.Ordinal)
                ? Visibility.Visible : Visibility.Collapsed;
        }
        srcMode.SelectionChanged += (_, _) => SyncVis();
        expectBox.SelectionChanged += (_, _) => SyncVis();
        SyncVis();

        panel.Children.Add(srcMode); panel.Children.Add(condHost); panel.Children.Add(freshHost); panel.Children.Add(msgBox);

        List<ScriptStep>? nextSteps = null;
        string? nextTrailing = null;
        int focusIdx = editIndex;
        bool ok = await RunValidatedDialogAsync("视觉断言 (assert)", panel, prior == null ? "添加断言" : "应用", _ =>
        {
            string mStr = (string)srcMode.SelectedItem;
            string aMode = mStr.Contains("目标", StringComparison.Ordinal) ? "target"
                         : mStr.Contains("OCR", StringComparison.Ordinal) ? "text" : "saved";
            string expect = ((string)expectBox.SelectedItem) switch
            {
                var s when s.Contains("missing", StringComparison.Ordinal) => "missing",
                var s when s.Contains("min_confidence", StringComparison.Ordinal) => "min_confidence",
                _ => "found"
            };
            double? mc = null;
            if (aMode != "saved" && expect == "min_confidence")
                mc = double.TryParse(confBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val) && double.IsFinite(val) && val is >= 0 and <= 1
                    ? val : throw new FormatException("最低置信度须在 0 到 1 之间。");

            var flow = (prior ?? new FlowStep { Kind = FlowKind.VisualAssert, Id = FlowStep.NewId() }) with
            {
                AssertMode = aMode,
                AssertExpect = expect,
                Condition = aMode == "saved" ? readCond() : null,
                TargetIdInput = aMode == "target" ? ((tgtCombo.SelectedItem as CatalogItem)?.Id ?? throw new FormatException("请选择目标。")) : null,
                TextQuery = aMode == "text" ? txtBox.Text : null,
                MatchMode = aMode == "text" ? (string)txtMode.SelectedItem : null,
                Region = aMode == "text" ? readRegion() : null,
                MinConfidence = mc,
                Message = msgBox.Text
            };
            var copy = steps.ToList();
            string candTrailing = trailing;
            if (prior != null) copy[editIndex] = flow.Row(copy[editIndex]);
            else focusIdx = InsertIntoList(copy, ref candTrailing, plan, (ScriptStep[])[flow.Row() with { Depth = plan.Depth }]);
            FlowValidator.Reconcile(copy);
            FlowValidator.ValidateAll(copy, Scripts());
            nextSteps = copy;
            nextTrailing = candTrailing;
            return Task.CompletedTask;
        });
        if (ok && nextSteps != null && nextTrailing != null) Commit(nextSteps, nextTrailing, focusIdx);
    }
}
