using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace ScreenTrigger.User;

public sealed partial class AssemblyView
{
    internal Func<Task<string?>>? GetDataRoot { get; set; }

    private async Task ConfigureDataTool(string group, int index)
    {
        var old = index < 0 ? null : steps[index].Variable;
        var plan = index < 0 ? ResolveInsertion() : default;
        var vars = FlowValidator.CollectVisibleVariables(steps, index < 0 ? plan.At : index);
        bool json = group == "JSON 解析", store = group == "共享与持久变量", calendar = !store && !json;
        var panel = new StackPanel { MinWidth = 335, Spacing = 8 };
        T Add<T>(T control) where T : UIElement { panel.Children.Add(control); return control; }
        static void Show(UIElement c, bool visible) => c.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        var op = Add(MakeCombo("操作", DataOptions.Groups[group], old?.Operation, "DataOperation"));
        var scope = Add(MakeCombo(calendar ? "时区" : "变量范围",
            calendar ? (string[])["本地","UTC"] : ["局部","执行","会话共享","持久化"], old?.Data?.Scope, "DataScope"));
        Show(scope, !json);
        var note = Add(new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        AutomationProperties.SetAutomationId(note, "DataScopeNote");
        var key = Add(MakeBox("变量键名", old?.Data?.Counter ?? "", "DataKey"));
        var kind = Add(MakeCombo("写入值类型", (string[])["引用字段","文本","数值","布尔","空值"], old?.Data?.InputType, "DataInputType"));
        var input = MakeBox("值", old?.Input ?? "", "DataInput");
        var pick = Add(MakeCombo("选择变量", vars.Keys.Prepend("选择或直接填写变量路径…"), autoId: "DataInputPick"));
        pick.SelectionChanged += (_, _) => { if (pick.SelectedIndex > 0) input.Text = (string)pick.SelectedItem; };
        Add(input);
        var path = Add(MakeBox("路径数组，例如 [\"订单\",1,\"金额\"]", old?.Field ?? "[]", "DataField"));
        var revisionLabel = Add(new TextBlock { Text = "从同一范围和键的回执填入修订（最近的在前）" });
        var revisionButtons = new StackPanel { Spacing = 4 };
        var revisionPick = Add(new ScrollViewer { Content = revisionButtons, MaxHeight = 116 });
        AutomationProperties.SetAutomationId(revisionPick, "DataRevisionPick");
        var right = Add(MakeBox(calendar ? "结束（含）" : "预期修订（首次填 0，或填读取结果名.revision）",
            old?.Right ?? (calendar ? "" : "0"), "DataRight"));
        var assign = Add(new CheckBox { Content = "赋给已有变量", IsChecked = old?.Assign ?? false, IsEnabled = old == null });
        AutomationProperties.SetAutomationId(assign, "DataAssign");
        var name = Add(MakeBox("结果变量名", old?.Name ?? SuggestVarName(vars, "value"), "DataName"));
        var display = Add(MakeBox("显示名（可选）", old?.Display ?? "", "DataDisplay"));
        string? root = store && GetDataRoot != null ? await GetDataRoot() : null;

        void Refresh()
        {
            string action = (string)op.SelectedItem;
            bool interval = action == "区间判断", write = action is "写入变量" or "原子累加";
            bool local = store && scope.SelectedIndex == 0;
            Show(key, store);
            Show(kind, write);
            Show(input, interval || json || write && (string)kind.SelectedItem != "空值");
            input.Header = interval ? "起始（含）" : json ? "JSON 文本变量" : action == "原子累加" ? "整数增量（缺项从 0 开始）" : "初值或新值";
            Show(pick, json || write && kind.SelectedIndex == 0);
            Show(path, json);
            bool compare = store && !local && action is ("写入变量" or "删除变量");
            Show(right, interval || compare);
            bool hasRevisions = compare && revisionButtons.Children.Count > 0;
            Show(revisionLabel, hasRevisions);
            Show(revisionPick, hasRevisions);
            note.Text = calendar ? "比较当前时刻。HH:mm:ss 允许跨午夜，yyyy-MM-dd 按先后顺序。Unix 时间戳与时区无关。" :
                json ? "[] 提取根值。下标从 1 开始。缺项与 null 均返回 json_null，可用“JSON 路径存在”区分。解析失败终止，保留原值。" :
                local ? "局部只在当前 Lua 作用域可见。写入、删除时结果名与键名相同，更新或删除请勾选赋给已有变量。原子累加请选择执行或共享范围。" :
                (scope.SelectedIndex == 3 ? $"持久化到当前数据根 {root}，删除影响重启后的所有脚本。请勿保存凭据。\n" :
                scope.SelectedIndex == 2 ? "本引擎会话的所有脚本共享，换代引擎后清空。\n" : "本次执行和子调用共享，执行结束后清空。\n") +
                (compare ? "修订冲突时停止，保留原值。请重新读取再决定，删除后重建也要用最新修订。" :
                 action == "原子累加" ? "缺项从 0 开始，增量可正可负，必须是安全整数，无需先读。" :
                 "结果中 present 表示键是否存在，value 是值的副本，type 是类型，revision 是当前修订。") +
                (scope.SelectedIndex == 3 ? " 结果未知时先核对 request_id 和修订。" : "");
            AutomationProperties.SetName(note, note.Text);
        }
        void RefreshRevisions()
        {
            if (!store) return;
            revisionButtons.Children.Clear();
            if (scope.SelectedIndex > 0)
            {
                foreach (string path in DataOptions.RevisionChoices(steps, index < 0 ? plan.At : index,
                             vars, (string)scope.SelectedItem, key.Text))
                {
                    var button = new Button { Content = path, HorizontalAlignment = HorizontalAlignment.Stretch };
                    AutomationProperties.SetAutomationId(button, "DataRevision_" + path);
                    AutomationProperties.SetName(button, path);
                    button.Click += (_, _) => right.Text = path;
                    revisionButtons.Children.Add(button);
                }
            }
            Refresh();
        }
        scope.SelectionChanged += (_, _) => RefreshRevisions();
        key.TextChanged += (_, _) => RefreshRevisions();
        RefreshRevisions();
        foreach (var combo in new[] { op, kind }) combo.SelectionChanged += (_, _) => Refresh();
        Refresh();
        List<ScriptStep>? updated = null;
        string nextTrailing = trailing;
        int selected = index;
        bool ok = await RunValidatedDialogAsync(group, panel, old == null ? "添加步骤" : "应用", _ =>
        {
            string action = (string)op.SelectedItem, id = name.Text.Trim();
            string type = json ? "引用字段" : action is "写入变量" or "原子累加" ? (string)kind.SelectedItem : "文本";
            string rev = right.Visibility == Visibility.Visible ? right.Text.Trim() : "";
            string revType = !store || rev == "" ? "文本" : rev.All(char.IsAsciiDigit) ? "数值" : "引用字段";
            var spec = new VariableStep(id, string.IsNullOrWhiteSpace(display.Text) ? id : display.Text, action,
                input.Visibility == Visibility.Visible ? input.Text : "", json ? path.Text : "", rev, revType, assign.IsChecked == true)
            {
                Data = new(type, Counter: store ? key.Text : "") { Scope = json ? null : (string)scope.SelectedItem }
            };
            var copy = steps.ToList();
            nextTrailing = trailing;
            if (old == null)
                selected = InsertIntoList(copy, ref nextTrailing, plan, (ScriptStep[])[spec.Row() with { Depth = plan.Depth }]);
            else
            {
                copy[index] = spec.Row(steps[index]);
                if (!old.Assign && id != old.Name) VariableStep.Rename(copy, old.Name, id);
            }
            FlowValidator.Reconcile(copy);
            FlowValidator.ValidateAll(copy, Scripts());
            updated = copy;
            return Task.CompletedTask;
        });
        if (ok && updated != null) Commit(updated, nextTrailing, selected);
        else if (index >= 0) RestoreStepFocus();
    }
}
