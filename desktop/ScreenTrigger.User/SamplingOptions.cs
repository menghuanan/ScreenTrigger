using System.Globalization;

namespace ScreenTrigger.User;

internal sealed record SamplingOptions(
    string Mode, int Tolerance = 0, string? Color = null, int? X = null, int? Y = null,
    string Reference = "initial", double Threshold = 0, double Duration = 1)
{
    internal static string Title(FlowKind kind) => kind switch
    {
        FlowKind.WaitColor => "等待颜色变化",
        FlowKind.WaitChange => "检测画面变化",
        FlowKind.WaitStable => "等待画面稳定",
        FlowKind.Progress => "进度条识别",
        _ => throw new FormatException("未知采样类型。")
    };

    private static string Number(double value, bool positive = false)
    {
        if (!double.IsFinite(value) || value < 0 || positive && value == 0)
            throw new FormatException(positive ? "时长和间隔须大于零。" : "数值须为有限非负数。");
        return value.ToString("R", CultureInfo.InvariantCulture);
    }

    internal string Render(FlowStep step)
    {
        if (!FlowStep.IsValidLuaVarName(step.ResultVar))
            throw new FormatException("请填写有效的结果变量名。");
        if (Tolerance is < 0 or > 255)
            throw new FormatException("RGB 通道容差须在 0–255 之间。");
        var fields = new List<string> { FormattableString.Invariant($"tolerance={Tolerance}") };
        if (step.Region != null) fields.Add("region=" + step.Region.ToLua());
        if (step.Kind != FlowKind.Progress)
        {
            fields.Add("timeout=" + Number(step.TimeoutSec ?? 30));
            if (step.IntervalSec is double iv) fields.Add("interval=" + Number(iv, true));
        }
        if (step.Kind is FlowKind.WaitColor or FlowKind.Progress)
        {
            string rgb = Color?.Trim() ?? "";
            if (rgb.StartsWith('#')) rgb = rgb[1..];
            if (rgb.Length != 6 || !int.TryParse(rgb, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int n))
                throw new FormatException("颜色须为六位十六进制 RGB，例如 #00A050。");
            fields.Add(FormattableString.Invariant($"color={{r={n >> 16},g={(n >> 8) & 255},b={n & 255}}}"));
        }
        string fn;
        switch (step.Kind)
        {
            case FlowKind.WaitColor:
                fn = "wait_color_change_v2";
                if (Mode is not ("appear" or "disappear")) throw new FormatException("请选择颜色出现或消失。");
                if (X != null || Y != null)
                {
                    if (X == null || Y == null || step.Region != null) throw new FormatException("请指定单点或区域。");
                    fields.Add(FormattableString.Invariant($"point={{x={X},y={Y}}}"));
                }
                fields.Add("direction=" + VariableStep.Quote(Mode));
                break;
            case FlowKind.Progress:
                fn = "read_progress_v2";
                if (step.Region == null) throw new FormatException("请勾选限定识别区域，指定完整内区。");
                if (Mode is not ("area" or "right" or "left" or "up" or "down"))
                    throw new FormatException("请选择有效的填充模式。");
                fields.Add("mode=" + VariableStep.Quote(Mode));
                break;
            case FlowKind.WaitChange:
            case FlowKind.WaitStable:
                if (Mode is not ("exact" or "tolerant") || Mode == "exact" && Tolerance != 0)
                    throw new FormatException("非零容差需要选择容差模式。");
                if (Threshold > 100) throw new FormatException("变化率不能超过 100%。");
                fields.Add("mode=" + VariableStep.Quote(Mode));
                fields.Add("threshold=" + Number(Threshold));
                if (step.Kind == FlowKind.WaitStable)
                {
                    fn = "wait_screen_stable_v2";
                    fields.Add("duration=" + Number(Duration, true));
                }
                else
                {
                    fn = "wait_screen_change_v2";
                    if (Reference is not ("initial" or "previous")) throw new FormatException("请选择比较基准。");
                    fields.Add("reference=" + VariableStep.Quote(Reference));
                }
                break;
            default: throw new FormatException("未知采样类型。");
        }
        return $"{fn}({{{string.Join(", ", fields)}}})";
    }
}
