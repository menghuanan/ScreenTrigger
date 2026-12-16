using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace ScreenTrigger.User;

public sealed partial class AssemblyView
{
    private async Task ConfigureVariable(string category, int index = -1)
    {
        var prior = index < 0 ? null : steps[index].Variable;
        var insertPlan = index < 0 ? ResolveInsertion() : default;
        int scopeIndex = index >= 0 ? index : insertPlan.At;
        var scopeTypes = FlowValidator.CollectVisibleVariables(steps, scopeIndex);
        string suggested = "result";
        for (int n = 2; scopeTypes.ContainsKey(suggested); ++n) suggested = $"result{n}";
        var panel = new StackPanel { Spacing = 8, MinWidth = 320 };
        ComboBox Choice(string title, IEnumerable<string> options, string? value = null)
        {
            var picker = new ComboBox { Header = title, ItemsSource = options.ToArray(),
                HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
            if (value != null) picker.SelectedItem = value;
            panel.Children.Add(picker);
            return picker;
        }
        TextBox Entry(string title, string initial, string id)
        {
            var input = new TextBox { Header = title, Text = initial };
            AutomationProperties.SetAutomationId(input, id);
            panel.Children.Add(input);
            return input;
        }

        var operation = Choice("操作", category switch {
            "保存识别结果" => VariableStep.Queries.Keys.AsEnumerable(),
            "比较与逻辑" => VariableStep.Tests, _ => VariableStep.Values }, prior?.Operation);
        var display = Entry("变量显示名", prior?.Display ?? "", "VariableDisplay");
        var name = Entry("Lua 标识符", prior?.Name ?? suggested, "VariableName");
        var assign = new CheckBox { Content = "给已有变量赋值", IsChecked = prior?.Assign ?? false, IsEnabled = prior == null };
        panel.Children.Add(assign);
        var names = scopeTypes.Keys.ToList();
        var reference = Choice("可见变量", names.Prepend("选择变量…"));
        var path = Choice("字段", VariableStep.Paths.Prepend("完整结果"), prior?.Field is { Length: >0 } key
            && VariableStep.Paths.Contains(key) ? key : null);
        var input = Entry("值", prior?.Input ?? "", "VariableInput");
        var target = new ComboBox { Header = "选择目标", ItemsSource = targets,
            HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "也可直接填写目标 ID" };
        panel.Children.Add(target);
        var field = Entry("保存结果到变量 · 字段路径（留空保存完整结果）", prior?.Field ?? "", "VariableField");
        var rightType = Choice("右值类型", (string[])["数值", "文本", "布尔", "引用字段"], prior?.RightType);
        var right = Entry("右值", prior?.Right ?? "", "VariableRight");
        var help = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(help);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        panel.Children.Add(error);

        VariableStep Spec() => new(name.Text.Trim(), string.IsNullOrWhiteSpace(display.Text) ? name.Text.Trim() : display.Text,
            (string)operation.SelectedItem, input.Text, field.Text.Trim(), right.Text, (string)rightType.SelectedItem,
            assign.IsChecked == true);
        void Refresh()
        {
            var step = Spec();
            string op = step.Operation;
            bool wait = op.StartsWith("等待", StringComparison.Ordinal);
            bool multi = op is "等待任一" or "等待全部";
            bool pick = wait || op is "目标识别" or "点击目标" or "移动到目标";
            reference.Visibility = step.Reference || step.Assign ? Visibility.Visible : Visibility.Collapsed;
            path.Visibility = step.Query || step.Reference ? Visibility.Visible : Visibility.Collapsed;
            input.Visibility = op is "截图" or "读取 OCR" or "空数组" ? Visibility.Collapsed : Visibility.Visible;
            target.Visibility = pick ? Visibility.Visible : Visibility.Collapsed;
            field.Visibility = step.Query ? Visibility.Visible : Visibility.Collapsed;
            rightType.Visibility = step.Binary ? Visibility.Visible : Visibility.Collapsed;
            right.Visibility = step.Binary || wait ? Visibility.Visible : Visibility.Collapsed;
            right.Header = wait ? "超时（秒，留空 30，0 无限）" : "右值";
            input.Header = op switch {
                "像素取色" => "物理坐标 X,Y", "颜色识别" => "色值 R,G,B", "文字定位" => "精确查找文字",
                "布尔" => "值（true 或 false）", _ when multi => "目标 ID（英文逗号分隔）",
                _ when pick => "目标 ID", _ when step.Reference => "变量或字段路径，如 result.matches[1].text",
                _ => "值" };
            help.Text = step.Query
                ? "found 表示命中，count 为返回数。等待看 condition_met，输入看 dispatch.dispatched。读文字不会导出 TXT。"
                : "只引用当前可见作用域上方已赋值的变量。缺值为 json_null，可用“是缺值”判断。比较不会自动转换类型。";
            if (op == "截图") help.Text = "截图只在本次执行有效。使用后可在 Lua 中调用 release_image(变量.data.image)。";
            if (step.Assign) help.Text += "\n可见变量中选择赋值目标。";
        }
        operation.SelectionChanged += (_, _) => Refresh();
        assign.Checked += (_, _) => Refresh();
        assign.Unchecked += (_, _) => Refresh();
        target.SelectionChanged += (_, _) => {
            if (target.SelectedItem is CatalogItem item && item.Id != null)
                input.Text = Spec().Operation is "等待任一" or "等待全部" && input.Text.Length > 0
                    ? input.Text + "," + item.Id : item.Id;
        };
        void SelectPath()
        {
            var spec = Spec();
            string suffix = path.SelectedIndex > 0 ? (string)path.SelectedItem : "";
            if (spec.Query) field.Text = suffix;
            if (spec.Reference && reference.SelectedIndex > 0 && !spec.Assign)
                input.Text = (string)reference.SelectedItem + (suffix == "" ? "" : "." + suffix);
        }
        path.SelectionChanged += (_, _) => SelectPath();
        reference.SelectionChanged += (_, _) => {
            if (assign.IsChecked == true && reference.SelectedIndex > 0) name.Text = (string)reference.SelectedItem;
            else SelectPath();
        };
        Refresh();
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = category,
            Content = new ScrollViewer { Content = panel, MaxHeight = 490 },
            PrimaryButtonText = prior == null ? "添加步骤" : "应用", CloseButtonText = "取消" };
        List<ScriptStep>? updated = null;
        string? nextTrailing = null;
        int insertedAt = -1;
        dialog.PrimaryButtonClick += (_, args) => {
            try
            {
                var spec = Spec();
                var copy = steps.ToList();
                string candTrailing = trailing;
                if (prior == null)
                {
                    var newRow = spec.Row() with { Depth = insertPlan.Depth };
                    insertedAt = InsertIntoList(copy, ref candTrailing, insertPlan, (ScriptStep[])[newRow]);
                    FlowValidator.Reconcile(copy);
                }
                else
                {
                    copy[index] = spec.Row(steps[index]);
                    if (!prior.Assign && spec.Name != prior.Name)
                        VariableStep.Rename(copy, prior.Name, spec.Name);
                    FlowValidator.Reconcile(copy);
                }
                FlowValidator.ValidateAll(copy, Scripts());
                updated = copy;
                nextTrailing = candTrailing;
            }
            catch (FormatException ex) { args.Cancel = true; error.Text = ex.Message; }
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || updated == null || nextTrailing == null) return;
        Commit(updated, nextTrailing, prior == null ? insertedAt : index);
    }
}
