using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace ScreenTrigger.User;

public sealed partial class AssemblyView
{
    private async Task ConfigureSampling(FlowKind kind, int editIndex = -1, FlowStep? prior = null)
    {
        var plan = editIndex < 0 ? ResolveInsertion() : default;
        var vars = FlowValidator.CollectVisibleVariables(steps, editIndex >= 0 ? editIndex : plan.At);
        var saved = prior?.Sampling;
        bool progress = kind == FlowKind.Progress, color = kind == FlowKind.WaitColor;
        var panel = new StackPanel { Spacing = 8, MinWidth = 350 };
        static string Num(double value) => value.ToString("R", CultureInfo.InvariantCulture);
        static int Integer(TextBox field) => int.TryParse(field.Text.Trim(), NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out int value) ? value : throw new FormatException($"{field.Header} 须为整数。");

        (string Code, string Label)[] modes = kind switch
        {
            FlowKind.WaitColor => [("disappear", "消失 · 所有像素均不匹配"), ("appear", "出现 · 任一像素匹配")],
            FlowKind.Progress => [("area", "面积占比"), ("right", "从左向右"), ("left", "从右向左"),
                                  ("down", "从上向下"), ("up", "从下向上")],
            _ => [("exact", "精确比较"), ("tolerant", "容差比较")]
        };
        var mode = MakeCombo(progress ? "填充方式" : color ? "变化方向" : "比较模式",
            modes.Select(m => m.Label), modes.FirstOrDefault(m => m.Code == saved?.Mode).Label, "SampleMode");
        panel.Children.Add(mode);
        var rgb = MakeBox(color ? "基准色 RGB" : "前景色 RGB", saved?.Color ?? "#00A050", "SampleColor");
        if (color || progress) panel.Children.Add(rgb);
        var tolerance = MakeBox("每个通道允许的差值（0–255，含边界）", Num(saved?.Tolerance ?? 0), "SampleTolerance");
        panel.Children.Add(tolerance);
        void UpdateTolerance() => tolerance.IsEnabled = color || progress || mode.SelectedIndex == 1;
        mode.SelectionChanged += (_, _) => UpdateTolerance();
        UpdateTolerance();

        var single = new CheckBox { Content = "只检查一个屏幕物理点", IsChecked = saved?.X != null };
        AutomationProperties.SetAutomationId(single, "SamplePoint");
        var x = MakeBox("屏幕 X", Num(saved?.X ?? 0), "SampleX");
        var y = MakeBox("屏幕 Y", Num(saved?.Y ?? 0), "SampleY");
        var region = new StackPanel { Spacing = 6 };
        var readRegion = BuildRegionEditor(region, prior?.Region, out _);
        if (color)
        {
            panel.Children.Add(single);
            panel.Children.Add(x);
            panel.Children.Add(y);
            void SelectArea()
            {
                x.Visibility = y.Visibility = single.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
                region.Visibility = single.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
            }
            single.Checked += (_, _) => SelectArea();
            single.Unchecked += (_, _) => SelectArea();
            SelectArea();
        }
        if (progress)
            panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap,
                Text = "选完整内区，排除边框。长度模式逐行或列检查，匹配至少一半才算填充，遇空隙即停。" });
        panel.Children.Add(region);
        var reference = MakeCombo("比较基准", (string[])["初始帧", "上一帧"],
            saved?.Reference == "previous" ? "上一帧" : "初始帧", "SampleReference");
        if (kind == FlowKind.WaitChange) panel.Children.Add(reference);
        var threshold = MakeBox(kind == FlowKind.WaitChange ? "最小变化率（%，须有像素变化）" : "允许的最大变化率（%）",
            Num(saved?.Threshold ?? (kind == FlowKind.WaitChange ? 1 : 0)), "SampleThreshold");
        if (!color && !progress) panel.Children.Add(threshold);
        var duration = MakeBox("连续稳定秒数（相对稳定段首帧）", Num(saved?.Duration ?? 1), "SampleDuration");
        if (kind == FlowKind.WaitStable) panel.Children.Add(duration);
        var timeout = MakeBox("总等待秒数（0 为无限可取消）", Num(prior?.TimeoutSec ?? 30), "SampleTimeout");
        var interval = MakeBox("采样间隔秒数（留空按执行频率）", prior?.IntervalSec is double iv ? Num(iv) : "", "SampleInterval");
        if (!progress) { panel.Children.Add(timeout); panel.Children.Add(interval); }
        var result = MakeBox("保存结果到变量", prior?.ResultVar ?? SuggestVarName(vars, progress ? "bar" : "sample"), "SampleResult");
        var assign = new CheckBox { Content = "赋给已有变量", IsChecked = prior?.ResultAssign ?? false };
        panel.Children.Add(result);
        panel.Children.Add(assign);
        panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = kind switch
        {
            FlowKind.Progress => "比较 data.progress_percent（0–100%）。候选分数 matches[1].confidence（0–1）仅用于定位识别，进度不返回分数。",
            FlowKind.WaitColor => "用 condition_met 判断是否等到指定颜色状态。",
            FlowKind.WaitStable => "用 condition_met 判断是否稳定。data.stable_ms 为连续稳定毫秒数。",
            _ => "用 condition_met 判断是否达到阈值。data.change_percent 为变化率（0–100%）。"
        }});
        var path = !progress && prior == null ? MakeCombo("到期后路径",
            (string[])["继续向下", "插入超时分支", "超时停止脚本 (stop_script)"], "继续向下", "SamplePath") : null;
        if (path != null) panel.Children.Add(path);

        await CommitWaitStepAsync(SamplingOptions.Title(kind), panel, prior, editIndex, plan, vars, () =>
        {
            bool point = color && single.IsChecked == true;
            return (prior ?? new FlowStep { Kind = kind, Id = FlowStep.NewId() }) with
            {
                ResultVar = result.Text.Trim(), ResultAssign = assign.IsChecked == true,
                TimeoutSec = progress ? null : ParseNonNegDouble(timeout.Text, "总等待秒数"),
                IntervalSec = progress || string.IsNullOrWhiteSpace(interval.Text) ? null : ParseNonNegDouble(interval.Text, "间隔"),
                Region = point ? null : readRegion(),
                Sampling = new SamplingOptions(modes[mode.SelectedIndex].Code,
                    tolerance.IsEnabled ? Integer(tolerance) : 0, color || progress ? rgb.Text.Trim() : null,
                    point ? Integer(x) : null, point ? Integer(y) : null,
                    reference.SelectedIndex == 1 ? "previous" : "initial",
                    ParseNonNegDouble(threshold.Text, "变化率"), ParseNonNegDouble(duration.Text, "稳定时长"))
            };
        }, path == null ? null : () => (string)path.SelectedItem);
    }
}
