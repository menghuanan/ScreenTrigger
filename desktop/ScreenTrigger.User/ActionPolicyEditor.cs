using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ScreenTrigger.User;

internal static class ActionPolicyEditor
{
    internal static (StackPanel Panel, Func<ActionPolicySpec> Read) BuildEditorPanel(
        bool supportsCurve, bool supportsOffset, ActionPolicySpec? initial, string inheritLabel = "继承上级策略")
    {
        var init = (initial ?? new ActionPolicySpec()).NormalizeFor(supportsCurve, supportsOffset);
        var root = new StackPanel { Spacing = 8 };

        static ComboBox ModeCombo(string header, string inheritText, PolicyMode selected)
        {
            var box = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
            box.Items.Add(new ComboBoxItem { Content = inheritText, Tag = PolicyMode.Inherit });
            box.Items.Add(new ComboBoxItem { Content = header.Contains("曲线") || header.Contains("贝塞尔") ? "关闭曲线，使用线性路径" : "禁用此项", Tag = PolicyMode.Disabled });
            box.Items.Add(new ComboBoxItem { Content = "自定义", Tag = PolicyMode.Custom });
            box.SelectedIndex = selected switch { PolicyMode.Disabled => 1, PolicyMode.Custom => 2, _ => 0 };
            return box;
        }
        static Grid TwoCol(UIElement a, UIElement b)
        {
            var g = new Grid { ColumnSpacing = 8 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn((FrameworkElement)a, 0); Grid.SetColumn((FrameworkElement)b, 1);
            g.Children.Add(a); g.Children.Add(b);
            return g;
        }
        static TextBox IntBox(string header, int value) => new() { Header = header, Text = value.ToString(CultureInfo.InvariantCulture) };
        static int ParseInt(TextBox box, string label)
        {
            if (!int.TryParse(box.Text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v))
                throw new FormatException($"{label}须填写整数。");
            return v;
        }

        var delayMode = ModeCombo("前置随机延时 (delay_ms)", inheritLabel, init.DelayMode);
        var delayMin = IntBox("最小延时 (ms)", init.DelayMin);
        var delayMax = IntBox("最大延时 (ms)", init.DelayMax);
        var delayFields = TwoCol(delayMin, delayMax);
        delayFields.Visibility = init.DelayMode == PolicyMode.Custom ? Visibility.Visible : Visibility.Collapsed;
        delayMode.SelectionChanged += (_, _) => delayFields.Visibility =
            ((delayMode.SelectedItem as ComboBoxItem)?.Tag is PolicyMode.Custom) ? Visibility.Visible : Visibility.Collapsed;
        root.Children.Add(delayMode);
        root.Children.Add(delayFields);

        ComboBox? curveMode = null; TextBox? c1x = null, c1y = null, c2x = null, c2y = null;
        if (supportsCurve)
        {
            curveMode = ModeCombo("三次贝塞尔控制点偏移 (curve)", inheritLabel, init.CurveMode);
            c1x = IntBox("C1 X", init.C1X); c1y = IntBox("C1 Y", init.C1Y);
            c2x = IntBox("C2 X", init.C2X); c2y = IntBox("C2 Y", init.C2Y);
            var curveFields = new StackPanel { Spacing = 6, Visibility = init.CurveMode == PolicyMode.Custom ? Visibility.Visible : Visibility.Collapsed };
            curveFields.Children.Add(TwoCol(c1x, c1y));
            curveFields.Children.Add(TwoCol(c2x, c2y));
            curveMode.SelectionChanged += (_, _) => curveFields.Visibility =
                ((curveMode.SelectedItem as ComboBoxItem)?.Tag is PolicyMode.Custom) ? Visibility.Visible : Visibility.Collapsed;
            root.Children.Add(curveMode);
            root.Children.Add(curveFields);
        }

        ComboBox? offsetMode = null; TextBox? xMin = null, xMax = null, yMin = null, yMax = null;
        if (supportsOffset)
        {
            offsetMode = ModeCombo("点击落点随机偏移 (offset)", inheritLabel, init.OffsetMode);
            xMin = IntBox("X 最小", init.XMin); xMax = IntBox("X 最大", init.XMax);
            yMin = IntBox("Y 最小", init.YMin); yMax = IntBox("Y 最大", init.YMax);
            var offsetFields = new StackPanel { Spacing = 6, Visibility = init.OffsetMode == PolicyMode.Custom ? Visibility.Visible : Visibility.Collapsed };
            offsetFields.Children.Add(TwoCol(xMin, xMax));
            offsetFields.Children.Add(TwoCol(yMin, yMax));
            offsetMode.SelectionChanged += (_, _) => offsetFields.Visibility =
                ((offsetMode.SelectedItem as ComboBoxItem)?.Tag is PolicyMode.Custom) ? Visibility.Visible : Visibility.Collapsed;
            root.Children.Add(offsetMode);
            root.Children.Add(offsetFields);
        }

        return (root, () =>
        {
            static PolicyMode ModeOf(ComboBox? c) => (c?.SelectedItem as ComboBoxItem)?.Tag is PolicyMode m ? m : PolicyMode.Inherit;
            var dm = ModeOf(delayMode);
            var cm = supportsCurve ? ModeOf(curveMode) : PolicyMode.Inherit;
            var om = supportsOffset ? ModeOf(offsetMode) : PolicyMode.Inherit;
            var spec = new ActionPolicySpec(
                dm, dm == PolicyMode.Custom ? ParseInt(delayMin, "最小延时") : init.DelayMin, dm == PolicyMode.Custom ? ParseInt(delayMax, "最大延时") : init.DelayMax,
                cm, cm == PolicyMode.Custom ? ParseInt(c1x!, "C1 X") : init.C1X, cm == PolicyMode.Custom ? ParseInt(c1y!, "C1 Y") : init.C1Y,
                    cm == PolicyMode.Custom ? ParseInt(c2x!, "C2 X") : init.C2X, cm == PolicyMode.Custom ? ParseInt(c2y!, "C2 Y") : init.C2Y,
                om, om == PolicyMode.Custom ? ParseInt(xMin!, "X 最小") : init.XMin, om == PolicyMode.Custom ? ParseInt(xMax!, "X 最大") : init.XMax,
                    om == PolicyMode.Custom ? ParseInt(yMin!, "Y 最小") : init.YMin, om == PolicyMode.Custom ? ParseInt(yMax!, "Y 最大") : init.YMax);
            spec.Validate(supportsCurve, supportsOffset);
            return spec;
        });
    }
}
