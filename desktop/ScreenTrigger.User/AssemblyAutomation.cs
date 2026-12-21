using System.Collections.ObjectModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace ScreenTrigger.User;

public sealed partial class AssemblyView
{
    private async Task ConfigureAutomation(string op, int index = -1, FlowStep? prior = null)
    {
        var plan = index < 0 ? ResolveInsertion() : default;
        var vars = FlowValidator.CollectVisibleVariables(steps, index >= 0 ? index : plan.At);
        var old = prior?.Automation;
        var panel = new StackPanel { Spacing = 8, MinWidth = 350 };
        void Note(string text) => panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        TextBox Number(string header, int initial, string id, bool show)
        {
            var box = MakeBox(header, initial.ToString(CultureInfo.InvariantCulture), "Automation" + id);
            if (show) panel.Children.Add(box);
            return box;
        }
        static int Read(TextBox box) => int.TryParse(box.Text.Trim(), NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out int n) ? n : throw new FormatException($"{box.Header} 须填写整数。");
        var modes = AutomationOptions.Modes(op);
        var mode = MakeCombo(AutomationOptions.UsesImage(op) ? "截图来源" : "操作方式", modes,
            string.IsNullOrEmpty(old?.Mode) ? null : old.Mode, "AutomationMode");
        if (modes.Length > 0) panel.Children.Add(mode);
        var choices = targets.Where(t => !string.IsNullOrEmpty(t.Id)).ToList();
        var ordered = new ObservableCollection<CatalogItem>();
        var picks = new List<ComboBox>();
        bool many = op is "batch" or "priority", pair = op is "relative" or "drag";
        if (many)
        {
            Note("逐项添加目标，拖动调整顺序。结果按序展开在 results 中，matches 包含位置和条件证据。");
            var available = new ComboBox { Header = "目标库", ItemsSource = choices, SelectedIndex = 0 };
            AutomationProperties.SetAutomationId(available, "AutomationAvailable");
            var list = new ListView { ItemsSource = ordered, CanReorderItems = true, CanDragItems = true,
                AllowDrop = true, MaxHeight = 180, MinHeight = 48, SelectionMode = ListViewSelectionMode.Single };
            AutomationProperties.SetName(list, "目标求值顺序");
            AutomationProperties.SetAutomationId(list, "AutomationOrder");
            foreach (var id in old?.Targets ?? [])
                ordered.Add(choices.FirstOrDefault(t => t.Id == id) ?? new CatalogItem(id, "已失效 · " + id));
            var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            void AddButton(string name, Action action)
            {
                var b = new Button { Content = name };
                AutomationProperties.SetAutomationId(b, "AutomationOrder" + name);
                b.Click += (_, _) => action();
                controls.Children.Add(b);
            }
            AddButton("添加", () => { if (available.SelectedItem is CatalogItem t && !ordered.Contains(t)) ordered.Add(t); });
            AddButton("上移", () => { int k = list.SelectedIndex; if (k > 0) { ordered.Move(k,k-1); list.SelectedIndex = k-1; } });
            AddButton("下移", () => { int k = list.SelectedIndex; if (k >= 0 && k+1 < ordered.Count) { ordered.Move(k,k+1); list.SelectedIndex = k+1; } });
            AddButton("移除", () => { if (list.SelectedIndex >= 0) ordered.RemoveAt(list.SelectedIndex); });
            panel.Children.Add(available);
            panel.Children.Add(controls);
            panel.Children.Add(list);
            if (op == "priority") Note("首个命中后停止，data.selected_id 和 data.selected_index 保存目标与序号，data.skipped 为跳过项。");
            else Note("等待任一在首个命中处停止，本轮未检查项见 data.skipped。等待全部只看同一帧。合计超过 100 项请分目标分页查询。");
        }
        else if (pair || op is "positions" or "targetClick")
        {
            for (int k = 0; k < (pair ? 2 : 1); k++)
            {
                var picker = new ComboBox { Header = op == "relative" ? (k == 0 ? "基准目标" : "待找目标")
                    : op == "drag" ? (k == 0 ? "起点目标" : "终点目标") : "目标",
                    ItemsSource = choices, HorizontalAlignment = HorizontalAlignment.Stretch,
                    SelectedItem = old == null ? choices.ElementAtOrDefault(k) : choices.FirstOrDefault(t => t.Id == old.Targets.ElementAtOrDefault(k)) };
                AutomationProperties.SetAutomationId(picker, "AutomationTarget" + k);
                picks.Add(picker);
                panel.Children.Add(picker);
            }
        }
        if (op == "positions") Note("每页最多 100 项。count 是本页数量，data.complete 为真时可比较 data.total。未知原因见 data.reason。下一批使用 next_page，30 秒有效。实验 ORB 尚未通过质量验收。");
        if (op == "positions") Note("需全部位置时请选分页模式。按 data.offset + 页内序号定位。分支先检查完整性，未知总数不参与阈值判断。");
        if (op == "move") Note("终点为当前指针 X、Y 分别加偏移（物理像素）。后台使用虚拟指针。");
        if (op == "restorePoint") Note("先保存命名位置。前后台模式须一致，恢复前重新校验当前活动范围。");
        if (op is "pointer" or "savePoint") Note("保存 data.point.x、data.point.y 和 data.mode，不移动指针。");
        if (op is "key" or "mouse") Note("独立按下与释放须在同一分支配对，保存时检查。独立鼠标边沿仅支持前台。");
        if (op == "png") Note("在开始工作选择“新建 PNG（同名拒绝）”和保存位置。本次执行仅可新建一个文件。");
        if (op == "capture") Note("截图存在结果的 data.image，可交给 OCR 或作为子脚本参数。用完请释放。");
        Func<FlowRegion?>? region = op == "capture" ? BuildRegionEditor(panel, prior?.Region, out _) : null;
        var input = MakeCombo(op == "key" ? "按键" : op == "restorePoint" ? "已保存的位置变量" : op == "page" ? "上一批结果变量" : "截图结果变量",
            op == "key" ? StepField.Keys : vars.Keys, old?.Input, "AutomationInput");
        if (op == "key" || AutomationOptions.NeedsVariable(op)) panel.Children.Add(input);
        var parameter = MakeBox("子脚本的 object 参数名", old?.ImageParameter == true ? old.Input : "image", "AutomationImageParameter");
        if (AutomationOptions.UsesImage(op))
        {
            panel.Children.Add(parameter);
            Note("截图结果包含 data.image。也可直接使用已提取的引用，或由父脚本将 data.image 传入 object 参数。同一次执行共享释放状态。");
            void ShowImageSource()
            {
                parameter.Visibility = mode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
                input.Visibility = mode.SelectedIndex == 2 ? Visibility.Collapsed : Visibility.Visible;
                input.Header = mode.SelectedIndex == 1 ? "截图引用变量" : "截图结果变量";
                var eligible = vars.Where(v => v.Value == "任意" || v.Value == (mode.SelectedIndex == 1 ? "image" : "result"))
                    .Select(v => v.Key).ToArray();
                input.ItemsSource = eligible;
                input.SelectedItem = eligible.FirstOrDefault(v => v == old?.Input) ?? eligible.FirstOrDefault();
            }
            mode.SelectionChanged += (_, _) => ShowImageSource();
            ShowImageSource();
        }
        var sequence = MakeBox("每行填毫秒时间、键名、可选的按下或释放", old?.Input ?? "0 a\n100 tab\n200 enter", "AutomationKeys");
        if (op == "sequence")
        {
            sequence.AcceptsReturn = true;
            sequence.MinHeight = 120;
            panel.Children.Add(sequence);
            Note("可直接插入或移动行，按从起点累计的时间升序执行。每个独立按下都要有释放。");
        }
        var button = MakeCombo("鼠标按钮", (string[])["left","right","middle"], old?.Button, "AutomationButton");
        if (op is "mouse" or "click" or "targetClick") panel.Children.Add(button);
        var clicks = Number("点击次数（1 或 2）", old?.Clicks ?? 1, "Clicks", op is "click" or "targetClick");
        var i = Number("基准或起点匹配序号（从 1 开始）", old?.I ?? 1, "I", pair);
        var j = Number("终点匹配序号", old?.J ?? 1, "J", op == "drag");
        bool xy = pair || op is "move" or "click" or "targetClick";
        var x = Number(op == "click" ? "屏幕 X" : "X 偏移", old?.X ?? 0, "X", xy);
        var y = Number(op == "click" ? "屏幕 Y" : "Y 偏移", old?.Y ?? 0, "Y", xy);
        var u = Number(op == "drag" ? "终点 X 偏移" : "子区宽度", old?.U ?? (op == "relative" ? 100 : 0), "U", pair);
        var v = Number(op == "drag" ? "终点 Y 偏移" : "子区高度", old?.V ?? (op == "relative" ? 100 : 0), "V", pair);
        var ms = Number(op == "batch" ? "等待上限（ms，0 为无限）" : op is "move" or "drag" or "restorePoint" ? "移动时长（0–5000 ms）" : "按住时长（ms，0 为轻按）",
            old?.Ms ?? (op == "batch" ? 30000 : op is "move" or "drag" ? 300 : 0), "Ms",
            op is "restorePoint" or "batch" or "move" or "drag" or "click" or "targetClick" or "key");
        var travel = MakeCombo("移动方式", (string[])["指定时长","指定速度"],
            old?.PixelsPerSecond != null ? "指定速度" : "指定时长", "AutomationTravel");
        var speed = MakeBox("平均速度（像素/秒）", (old?.PixelsPerSecond ?? 250).ToString(CultureInfo.InvariantCulture), "AutomationSpeed");
        double Speed() => double.TryParse(speed.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double n)
            ? n : throw new FormatException("请输入每秒像素数。");
        if (op == "move")
        {
            panel.Children.Add(travel);
            panel.Children.Add(speed);
            var hint = new TextBlock { TextWrapping = TextWrapping.Wrap };
            panel.Children.Add(hint);
            void Preview()
            {
                bool bySpeed = travel.SelectedIndex == 1;
                ms.Visibility = bySpeed ? Visibility.Collapsed : Visibility.Visible;
                speed.Visibility = hint.Visibility = bySpeed ? Visibility.Visible : Visibility.Collapsed;
                if (!bySpeed) return;
                try
                {
                    int duration = AutomationOptions.TravelMilliseconds(Read(x), Read(y), Speed());
                    hint.Text = duration == 0 ? "零位移，跳过移动。" :
                        $"预计 {duration} ms，上限 5000 ms。按直线位移计算平均速度，曲线各点速度可变。";
                }
                catch (FormatException e) { hint.Text = e.Message; }
            }
            travel.SelectionChanged += (_, _) => Preview();
            foreach (var box in new[] { x, y, speed }) box.TextChanged += (_, _) => Preview();
            Preview();
        }
        if (op is "batch" or "key")
        {
            void ShowTime() => ms.Visibility = (op == "batch" ? mode.SelectedIndex > 0 : mode.SelectedIndex == 3)
                ? Visibility.Visible : Visibility.Collapsed;
            mode.SelectionChanged += (_, _) => ShowTime();
            ShowTime();
        }
        var result = MakeBox("结果变量", prior?.ResultVar ?? SuggestVarName(vars, "result"), "AutomationResult");
        var assign = new CheckBox { Content = "赋给已有变量", IsChecked = prior?.ResultAssign == true };
        if (AutomationOptions.HasResult(op)) { panel.Children.Add(result); panel.Children.Add(assign); }
        var path = MakeCombo("未满足时", (string[])["继续向下","插入缺失分支","停止脚本 (stop_script)"], null, "AutomationPath");
        bool branch = prior == null && op is "priority" or "drag" or "relative" or "targetClick" or "batch";
        if (branch) panel.Children.Add(path);
        Func<ActionPolicySpec>? policy = null;
        if (AutomationOptions.IsInput(op) && op != "sequence")
        {
            var editor = ActionPolicyEditor.BuildEditorPanel(op is "restorePoint" or "drag" or "move" or "click" or "targetClick",
                op is "click" or "targetClick", old?.Policy, "继承脚本策略");
            policy = editor.Read;
            panel.Children.Add(new Expander { Header = "单步前置延时与路径策略", Content = editor.Panel });
        }
        await CommitWaitStepAsync(AutomationOptions.Titles[op], panel, prior, index, plan, vars, () =>
        {
            var ids = many ? ordered.Select(t => t.Id!).ToArray() : picks.Select(p => (p.SelectedItem as CatalogItem)?.Id ?? "").ToArray();
            if (ids.Any(id => !choices.Any(t => t.Id == id))) throw new FormatException("请重新选择有效目标。");
            string value = op == "sequence" ? sequence.Text.ReplaceLineEndings("\n") :
                AutomationOptions.UsesImage(op) && mode.SelectedIndex == 2 ? parameter.Text.Trim() :
                op == "key" || AutomationOptions.NeedsVariable(op) ? input.SelectedItem as string ?? "" : "";
            if (op == "restorePoint" && value.Length == 0) throw new FormatException("请先保存鼠标位置。");
            bool bySpeed = op == "move" && travel.SelectedIndex == 1;
            var options = new AutomationOptions(op, ids, value, Read(x), Read(y), Read(u), Read(v), Read(i), Read(j), bySpeed ? 0 : Read(ms),
                mode.SelectedItem as string ?? "", button.SelectedItem as string ?? "left", Read(clicks), policy?.Invoke())
                { PixelsPerSecond = bySpeed ? Speed() : null };
            return (prior ?? new FlowStep { Kind = FlowKind.Automation, Id = FlowStep.NewId() }) with
            {
                Automation = options, Region = region?.Invoke(), ResultAssign = assign.IsChecked == true,
                ResultVar = AutomationOptions.HasResult(op) ? result.Text.Trim() : null
            };
        }, branch ? () => (string)path.SelectedItem : null);
    }
    private async Task ConfigureDelay()
    {
        if (SelectedVisual is not { StepIndex: >= 0 } selected || selected.StepIndex >= steps.Count)
            throw new FormatException("请先选择一个可执行步骤。");
        int index = selected.StepIndex;
        var row = steps[index];
        if (!row.CanDelay)
            throw new FormatException("输入动作请在自身的策略中设置前置延时。流程分隔符和手写源码不自动插入延时。");
        var (panel, read) = ActionPolicyEditor.BuildEditorPanel(false, false,
            row.Before ?? new(PolicyMode.Disabled), "继承脚本前置间隔");
        panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
            Text = "执行到此步骤时先等待一次。上下限相同即固定时长。原有等待语句保留，禁用只移除附加间隔。" });
        var copy = steps.ToList();
        if (await RunValidatedDialogAsync("前置间隔 · " + row.Title, panel, "应用", _ =>
        {
            var p = read();
            copy[index] = row with { Before = p.DelayMode == PolicyMode.Disabled ? null : p };
            return Task.CompletedTask;
        })) Commit(copy, trailing, index);
    }
}
