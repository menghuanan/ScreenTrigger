using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace ScreenTrigger.User;

public sealed partial class AssemblyView
{
    private void ActionSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SelectionChanged(sender, e);
        if (ActionDetails == null || ActionHint == null) return;
        var row = SelectedVisual is { StepIndex: >= 0 } v && v.StepIndex < steps.Count ? steps[v.StepIndex] : null;
        var action = row?.Flow?.Automation;
        var policy = action?.Policy ?? row?.Policy;
        var details = row switch
        {
            { Flow.Automation.Op: "sequence" } => ("编排按键", "可插入、排序、调整间隔并检查配对。"),
            { Flow.Automation.Op: "pointer" or "savePoint", Flow.ResultVar: { } name } =>
                ("前置间隔", $"{name}.data.point.x / y 和 {name}.data.mode"),
            { Flow.Automation: { Op: "move", PixelsPerSecond: double speed } move } =>
                ("路径与间隔", $"{speed} 像素/秒 · {AutomationOptions.TravelMilliseconds(move.X, move.Y, speed)} ms · {DescribePath(policy)}"),
            { Flow.Automation.Op: "move" or "drag" or "restorePoint" } =>
                ("路径与间隔", $"{action!.Ms} ms · {DescribePath(policy)} · {DescribeDelay(policy)}"),
            { Flow.Automation: { Op: "mouse" or "key", Mode: "按下" or "释放" } edge } =>
                ("动作属性", PairHint(SelectedVisual!.StepIndex, edge)),
            { Flow.Automation.Op: "key" or "click" or "targetClick" } =>
                ("动作属性", DescribeDelay(policy)),
            { Action.First: "click_at" or "press_key" } when !row.Source.Contains("--", StringComparison.Ordinal) =>
                ("设置按住", "应用后将此步骤转换为可设置按住时长的动作。"),
            { Action.First: "click_anchor" } => ("录制点击", "保留录制锚点，按住时长以毫秒计。"),
            { Action.First: "move_to" or "drag" or "drag_anchor" } =>
                ("路径与间隔", $"{DescribePath(policy)} · {DescribeDelay(policy)}"),
            { CanDelay: true } => ("前置间隔", "只在执行到此步骤时等待一次。"),
            _ => ("", "")
        };
        ActionDetails.Visibility = details.Item1.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ActionDetails.Content = details.Item1;
        ActionHint.Text = details.Item2;
    }

    private string PairHint(int index, AutomationOptions edge)
    {
        string name = edge.Op == "key" ? edge.Input : "前台鼠标 " + edge.Button;
        bool down = edge.Mode == "按下";
        int direction = down ? 1 : -1;
        for (int i = index + direction; i >= 0 && i < steps.Count && !steps[i].Boundary; i += direction)
        {
            var other = steps[i].Flow?.Automation;
            if (other == null || other.Op != edge.Op ||
                (edge.Op == "key" ? other.Input != edge.Input : other.Button != edge.Button)) continue;
            if (other.Mode == (down ? "释放" : "按下"))
                return $"{name} · 第 {LineMap[i].StartLine} 行{other.Mode}";
            if (other.Mode == "释放") break;
        }
        return name + (down ? " · 同一分支内还需释放" : " · 未找到配对的按下");
    }

    private static string DescribePath(ActionPolicySpec? p) => p?.CurveMode switch
    {
        PolicyMode.Disabled => "线性路径",
        PolicyMode.Custom => "自定义贝塞尔曲线",
        _ => "继承脚本路径"
    };

    private static string DescribeDelay(ActionPolicySpec? p) => p?.DelayMode switch
    {
        PolicyMode.Disabled => "无前置间隔",
        PolicyMode.Custom => $"前置间隔 {p.DelayMin}–{p.DelayMax} ms",
        _ => "继承脚本间隔"
    };

    private async void EditActionDetails(object sender, RoutedEventArgs e)
    {
        if (SelectedVisual is not { StepIndex: >= 0 } v || v.StepIndex >= steps.Count) return;
        int index = v.StepIndex;
        var row = steps[index];
        if (row.Flow?.Automation?.Op == "sequence")
            await Run(() => EditKeySequence(index));
        else if (row.CanDelay)
            await Run(ConfigureDelay);
        else if (row.Action?.First is "click_at" or "press_key" && !row.Source.Contains("--", StringComparison.Ordinal))
        {
            var values = row.Values;
            var options = row.Action.First == "press_key"
                ? new AutomationOptions("key", [], values[0], Mode: "按住", Policy: row.Policy)
                : new AutomationOptions("click", [], X: int.Parse(values[0], CultureInfo.InvariantCulture),
                    Y: int.Parse(values[1], CultureInfo.InvariantCulture), Button: values.ElementAtOrDefault(2) ?? "left",
                    Clicks: values.Length > 3 ? int.Parse(values[3], CultureInfo.InvariantCulture) : 1, Policy: row.Policy);
            var flow = new FlowStep { Id = FlowStep.NewId(), Kind = FlowKind.Automation, Automation = options };
            await Run(() => ConfigureAutomation(options.Op, index, flow));
        }
        else Edit(sender, e);
    }

    private async void AddKeySequence(object sender, RoutedEventArgs e) => await Run(() => EditKeySequence(-1));

    // Edit a private copy. The saved representation remains cumulative milliseconds in AutomationOptions.Input.
    private sealed record KeyEventRow(int Gap, string Key, string Mode);

    private async Task EditKeySequence(int index)
    {
        var prior = index < 0 ? null : steps[index];
        var plan = index < 0 ? ResolveInsertion() : default;
        var options = prior?.Flow?.Automation ?? new AutomationOptions("sequence", [], "0 a\n100 tab\n200 enter");
        var rows = new List<KeyEventRow>();
        int last = 0;
        foreach (string line in options.Input.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            int at = int.Parse(fields[0], CultureInfo.InvariantCulture);
            rows.Add(new(at - last, fields[1].ToLowerInvariant(), fields.ElementAtOrDefault(2) ?? "轻按"));
            last = at;
        }

        var panel = new StackPanel { Spacing = 8, MinWidth = 364 };
        panel.Children.Add(new TextBlock { Text = "间隔从上一个事件算起。修改后点“更新”，点“插入”会在选中行之后添加事件。排序时保留各行间隔。",
            TextWrapping = TextWrapping.Wrap });
        var list = new ListView { Height = 146, SelectionMode = ListViewSelectionMode.Single };
        AutomationProperties.SetName(list, "按键事件与累计时间");
        AutomationProperties.SetAutomationId(list, "KeySequenceEvents");
        panel.Children.Add(list);
        var fieldsPanel = new Grid { ColumnSpacing = 8 };
        for (int i = 0; i < 3; i++) fieldsPanel.ColumnDefinitions.Add(new());
        var gap = MakeBox("间隔 (ms)", "0", "KeySequenceGap");
        var key = MakeCombo("按键", StepField.Keys, "a", "KeySequenceKey");
        var mode = MakeCombo("动作", (string[])["轻按", "按下", "释放"], "轻按", "KeySequenceMode");
        Grid.SetColumn(key, 1);
        Grid.SetColumn(mode, 2);
        fieldsPanel.Children.Add(gap);
        fieldsPanel.Children.Add(key);
        fieldsPanel.Children.Add(mode);
        panel.Children.Add(fieldsPanel);
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        panel.Children.Add(bar);
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(feedback, "KeySequenceFeedback");
        panel.Children.Add(feedback);
        var delay = ActionPolicyEditor.BuildEditorPanel(false, false, prior?.Before ?? new(PolicyMode.Disabled), "继承脚本间隔");
        panel.Children.Add(new Expander { Header = "序列开始前等待一次", Content = delay.Panel });

        string Encode()
        {
            int at = 0;
            return string.Join("\n", rows.Select(r =>
            {
                at += r.Gap;
                if (at > 1800000) throw new FormatException("累计时间不能超过 1800000 ms。");
                return $"{at} {r.Key}" + (r.Mode == "轻按" ? "" : " " + r.Mode);
            }));
        }

        void Refresh(int selected)
        {
            int total = 0;
            list.ItemsSource = rows.Select((r, n) => $"{n+1}.   {total += r.Gap} ms   (+{r.Gap})     {r.Key} · {r.Mode}").ToList();
            list.SelectedIndex = selected;
            if (selected >= 0) list.ScrollIntoView(list.Items[selected]);
            try
            {
                (options with { Input = Encode() }).Render(new());
                feedback.Text = $"共 {rows.Count} 个事件，累计 {total} ms，按下与释放已配对。";
            }
            catch (FormatException ex) { feedback.Text = ex.Message; }
        }

        KeyEventRow ReadEvent()
        {
            if (!int.TryParse(gap.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int ms) || ms > 1800000)
                throw new FormatException("间隔须为 0–1800000 之间的整数毫秒。");
            if (key.SelectedItem is not string keyName || mode.SelectedItem is not string kind)
                throw new FormatException("请选择按键和动作。");
            return new(ms, keyName, kind);
        }

        void AddCommand(string title, Action<int> command)
        {
            var b = new Button { Content = title };
            AutomationProperties.SetAutomationId(b, "KeySequence" + title);
            b.Click += (_, _) =>
            {
                try { command(list.SelectedIndex); }
                catch (FormatException error) { feedback.Text = error.Message; }
            };
            bar.Children.Add(b);
        }
        void Replace(int i)
        {
            if (i < 0) throw new FormatException("请选择要更新的事件。");
            rows[i] = ReadEvent();
            Refresh(i);
        }
        void MoveEvent(int i, int to)
        {
            if (i < 0 || to < 0 || to >= rows.Count) return;
            rows[i] = ReadEvent();
            (rows[i], rows[to]) = (rows[to], rows[i]);
            Refresh(to);
        }
        AddCommand("更新", Replace);
        AddCommand("插入", i =>
        {
            if (rows.Count >= 512) throw new FormatException("每个序列最多 512 个事件。");
            rows.Insert(i+1, ReadEvent());
            Refresh(i+1);
        });
        AddCommand("上移", i => MoveEvent(i, i-1));
        AddCommand("下移", i => MoveEvent(i, i+1));
        AddCommand("移除", i =>
        {
            if (i < 0) return;
            rows.RemoveAt(i);
            Refresh(Math.Min(i, rows.Count-1));
        });
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedIndex < 0 || list.SelectedIndex >= rows.Count) return;
            var item = rows[list.SelectedIndex];
            gap.Text = item.Gap.ToString(CultureInfo.InvariantCulture);
            key.SelectedItem = item.Key;
            mode.SelectedItem = item.Mode;
        };
        Refresh(0);

        ScriptStep? result = null;
        if (!await RunValidatedDialogAsync("编排按键", panel, prior == null ? "添加步骤" : "应用", _ =>
        {
            if (list.SelectedIndex >= 0) Replace(list.SelectedIndex);
            var flow = prior?.Flow ?? new FlowStep { Kind = FlowKind.Automation, Id = FlowStep.NewId() };
            var updated = flow with { Automation = options with { Input = Encode() } };
            var p = delay.Read();
            result = updated.Row(prior) with { Before = p.DelayMode == PolicyMode.Disabled ? null : p };
            return Task.CompletedTask;
        })) { RestoreStepFocus(); return; }
        var copy = steps.ToList();
        string tail = trailing;
        if (prior == null) index = InsertIntoList(copy, ref tail, plan, (ScriptStep[])[result! with { Depth = plan.Depth }]);
        else copy[index] = result!;
        Commit(copy, tail, index);
    }
}
