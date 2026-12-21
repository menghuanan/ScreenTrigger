using System.Globalization;

namespace ScreenTrigger.User;

internal sealed record AutomationOptions(string Op, string[] Targets, string Input = "",
    int X = 0, int Y = 0, int U = 0, int V = 0, int I = 1, int J = 1, int Ms = 0,
    string Mode = "", string Button = "left", int Clicks = 1, ActionPolicySpec? Policy = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public double? PixelsPerSecond { get; init; }

    internal static int TravelMilliseconds(int x, int y, double speed)
    {
        if (!double.IsFinite(speed) || speed <= 0) throw new FormatException("速度须为有限正数。");
        double ms = Math.Sqrt((double)x*x + (double)y*y) * 1000 / speed;
        if (ms > 5000) throw new FormatException("预计时长超过 5000 ms，请提高速度或缩短距离。");
        return (int)Math.Ceiling(ms);
    }

    internal static readonly Dictionary<string,string> Titles = new()
    {
        ["batch"]="同帧多目标", ["priority"]="按优先级尝试", ["positions"]="匹配位置与准确数量",
        ["page"]="读取下一批位置", ["relative"]="相对位置识别", ["targetClick"]="相对位置点击",
        ["drag"]="目标间拖拽", ["capture"]="保存区域截图引用", ["ocr"]="读取截图文字",
        ["release"]="释放截图", ["png"]="保存截图为 PNG", ["pointer"]="获取鼠标位置",
        ["savePoint"]="保存鼠标位置", ["restorePoint"]="恢复鼠标位置",
        ["move"]="相对移动", ["key"]="按键与按住时长", ["sequence"]="连续按键序列",
        ["click"]="点击与按住时长", ["mouse"]="鼠标按下或释放"
    };

    internal string Title => Titles.GetValueOrDefault(Op) ?? throw new FormatException("未知步骤。");
    internal static bool IsInput(string op) => op is "restorePoint" or "move" or "drag" or "targetClick" or "click" or "key" or "mouse" or "sequence";
    internal static bool HasResult(string op) => op is not ("restorePoint" or "release" or "png" or "move" or "key" or "sequence" or "click" or "mouse");
    internal static bool NeedsVariable(string op) => op is "restorePoint" or "page" or "ocr" or "release" or "png";
    internal static bool UsesImage(string op) => op is "ocr" or "release" or "png";
    internal bool ImageParameter => UsesImage(Op) && Mode == "子脚本参数";
    internal static string[] Modes(string op) => op switch
    {
        "batch" => ["一次查全", "等待任一", "等待全部"],
        "positions" => ["首项", "全部（分页）", "全部（实验 ORB 多实例）"],
        "relative" => ["中心", "左上角"],
        "ocr" or "release" or "png" => ["截图结果变量", "截图引用变量", "子脚本参数"],
        "key" => ["轻按", "按下", "释放", "按住"],
        "mouse" => ["按下", "释放"],
        _ => []
    };

    internal string Render(FlowStep step)
    {
        static string Q(string text) => VariableStep.Quote(text);
        static string Seconds(int n) => (n / 1000m).ToString(CultureInfo.InvariantCulture);
        if (string.IsNullOrEmpty(Op) || Input == null || Mode == null || Targets == null || Targets.Any(string.IsNullOrWhiteSpace) || Targets.Length > 100 ||
            I < 1 || J < 1 || Ms is < 0 or > 1800000 || Clicks is < 1 or > 2 ||
            Button is not ("left" or "middle" or "right") || (Op is "drag" or "move" or "restorePoint" && Ms > 5000) ||
            (PixelsPerSecond.HasValue && (Op != "move" || Ms != 0)) ||
            (Modes(Op).Length > 0 && !Modes(Op).Contains(Mode) && !(UsesImage(Op) && Mode == "")))
            throw new FormatException("动作参数或模式无效。");
        if (HasResult(Op) && !FlowStep.IsValidLuaVarName(step.ResultVar) ||
            NeedsVariable(Op) && (ImageParameter ? string.IsNullOrWhiteSpace(Input) : !FlowStep.IsValidLuaVarName(Input)))
            throw new FormatException("请指定合法变量名。");
        string Image()
        {
            if (Mode == "") return $"{Input}.data.image"; // Preserve pre-existing step markers.
            string value = ImageParameter ? $"args[{Q(Input)}]" :
                Mode == "截图引用变量" ? Input : $"{Input}.data.image";
            // A missing image must never turn into ocr_v2(nil), which captures the screen.
            return $"(assert({value}, \"缺少截图引用\"))";
        }
        string Target(int n) => n < Targets.Length ? Q(Targets[n]) : throw new FormatException("请先选择目标。");
        string List()
        {
            if (Targets.Length == 0 || Targets.Distinct().Count() != Targets.Length)
                throw new FormatException("需要 1–100 个不同目标。");
            return "{" + string.Join(",", Targets.Select(Q)) + "}";
        }
        string Call(string name, string args, bool delay = true)
        {
            var p = Policy ?? new();
            if (!delay) p = p with { DelayMode = PolicyMode.Disabled };
            p.Validate(Op is "restorePoint" or "move" or "drag" or "click" or "targetClick", Op is "click" or "targetClick");
            return p.IsAllInherit ? $"{name}({args})" : $"action_with_policy({p.ToLuaTable()}, {Q(name)}, {args})";
        }
        string Key(string k) => StepField.Keys.Contains(k) ? Q(k) : throw new FormatException($"不支持按键 {k}。");
        string Sequence()
        {
            var lines = Input.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length is < 1 or > 512) throw new FormatException("序列需要 1–512 行。");
            var calls = new List<string>();
            int last = 0;
            HashSet<string> held = [];
            foreach (string line in lines)
            {
                var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length is < 2 or > 3 || !int.TryParse(fields[0], out int at) || at < last || at > 1800000)
                    throw new FormatException("按时间升序填写毫秒、键名和可选的按下或释放。");
                string key = Key(fields[1].ToLowerInvariant());
                string api = fields.ElementAtOrDefault(2) switch {
                    null when !held.Contains(key) => "press_key",
                    "按下" when held.Add(key) => "key_down", "释放" when held.Remove(key) => "key_up",
                    _ => throw new FormatException("请检查按下与释放的顺序和配对。")
                };
                if (at > last) calls.Add($"wait({Seconds(at-last)})");
                calls.Add(Call(api, key, false));
                last = at;
            }
            if (held.Count != 0) throw new FormatException("序列结束前须释放按键。");
            return "do " + string.Join(" ", calls) + " end";
        }
        string secs = Seconds(PixelsPerSecond is double speed ? TravelMilliseconds(X, Y, speed) : Ms);
        return Op switch
        {
            "batch" when Mode == "一次查全" => $"find_targets_v2({List()})",
            "batch" => $"{(Mode == "等待任一" ? "wait_for_any_target_v2" : "wait_for_all_targets_v2")}({List()}, {secs})",
            "priority" => $"priority_target_v2({List()})",
            "positions" when Mode == "首项" => $"find_first_target_v2({Target(0)})",
            "positions" => $"find_positions_v2({Target(0)}, {(Mode.Contains("ORB") ? "true" : "false")})",
            "page" => $"next_positions_v2({Input}.next_page)",
            "relative" when U > 0 && V > 0 => $"find_relative_v2({Target(0)}, {Target(1)}, {I}, {Q(Mode == "中心" ? "center" : "top_left")}, {X}, {Y}, {U}, {V})",
            "relative" => throw new FormatException("子区宽高必须为正整数。"),
            "targetClick" => Call("click_target_v2", $"{Target(0)}, {X}, {Y}, {Q(Button)}, {Ms}, {Clicks}"),
            "drag" => Call("drag_targets_v2", $"{Target(0)}, {Target(1)}, {I}, {J}, {X}, {Y}, {U}, {V}, {secs}"),
            "capture" => $"capture_screen_v2({step.Region?.ToLua() ?? ""})",
            "ocr" => $"ocr_v2({Image()})",
            "release" => $"release_image({Image()})",
            "png" => $"save_png({Image()})",
            "restorePoint" => $"do local p={Input} " +
                "assert(type(p)=='table' and type(p.data)=='table' and type(p.data.point)=='table','未保存鼠标位置') " +
                "assert(p.data.mode==pointer_mode(),'保存时的指针模式与当前不符') " +
                Call("move_to", $"p.data.point.x,p.data.point.y,{secs}") + " end",
            "move" when PixelsPerSecond.HasValue && X == 0 && Y == 0 => "do end",
            "pointer" or "savePoint" => "(function() local x,y=get_mouse_position() return {data={point={x=x,y=y},mode=pointer_mode()}} end)()",
            "move" => "do local x,y=get_mouse_position() " + Call("move_to", $"x+({X}), y+({Y}), {secs}") + " end",
            "key" when Mode == "按住" && Ms > 0 => $"do {Call("key_down",Key(Input))} wait({secs}) {Call("key_up",Key(Input),false)} end",
            "key" => Call(Mode switch { "按下" => "key_down", "释放" => "key_up", _ => "press_key" }, Key(Input)),
            "sequence" => Sequence(),
            "mouse" => Call(Mode == "按下" ? "mouse_down" : "mouse_up", Q(Button)),
            "click" => Call("click_at", $"{X}, {Y}, {Q(Button)}, {Clicks}, {Ms}"),
            _ => throw new FormatException("未知动作。")
        };
    }

    internal static void ValidatePairs(IEnumerable<ScriptStep> rows)
    {
        HashSet<string> held = [];
        foreach (var row in rows)
        {
            if (row.Boundary && held.Count != 0) throw new FormatException("跨流程分支前请配对释放按键或鼠标。");
            if (row.Flow?.Automation is not { Op: "key" or "mouse" } step) continue;
            string id = step.Op == "key" ? step.Input : "鼠标 " + step.Button;
            if (step.Mode == "按下") held.Add(id);
            if (step.Mode == "释放" && !held.Remove(id)) throw new FormatException($"{id} 缺少对应按下。");
        }
        if (held.Count > 0) throw new FormatException("缺少释放步骤：" + string.Join("、", held));
    }
}
