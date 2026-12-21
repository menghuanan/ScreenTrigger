using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace ScreenTrigger.User;

public sealed partial class AssemblyView
{
    internal Func<string, string, int, string, Task<JsonElement>>? PreviewRegex { get; set; }

    private async Task ConfigureData(string group, int index = -1)
    {
        if (group is "JSON 解析" or "日期与时间" or "共享与持久变量")
        {
            await ConfigureDataTool(group, index);
            return;
        }
        var old = index < 0 ? null : steps[index].Variable;
        var options = old?.Data;
        var plan = index < 0 ? ResolveInsertion() : default;
        var scope = FlowValidator.CollectVisibleVariables(steps, index < 0 ? plan.At : index);
        string suggested = "value";
        for (int i = 2; scope.ContainsKey(suggested); i++) suggested = $"value{i}";
        bool math = group == "数学与坐标运算", count = group == "运行与失败计数",
            list = group == "列表与数组", regex = group == "OCR 正则提取";
        var panel = new StackPanel { MinWidth = 330, Spacing = 8 };
        T Add<T>(T element) where T : UIElement { panel.Children.Add(element); return element; }
        static void Show(UIElement element, bool show) =>
            element.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ComboBox Pick(TextBox box, string id)
        {
            var pick = MakeCombo("可见变量", scope.Keys.Prepend("选择变量或直接填写路径…"), autoId: id);
            pick.SelectionChanged += (_, _) => {
                if (pick.SelectedIndex > 0) box.Text = (string)pick.SelectedItem;
            };
            return Add(pick);
        }

        var op = Add(MakeCombo("操作", DataOptions.Groups[group], old?.Operation, "DataOperation"));
        var help = Add(new TextBlock { TextWrapping = TextWrapping.Wrap });
        var range = Add(MakeCombo("计数范围", (string[])["本次调用", "整次执行"], options?.Global == true ? "整次执行" : "本次调用", "DataScope"));
        var counter = Add(MakeBox("共享计数名称", options?.Counter ?? "", "DataCounter"));
        var children = Add(new CheckBox { Content = "允许子调用更新此计数", IsChecked = options?.Children ?? false });
        AutomationProperties.SetAutomationId(children, "DataChildren");

        string[] kinds = math ? ["数值", "引用字段"] : ["引用字段", "文本"];
        var inputType = Add(MakeCombo(math ? "左操作数" : "文本来源", kinds,
            options != null && kinds.Contains(options.InputType) ? options.InputType : null, "DataInputType"));
        var input = MakeBox("值", old?.Input ?? (count ? "0" : ""), "DataInput");
        var inputPick = Pick(input, "DataInputPick");
        Add(input);
        var leftUnit = Add(MakeCombo("左值单位", DataOptions.Units, options?.LeftUnit, "DataLeftUnit"));
        string[] rightKinds = list ? ["数值", "引用字段", "文本", "布尔", "空值"] : ["数值", "引用字段"];
        var rightType = Add(MakeCombo("右操作数", rightKinds,
            math || list ? old?.RightType : null, "DataRightType"));
        var right = MakeBox("右值", old?.Right ?? "", "DataRight");
        var rightPick = Pick(right, "DataRightPick");
        Add(right);
        var rightUnit = Add(MakeCombo("右值单位", DataOptions.Units, options?.RightUnit, "DataRightUnit"));
        var rounding = Add(MakeCombo("取整方式", DataOptions.Roundings, options?.Rounding, "DataRounding"));
        var field = MakeBox("参数", old?.Field ?? (regex ? "0" : ""), "DataField");
        var conditionPick = Pick(field, "DataConditionPick");
        Add(field);
        bool dialogClosed = false;
        if (regex)
        {
            var sample = Add(MakeBox("预览样本（不保存）", "订单 AB-123，金额 45.60", "DataSample"));
            var preview = Add(new Button { Content = "预览提取" });
            AutomationProperties.SetAutomationId(preview, "DataPreview");
            var result = Add(new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            AutomationProperties.SetAutomationId(result, "DataPreviewResult");
            (int Source, string Text, string Pattern, string Group, string Mode) Snapshot() =>
                (inputType.SelectedIndex, inputType.SelectedIndex == 0 ? sample.Text : input.Text,
                 right.Text, field.Text, op.SelectedIndex == 0 ? "first" : "all");
            var displayed = Snapshot();
            void Display(string text)
            {
                result.Text = text;
                AutomationProperties.SetName(result, text);
            }
            void PreviewInputChanged()
            {
                Show(sample, inputType.SelectedIndex == 0);
                // TextChanged can arrive after a click that already read the new text.
                // Only invalidate a preview when its effective inputs actually changed.
                if (Snapshot() != displayed) Display("");
            }
            foreach (var box in new[] { input, field, right, sample })
                box.TextChanged += (_, _) => PreviewInputChanged();
            op.SelectionChanged += (_, _) => PreviewInputChanged();
            inputType.SelectionChanged += (_, _) => PreviewInputChanged();
            PreviewInputChanged();
            preview.Click += async (_, _) => {
                var request = displayed = Snapshot();
                preview.IsEnabled = false;
                Display("正在预览…");
                string message;
                try
                {
                    if (!int.TryParse(request.Group, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out int number))
                        throw new FormatException("捕获组必须是非负整数。");
                    var extract = PreviewRegex ?? throw new InvalidOperationException("引擎尚未就绪。");
                    var value = await extract(request.Text, request.Pattern, number, request.Mode);
                    static string Describe(JsonElement item) => item.ValueKind == JsonValueKind.Null
                        ? "未捕获（json_null）" : item.GetString() is { Length: > 0 } s ? s : "空串";
                    message = value.ValueKind != JsonValueKind.Array ? Describe(value) :
                        value.GetArrayLength() == 0 ? "无匹配（空列表）" :
                        string.Join("\n", value.EnumerateArray().Select((v, i) => $"{i + 1} · {Describe(v)}"));
                }
                catch (Exception e) { message = e.Message; }
                if (dialogClosed) return;
                if (request == Snapshot()) Display(message);
                preview.IsEnabled = true;
            };
        }
        var assign = Add(new CheckBox { Content = "赋给已有变量", IsChecked = old?.Assign ?? false,
            IsEnabled = old == null });
        AutomationProperties.SetAutomationId(assign, "DataAssign");
        var name = MakeBox("结果变量名（Lua 标识符）", old?.Name ?? suggested, "DataName");
        var target = Pick(name, "DataTarget");
        Add(name);
        var display = Add(MakeBox("显示名（可选）", old?.Display ?? "", "DataDisplay"));

        void Refresh()
        {
            string action = (string)op.SelectedItem;
            bool global = count && range.SelectedIndex == 1;
            bool localUpdate = count && !global && action != "初始化";
            if (old == null && count && (localUpdate || !assign.IsEnabled)) assign.IsChecked = localUpdate;
            assign.IsEnabled = old == null && !localUpdate;
            Show(target, assign.IsChecked == true);
            Show(range, count);
            Show(counter, global);
            Show(children, global);
            Show(inputType, !list && !count);
            Show(input, action is not ("新建列表" or "读取计数"));
            Show(inputPick, input.Visibility == Visibility.Visible && !count && (list || (string)inputType.SelectedItem == "引用字段"));
            Show(leftUnit, math);
            Show(rightUnit, math);
            Show(rounding, math);
            Show(rightType, math || action is "追加" or "删除" or "索引");
            rightType.Header = list ? action == "追加" ? "元素类型" : "下标来源（数值或引用字段）" : "右操作数";
            Show(rightPick, rightType.Visibility == Visibility.Visible && (string)rightType.SelectedItem == "引用字段");
            Show(right, math || regex || action is "字面替换" or "分割" or "截取" or "索引" or "删除"
                || action == "追加" && (string)rightType.SelectedItem != "空值");
            Show(field, regex || action is "条件累加" or "字面替换" or "截取");
            Show(conditionPick, action == "条件累加");
            input.Header = group switch {
                "列表与数组" => "列表路径，如 result.matches", "数学与坐标运算" => "左值",
                "运行与失败计数" => action is "初始化" or "重置" ? "设为（非负整数）" : "增减量（非负整数）",
                _ => inputPick.Visibility == Visibility.Visible ? "文本路径，如 result.matches[1].text" : "文本" };
            right.Header = action switch {
                "字面替换" => "查找文字", "分割" => "分隔符", "截取" => "起点（从 1 开始）",
                "追加" => "追加的值", "删除" or "索引" => "下标（从 1 开始）",
                _ when regex => "Python 正则表达式", _ => "右值" };
            field.Header = action switch {
                "字面替换" => "替换为（可留空）", "截取" => "字符数", "条件累加" => "布尔变量或字段（为真时增加）",
                _ => "捕获组编号（0 为整个匹配）" };
            string unit = leftUnit.SelectedIndex > 0 ? (string)leftUnit.SelectedItem : (string)rightUnit.SelectedItem;
            help.Text = group switch {
                "数学与坐标运算" => "每步只算一对操作数，先运算再取整，连续步骤按顺序执行。screen_physical 为屏幕像素，window_client_physical 为客户区像素，image_pixel 为图像像素。偏移选数值。结果为" +
                    (unit == "数值" ? "数值。" : unit + " 整数。"),
                "文本处理" => "按字面查找，保留空项。按 Unicode 码点截取，超过结尾截短，起点越界返回空串。去除首尾 ASCII 空白。",
                "OCR 正则提取" => "运行时检查语法和组号。首个未命中为 json_null，全部未命中为空列表，零长度命中为空串。最多 256 项，限时 2 秒。",
                "运行与失败计数" => global ? "同名计数跨工作页轮次共享。初始化仅首次生效，重置会覆盖。子调用默认只读。"
                    : "先初始化，在循环内选择原变量增减。新调用重新计数，失败条件可使用“为假”的结果。",
                _ => "Lua 下标从 1 开始，空值保留位置。追加或删除返回新列表，赋给原变量即可更新。遍历请添加“遍历列表与识别明细”。"
            };
        }
        op.SelectionChanged += (_, _) => {
            if (count) input.Text = (string)op.SelectedItem is "初始化" or "重置" ? "0" : "1";
            Refresh();
        };
        foreach (var picker in new[] { inputType, rightType, range, leftUnit, rightUnit })
            picker.SelectionChanged += (_, _) => Refresh();
        assign.Checked += (_, _) => Show(target, true);
        assign.Unchecked += (_, _) => Show(target, false);
        Refresh();

        List<ScriptStep>? updated = null;
        string nextTrailing = trailing;
        int selected = index;
        bool ok = await RunValidatedDialogAsync(group, panel, old == null ? "添加步骤" : "应用", _ => {
            string action = (string)op.SelectedItem;
            string kind = count ? "数值" : list ? action == "新建列表" ? "空数组" : "引用字段" : (string)inputType.SelectedItem;
            string other = rightType.Visibility == Visibility.Visible ? (string)rightType.SelectedItem : "文本";
            if (action is "删除" or "索引" && other is not ("数值" or "引用字段"))
                throw new FormatException("下标只能使用数值或引用字段。");
            string id = name.Text.Trim();
            var spec = new VariableStep(id, string.IsNullOrWhiteSpace(display.Text) ? id : display.Text,
                action, input.Visibility == Visibility.Visible ? input.Text : "",
                field.Visibility == Visibility.Visible ? field.Text : "",
                right.Visibility == Visibility.Visible ? right.Text : "", other, assign.IsChecked == true)
            {
                Data = new(kind, (string)rounding.SelectedItem, (string)leftUnit.SelectedItem,
                    (string)rightUnit.SelectedItem, count && range.SelectedIndex == 1,
                    children.IsChecked == true, counter.Text)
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
        dialogClosed = true;
        if (ok && updated != null) Commit(updated, nextTrailing, selected);
        else if (index >= 0) RestoreStepFocus();
    }
}
