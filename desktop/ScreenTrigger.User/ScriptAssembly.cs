using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ScreenTrigger.User;

internal enum FieldKind { Integer, Milliseconds, Text, Button, Key, Target, Scope, Strategy, Path, KeyEvents }

internal sealed record StepField(string Label, FieldKind Kind, string Initial = "", int Min = int.MinValue, int Max = int.MaxValue)
{
    internal static readonly string[] Keys = [.. "abcdefghijklmnopqrstuvwxyz0123456789".Select(c => c.ToString()),
        .. Enumerable.Range(1, 12).Select(i => $"f{i}"), "enter", "space", "tab", "backspace", "delete", "esc",
        "up", "down", "left", "right", "ctrl", "shift", "alt", "win", "home", "end", "pageup", "pagedown", "insert", "printscreen"];
    internal bool Numeric => Kind is FieldKind.Integer or FieldKind.Milliseconds;
    internal bool Table => Kind is FieldKind.Path or FieldKind.KeyEvents;

    internal string Literal(string value)
    {
        if (Table) return RecordingFields.Literal(Kind, value);
        var culture = CultureInfo.InvariantCulture;
        if (Kind == FieldKind.Integer && int.TryParse(value, NumberStyles.AllowLeadingSign, culture, out int integer)
            && integer >= Min && integer <= Max) return integer.ToString(culture);
        if (Kind == FieldKind.Milliseconds && decimal.TryParse(value, NumberStyles.AllowDecimalPoint, culture, out decimal ms)
            && ms >= Min && ms <= Max) return (ms / 1000m).ToString("G29", culture);
        if (Numeric) throw new FormatException($"{Label}需要填写 {Min} 到 {Max} 之间的{(Kind == FieldKind.Integer ? "整数" : "数值")}。");
        bool valid = Kind switch {
            FieldKind.Text => value.Length > 0 && value.EnumerateRunes().Count() <= 10000,
            FieldKind.Button => value is "left" or "right" or "middle",
            FieldKind.Scope => value is "display" or "window" or "region",
            FieldKind.Strategy => value is "offset" or "relative",
            FieldKind.Key => Keys.Contains(value), _ => !string.IsNullOrWhiteSpace(value)
        };
        if (!valid) throw new FormatException($"请检查{Label}。");
        var literal = new StringBuilder("\"");
        foreach (char ch in value)
            literal.Append(ch switch { '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t",
                < ' ' or '\u007f' => $"\\x{(int)ch:X2}", _ => ch.ToString() });
        return literal.Append('"').ToString();
    }

    internal static string Unquote(string s)
    {
        if (!LuaSyntax.IsString(s)) throw new FormatException();
        if (s[0] == '[')
        {
            int open = s.IndexOf('[', 1);
            if (open < 1 || s.Length < 2 * (open + 1) || !s.EndsWith("]" + s[1..open] + "]", StringComparison.Ordinal)) throw new FormatException();
            var body = s[(open + 1)..^(open + 1)].ReplaceLineEndings("\n");
            return body.StartsWith('\n') ? body[1..] : body;
        }
        if (s[^1] != s[0]) throw new FormatException();
        StringBuilder text = new(); List<byte> bytes = [];
        void Flush() { if (bytes.Count > 0) { try { text.Append(new UTF8Encoding(false,true).GetString(bytes.ToArray())); } catch (DecoderFallbackException) { throw new FormatException(); } bytes.Clear(); } }
        for (int i = 1; i < s.Length - 1; i++)
        {
            char c = s[i];
            if (c != '\\') { Flush(); text.Append(c); continue; }
            if (++i >= s.Length - 1) throw new FormatException();
            c = s[i];
            if (c == 'x' && i + 2 < s.Length - 1 && byte.TryParse(s.AsSpan(i+1,2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
            { bytes.Add(hex); i += 2; continue; }
            if (char.IsAsciiDigit(c))
            {
                int first = i;
                while (i + 1 < s.Length - 1 && i < first + 2 && char.IsAsciiDigit(s[i+1])) i++;
                if (!byte.TryParse(s.AsSpan(first,i-first+1), out var b)) throw new FormatException();
                bytes.Add(b); continue;
            }
            Flush();
            if (c == 'z') { while (i+1 < s.Length-1 && char.IsWhiteSpace(s[i+1])) i++; continue; }
            if (c == 'u' && i+1 < s.Length && s[i+1] == '{')
            {
                int end = s.IndexOf('}', i+2);
                if (end < 0 || !int.TryParse(s.AsSpan(i+2,end-i-2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rune) || !Rune.IsValid(rune)) throw new FormatException();
                text.Append(new Rune(rune)); i=end; continue;
            }
            if (c == '\r' && i+1 < s.Length && s[i+1] == '\n') i++;
            text.Append(c switch { 'n' or '\r' or '\n' => '\n', 'r'=>'\r', 't'=>'\t', 'a'=>'\a', 'b'=>'\b', 'f'=>'\f', 'v'=>'\v',
                '\\' or '\'' or '"' => c, _ => throw new FormatException() });
        }
        Flush(); return text.ToString();
    }

    internal string ReadLiteral(string literal)
    {
        if (Table) return RecordingFields.Describe(Kind, literal);
        if (!Numeric) return Unquote(literal);
        decimal n = decimal.Parse(literal, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (Kind == FieldKind.Milliseconds) n *= 1000m;
        return n.ToString("0.############################", CultureInfo.InvariantCulture);
    }
}

internal sealed class AssemblyAction
{
    internal string Name { get; }
    internal string Category { get; }
    internal StepField[] Fields { get; }
    private readonly string template;
    private readonly List<LuaToken> pattern;
    internal string First => pattern[0].Text;
    private static readonly Regex Slot = new(@"@(\d+)");
    internal AssemblyAction(string name, string category, string template, params StepField[] fields)
    {
        Name = name; Category = category; this.template = template; Fields = fields; pattern = LuaSyntax.Lex(template);
    }

    internal ScriptStep Create(string[] values, ScriptStep? prior = null, ActionPolicySpec? policy = null)
    {
        if (First is "click_anchor" or "scroll_anchor") RecordingPoint.Parse(string.Join(" ", values.Take(6)));
        var literals = Fields.Select((f, i) => f.Literal(values[i])).ToArray();
        var effectivePolicy = policy ?? prior?.Policy;
        if (effectivePolicy is { IsAllInherit: false } pol && ActionPolicyCodec.Supports(First, out bool hasCurve, out bool hasOffset))
        {
            var normalized = pol.NormalizeFor(hasCurve, hasOffset);
            normalized.Validate(hasCurve, hasOffset);
            if (!normalized.IsAllInherit)
            {
                string inner = Slot.Replace(template, m => literals[int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)]);
                string argText = First == "type_text" && !inner.StartsWith("type_text(", StringComparison.Ordinal)
                    ? literals[0]
                    : inner[(First.Length + 1)..^1];
                string suffix = string.IsNullOrWhiteSpace(argText) ? "" : ", " + argText;
                string wrapped = $"action_with_policy({normalized.ToLuaTable()}, \"{First}\"{suffix})";
                return prior != null
                    ? prior with { Values = values, Source = wrapped, Policy = normalized, Slots = null }
                    : new(this, values, wrapped) { Policy = normalized };
            }
        }
        if (prior?.Slots is { } spans && prior.Policy is null or { IsAllInherit: true })
        {
            var edited = new StringBuilder(prior.Source);
            for (int i = spans.Length - 1; i >= 0; i--)
                if (values[i] != prior.Values[i]) edited.Remove(spans[i].Start, spans[i].Length).Insert(spans[i].Start, literals[i]);
            return prior with { Values = values, Source = edited.ToString(), Policy = null };
        }
        string rendered = Slot.Replace(template, m => literals[int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)]);
        return prior != null
            ? prior with { Values = values, Source = rendered, Policy = null, Slots = null }
            : new(this, values, rendered);
    }

    internal ScriptStep? Read(LuaSyntax doc, LuaStatement stmt)
    {
        var tokens = doc.Tokens; int at = stmt.First, start = tokens[at].Start;
        var values = new string[Fields.Length]; var spans = new (int Start,int Length)[Fields.Length];
        try
        {
            for (int p = 0; p < pattern.Count; p++)
            {
                if (at >= stmt.After) return null;
                string expected = pattern[p].Text, actual = tokens[at].Text;
                if (expected != "@")
                {
                    if (expected != actual && !(LuaSyntax.IsString(expected) && LuaSyntax.IsString(actual) && StepField.Unquote(actual) == StepField.Unquote(expected))) return null;
                    at++; continue;
                }
                int index = int.Parse(pattern[++p].Text, CultureInfo.InvariantCulture), begin = at;
                var field = Fields[index];
                if (field.Table)
                {
                    if (actual != "{") return null;
                    int nesting = 0;
                    do { string t = tokens[at++].Text; if (t == "{") nesting++; else if (t == "}") nesting--; }
                    while (at < stmt.After && nesting > 0);
                    if (nesting != 0) return null;
                }
                else { at++; if (field.Numeric && actual == "-") { if (at == stmt.After) return null; at++; } }
                string raw = doc.Source[tokens[begin].Start..tokens[at-1].End];
                values[index] = field.ReadLiteral(field.Numeric && at > begin+1 ? "-" + tokens[at-1].Text : raw);
                field.Literal(values[index]);
                spans[index] = (tokens[begin].Start - start, tokens[at-1].End - tokens[begin].Start);
            }
            if (at != stmt.After) return null;
            return new(this, values, doc.Source[start..tokens[at-1].End]) { Slots = spans };
        }
        catch (Exception ex) when (ex is FormatException or OverflowException) { return null; }
    }
}

internal sealed record ScriptStep(AssemblyAction? Action, string[] Values, string Source)
{
    internal ActionPolicySpec? Before { get; init; }
    internal const string DelayMarker = " --[[ScreenTrigger.delay]] ";
    internal string BeforeSource => Before switch
    {
        { DelayMode: PolicyMode.Inherit } => "wait_random(step_delay_v2())" + DelayMarker,
        { DelayMode: PolicyMode.Custom } p => string.Create(CultureInfo.InvariantCulture,
            $"wait_random({p.DelayMin / 1000m}, {p.DelayMax / 1000m})") + DelayMarker,
        _ => ""
    };

    internal static ActionPolicySpec? ParseDelay(string source)
    {
        if (source == "wait_random(step_delay_v2())") return new();
        var m = Regex.Match(source, @"^wait_random\(([0-5](?:\.[0-9]{1,3})?), ([0-5](?:\.[0-9]{1,3})?)\)$");
        if (!m.Success) return null;
        int Ms(int n) => (int)(decimal.Parse(m.Groups[n].Value, CultureInfo.InvariantCulture) * 1000);
        return Ms(1) <= Ms(2) && Ms(2) <= 5000 ? new(PolicyMode.Custom, Ms(1), Ms(2)) : null;
    }

    internal bool CanDelay => !Boundary && !IsScaffold && Flow?.Kind is not (FlowKind.Label or FlowKind.Hotkey or FlowKind.ClickText)
        && (Action != null || Variable != null || Flow != null)
        && !(Action != null && ActionPolicyCodec.Supports(Action.First, out _, out _))
        && Variable?.Operation is not ("点击目标" or "移动到目标")
        && !(Flow?.Automation is { Op: not "sequence" } a && AutomationOptions.IsInput(a.Op));

    internal VariableStep? Variable { get; init; }
    internal FlowStep? Flow { get; init; }
    internal string Prefix { get; init; } = "";
    internal string Label { get; init; } = "Lua 代码";
    internal int Depth { get; init; }
    internal bool Boundary { get; init; }
    internal bool IsScaffold => Flow?.IsScaffold ?? false;
    internal ActionPolicySpec? Policy { get; init; }
    internal (int Start,int Length)[]? Slots { get; init; }
    public string Title => Flow?.Title ?? Action?.Name ?? Label;
    internal string Summary(Func<string, string?> targetName)
    {
        if (Variable is { } v) return $"{v.Operation} · {v.Input} {v.Field} {v.Right}".Trim();
        if (Flow is { } f)
        {
            string baseSum = f.Kind switch
            {
                FlowKind.Automation when f.Automation is { } a => a.Op switch
                {
                    "move" => $"终点 (当前 X + {a.X}, 当前 Y + {a.Y}) · {a.Ms} ms",
                    "key" => $"{a.Input} · {a.Mode} · {a.Ms} ms",
                    "mouse" => $"{a.Button} · {a.Mode}",
                    "click" => $"({a.X}, {a.Y}) · {a.Button} × {a.Clicks} · {a.Ms} ms",
                    _ => string.Join(" → ", a.Targets.Select(id => targetName(id) ?? id)) + " " + a.Mode
                },
                FlowKind.WaitTarget => $"{(f.WaitMode == "disappear" ? "等待消失" : "等待出现")} · {(targetName(f.TargetIdInput ?? "") ?? f.TargetIdInput)}",
                FlowKind.Hotkey => f.Keys is { Length: > 0 } ? $"按下 {string.Join(" → ", f.Keys)}，逆序释放 {string.Join(" → ", f.Keys.Reverse())}" : "",
                FlowKind.VisualAssert when f.AssertMode == "target" => $"{(targetName(f.TargetIdInput ?? "") ?? f.TargetIdInput)} · 失败提示：{f.Message}",
                FlowKind.VisualAssert => $"失败提示：{f.Message}",
                _ => f.Region != null ? $"区域 {f.Region.Describe()}" : ""
            };
            if (string.IsNullOrEmpty(baseSum)) baseSum = f.Title;
            return Policy is { IsAllInherit: false } ? $"{baseSum} · 策略({Policy.SummaryTag})" : baseSum;
        }
        if (Action == null) return Source.Split(['\r','\n'],2)[0];
        if (Action.Name == "OCR 识别") return "将识别文字写入运行日志";
        if (Action.Name == "OCR 导出") return "将识别文字写入所选 TXT 文件";
        string summary = string.Join(" · ", Action.Fields.Select((field, i) => field.Kind switch {
            FieldKind.Target => targetName(Values[i]) ?? $"目标 {Values[i]}",
            FieldKind.Button => Values[i] switch { "left" => "左键", "right" => "右键", _ => "中键" },
            FieldKind.Path => $"{Values[i].Count(c => c == '\n') + 1} 个轨迹点",
            FieldKind.KeyEvents => $"{Values[i].Count(c => c == '\n') + 1} 个按键事件",
            FieldKind.Scope => Values[i] switch { "window" => "窗口", "region" => "选区", _ => "显示器" },
            FieldKind.Strategy => Values[i] == "relative" ? "相对定位" : "偏移定位",
            FieldKind.Milliseconds => Values[i] + " ms",
            FieldKind.Integer => $"{field.Label} {Values[i]}", _ => Values[i].ReplaceLineEndings(" ")
        }));
        return Policy is { IsAllInherit: false } ? $"{summary} · 策略({Policy.SummaryTag})" : summary;
    }
}

internal static class ScriptAssembly
{
    private static StepField Number(string label, string initial = "0", int min = int.MinValue, int max = int.MaxValue)
        => new(label, FieldKind.Integer, initial, min, max);
    private static StepField Time(string label, string initial, int max)
        => new(label, FieldKind.Milliseconds, initial, 0, max);
    private static readonly StepField Target = new("目标", FieldKind.Target);
    internal const string ReadOcrSource = "for _, block in ipairs(ocr(nil, nil, nil, false)) do log(block.text) end";
    internal const string ExportSource = "ocr(nil, nil, nil, true)";
    internal static readonly AssemblyAction[] Actions = [
        new("鼠标点击", "鼠标与键盘", "click_at(@0, @1, @2, @3)", Number("X"), Number("Y"), new("鼠标按钮", FieldKind.Button, "left"), Number("点击次数", "1", 1, 2)),
        new("鼠标移动", "鼠标与键盘", "move_to(@0, @1, @2)", Number("X"), Number("Y"), Time("移动时长（ms）", "200", 5000)),
        new("鼠标拖拽", "鼠标与键盘", "drag(@0, @1, @2, @3, @4)", Number("起点 X"), Number("起点 Y"), Number("终点 X"), Number("终点 Y"), Time("拖拽时长（ms）", "500", 5000)),
        new("鼠标滚动", "鼠标与键盘", "scroll(@0)", Number("滚轮格数", "1", -100, 100)),
        new("键盘按键", "鼠标与键盘", "press_key(@0)", new StepField("按键", FieldKind.Key, "enter")),
        new("输入文本", "鼠标与键盘", "type_text(@0)", new StepField("文本", FieldKind.Text)),
        new("等待", "流程控制", "wait(@0)", Time("等待时间（ms）", "500", int.MaxValue)),
        new("等待目标", "流程控制", "if not wait_for_target(@0, @1) then stop_script(\"等待目标超时\") end", Target, Time("超时（ms，0 表示持续等待）", "5000", int.MaxValue)),
        new("目标识别", "识别与导出", "do local found = find_target(@0) log(found and \"找到目标\" or \"未找到目标\") end", Target),
        new("点击目标", "识别与导出", "click_target(@0)", Target),
        new("颜色识别", "识别与导出", "do local found = find_color({color_space=\"rgb\", color={r=@0, g=@1, b=@2}}) log(found and \"找到颜色\" or \"未找到颜色\") end",
            Number("红", "255", 0, 255), Number("绿", "0", 0, 255), Number("蓝", "0", 0, 255)),
        new("OCR 识别", "识别与导出", ReadOcrSource),
        new("OCR 导出", "识别与导出", ExportSource)
    ];

    private const string Anchor = "{version=1,scope=@0,strategy=@1,reference_width=@2,reference_height=@3,x=@4,y=@5}";
    private static readonly StepField[] AnchorFields = [new("定位范围", FieldKind.Scope), new("定位策略", FieldKind.Strategy),
        Number("参考宽度","1",1), Number("参考高度","1",1), Number("X","0",0), Number("Y","0",0)];
    private static AssemblyAction Optional(int index, string template, int fields)
        => new(Actions[index].Name, Actions[index].Category, template, Actions[index].Fields[..fields]);
    private static readonly ILookup<string, AssemblyAction> Matchers = Actions.Concat(new AssemblyAction[] {
        Optional(0, "click_at(@0,@1)", 2), Optional(0, "click_at(@0,@1,@2)", 3),
        Optional(1, "move_to(@0,@1)", 2), Optional(2, "drag(@0,@1,@2,@3)", 4),
        Optional(5, "type_text @0", 1),
        new("查找目标","识别与导出","find_target(@0)", Target),
        new("等待目标","流程控制","wait_for_target(@0)", Target),
        new("等待目标","流程控制","wait_for_target(@0,@1)", Target, Time("超时（ms）","5000",int.MaxValue)),
        new("读取屏幕文字","识别与导出","ocr()"),
        new("读取屏幕文字","识别与导出","ocr(nil,nil,nil,false)"),
        new("录制点击","录制","click_anchor("+Anchor+",@6,@7,@8)", [.. AnchorFields, new("鼠标按钮",FieldKind.Button), Number("次数","1",1,2), Number("按住时长（ms）","0",0,1800000)]),
        new("录制滚动","录制","scroll_anchor("+Anchor+",@6)", [.. AnchorFields, Number("滚轮增量","120",-32768,32767)]),
        new("录制拖拽","录制","drag_anchor(@0,@1)", new("轨迹（每行：范围 策略 参考宽 参考高 X Y）", FieldKind.Path), Number("拖拽时长（ms）","0",0,1800000)),
        new("录制按键","录制","recorded_keys(@0,@1)", new("定位范围",FieldKind.Scope), new("事件（每行：毫秒 按下/抬起 键名或扫描码）",FieldKind.KeyEvents))
    }).ToLookup(a => a.First);

    internal static List<ScriptStep> Read(string source) => Read(source, out _);
    internal static List<ScriptStep> Read(string source, out string trailing)
    {
        var doc = new LuaSyntax(source);
        var rows = new List<ScriptStep>(); int end = 0;
        void Visit(LuaStatement node, int depth)
        {
            string first = doc.Tokens[node.First].Text;
            int start = doc.Tokens[node.First].Start, last = doc.Tokens[node.After - 1].End;
            string prefix = source[end..start];
            string detachedB64 = "";
            var markerMatch = FlowStep.TrailingPrefixMarker.Match(prefix);
            if (markerMatch.Success && markerMatch.Value.EndsWith(" ", StringComparison.Ordinal))
            {
                detachedB64 = markerMatch.Groups[1].Value;
                prefix = prefix[..markerMatch.Index];
            }

            string stmtText = source[start..last];
            ScriptStep? step = null;
            if (detachedB64.Length > 0 && FlowStep.Read(stmtText, detachedB64) is { } taggedFlow)
            {
                string fullSource = $"{FlowStep.MarkerPrefix}{detachedB64}]] {stmtText}";
                step = taggedFlow.Step.Row(policy: taggedFlow.Policy, fullSourceOverride: fullSource);
            }
            if (step == null && node.Parts == null && detachedB64.Length == 0)
            {
                step = first == "action_with_policy"
                    ? TryReadWithPolicy(doc, node)
                    : Matchers[first].Select(a => a.Read(doc, node)).FirstOrDefault(s => s != null);
            }
            else if (step == null && detachedB64.Length == 0)
            {
                // Multi-statement built-in macros such as "do local found = find_target(...) ... end"
                step = Matchers[first].Select(a => a.Read(doc, node)).FirstOrDefault(s => s != null);
            }

            if (step == null && node.Parts != null)
            {
                foreach (var part in node.Parts) Visit(part, depth + (part.Boundary ? 0 : 1));
                return;
            }

            string label = !node.Boundary && node.Label.StartsWith("调用 ") && Matchers[first].FirstOrDefault() is { } action ? action.Name + "（表达式）" : node.Label;
            if (step == null && !node.Boundary && VariableStep.Read(stmtText) is { } variable)
                step = variable.Row();
            if (step == null && FlowStep.Read(stmtText, detachedB64) is { } flowMatch)
            {
                string fullSource = detachedB64.Length > 0 ? $"{FlowStep.MarkerPrefix}{detachedB64}]] {stmtText}" : stmtText;
                step = flowMatch.Step.Row(policy: flowMatch.Policy, fullSourceOverride: fullSource);
            }
            if (step == null && detachedB64.Length == 0 && !node.Boundary && TryReadPlainHotkey(doc, node) is { } hotkeyStep)
                step = hotkeyStep;

            if (step?.Flow == null && detachedB64.Length > 0)
            {
                // Marker did not validate; keep exact original bytes intact in Prefix.
                prefix = source[end..start];
            }
            step ??= new(null, [], stmtText) { Label = label, Boundary = node.Boundary };
            if (step.CanDelay && prefix == ScriptStep.DelayMarker && rows.Count > 0 &&
                rows[^1].Depth == depth && ScriptStep.ParseDelay(rows[^1].Source) is { } delay &&
                (step with { Before = delay }).BeforeSource == rows[^1].Source + prefix)
            {
                prefix = rows[^1].Prefix;
                rows.RemoveAt(rows.Count-1);
                step = step with { Before = delay };
            }
            rows.Add(step with { Prefix = prefix, Depth = depth });
            end = last;
        }
        foreach (var node in doc.Statements()) Visit(node,0);
        trailing = source[end..];
        if (rows.Count == 0 && !string.IsNullOrWhiteSpace(trailing)) { rows.Add(new(null,[],trailing) { Label = "Lua 注释与分隔符" }); trailing = ""; }
        return rows;
    }

    internal static string Write(IReadOnlyList<ScriptStep> steps, string trailing)
        => string.Concat(steps.Select(s => s.Prefix + s.BeforeSource + s.Source)) + trailing;

    private static ScriptStep? TryReadWithPolicy(LuaSyntax doc, LuaStatement node)
    {
        var tokens = doc.Tokens;
        int first = node.First, after = node.After;
        if (after - first < 6 || tokens[first].Text != "action_with_policy" || tokens[first + 1].Text != "(") return null;
        if (tokens[after - 1].Text != ")") return null;
        if (!ActionPolicyCodec.TryParseLuaTable(tokens, first + 2, after - 1, out int afterTable, out var policy) || policy == null) return null;
        if (afterTable + 2 > after - 1 || tokens[afterTable].Text != ",") return null;
        string apiToken = tokens[afterTable + 1].Text;
        if (!LuaSyntax.IsString(apiToken)) return null;
        string apiName;
        try { apiName = StepField.Unquote(apiToken); }
        catch (FormatException) { return null; }
        if (!ActionPolicyCodec.Supports(apiName, out bool hasCurve, out bool hasOffset)) return null;
        try { policy.Validate(hasCurve, hasOffset); }
        catch (FormatException) { return null; }

        int argCursor = afterTable + 2;
        string argsText = "";
        if (argCursor < after - 1)
        {
            if (tokens[argCursor].Text != ",") return null;
            if (argCursor + 1 < after - 1)
                argsText = doc.Source[tokens[argCursor + 1].Start..tokens[after - 2].End];
        }
        var innerDoc = new LuaSyntax($"{apiName}({argsText})");
        var stmts = innerDoc.Statements();
        if (stmts.Count != 1) return null;
        var inner = Matchers[apiName].Select(a => a.Read(innerDoc, stmts[0])).FirstOrDefault(s => s != null);
        if (inner == null && apiName == "hotkey") inner = TryReadPlainHotkey(innerDoc, stmts[0]);
        if (inner == null) return null;
        return inner with { Policy = policy, Source = doc.Source[tokens[first].Start..tokens[after - 1].End], Slots = null };
    }

    private static ScriptStep? TryReadPlainHotkey(LuaSyntax doc, LuaStatement node)
    {
        var tokens = doc.Tokens;
        int first = node.First, after = node.After;
        if (after - first < 4 || tokens[first].Text != "hotkey" || tokens[first + 1].Text != "(" || tokens[after - 1].Text != ")")
            return null;
        List<string> keys = [];
        int at = first + 2;
        while (at < after - 1)
        {
            if (!LuaSyntax.IsString(tokens[at].Text)) return null;
            try { keys.Add(StepField.Unquote(tokens[at].Text)); }
            catch (FormatException) { return null; }
            at++;
            if (at < after - 1)
            {
                if (tokens[at].Text != ",") return null;
                at++;
                if (at >= after - 1) return null;
            }
        }
        try { FlowStep.ValidateHotkeyKeys(keys); }
        catch (FormatException) { return null; }
        string stablePlainId = $"plain_hk_{tokens[first].Start}_{tokens[after - 1].End}";
        var flow = new FlowStep { Kind = FlowKind.Hotkey, Id = stablePlainId, PlainSource = true,
            Keys = [.. keys.Select(k => k.ToLowerInvariant())] };
        string raw = doc.Source[tokens[first].Start..tokens[after - 1].End];
        return flow.Row(fullSourceOverride: raw);
    }

    // The emitter passes the API name as a string in argument two. Do not scan
    // arbitrary string literals (particularly the payload of type_text).
    private static string? PolicyAction(IReadOnlyList<LuaToken> tokens, int i)
    {
        if (tokens[i].Text != "action_with_policy" || i + 2 >= tokens.Count || tokens[i + 1].Text != "("
            || i > 0 && tokens[i - 1].Text is "." or ":" or "function"
            || !ActionPolicyCodec.TryParseLuaTable(tokens, i + 2, tokens.Count, out int at, out _)
            || at + 2 >= tokens.Count || tokens[at].Text != "," || tokens[at + 2].Text != ","
            || !LuaSyntax.IsString(tokens[at + 1].Text)) return null;
        try { return StepField.Unquote(tokens[at + 1].Text); }
        catch (FormatException) { return null; }
    }

    internal static bool UsesResults(string source)
    {
        var tokens = LuaSyntax.Lex(source);
        return tokens.Any(t =>
            t.Text is "find_targets_v2" or "priority_target_v2" or "find_positions_v2" or "next_positions_v2"
            or "find_first_target_v2" or "find_relative_v2" or "drag_targets_v2" or "find_target_v2" or "ocr_v2" or "find_text_v2" or "find_color_v2" or "get_pixel_color_v2"
            or "capture_screen_v2" or "click_target_v2" or "move_to_target_v2" or "click_text_v2"
            or "wait_for_target_v2" or "wait_for_any_target_v2" or "wait_for_all_targets_v2"
            or "wait_until_target_disappear_v2" or "wait_for_text_v2" or "wait_until_text_disappear_v2"
            or "wait_color_change_v2" or "wait_screen_change_v2" or "wait_screen_stable_v2" or "read_progress_v2")
            || Enumerable.Range(0, tokens.Count).Any(i => PolicyAction(tokens, i) is
                "drag_targets_v2" or "click_text_v2" or "click_target_v2" or "move_to_target_v2");
    }

    internal static (bool NeedsModel, bool Export) OcrUsage(string source)
    {
        if (!source.Contains("ocr", StringComparison.Ordinal) && !source.Contains("_text", StringComparison.Ordinal)) return (false,false);
        var tokens = LuaSyntax.Lex(source);
        bool needsModel = false, export = false;
        for (int i = 0; i+1 < tokens.Count; i++)
        {
            if (PolicyAction(tokens, i) == "click_text_v2") { needsModel = true; continue; }
            if (tokens[i].Text is not ("ocr" or "ocr_v2" or "find_text" or "find_text_v2" or "click_text_v2" or "wait_for_text_v2" or "wait_until_text_disappear_v2")
                || tokens[i+1].Text != "(" || i > 0 && tokens[i-1].Text is "." or ":" or "function") continue;
            if (tokens[i].Text != "ocr" && tokens[i].Text != "ocr_v2") { needsModel = true; continue; }
            int nesting = 0, argument = 1, begin = i+2;
            bool defaultModel = true;
            for (int j = begin; j < tokens.Count; j++)
            {
                string t = tokens[j].Text;
                if (nesting == 0 && t is "," or ")")
                {
                    if (argument == 3) defaultModel = j == begin || j == begin+1 && tokens[begin].Text == "nil";
                    if (argument == 4 && j > begin && !(j == begin+1 && tokens[begin].Text is "false" or "nil")) export = true;
                    if (t == ")") { needsModel |= defaultModel; break; }
                    argument++; begin = j+1; continue;
                }
                if (t is "(" or "{" or "[") nesting++;
                if (t is ")" or "}" or "]") nesting--;
            }
            if (needsModel && export) break;
        }
        return (needsModel,export);
    }

    internal static (int Start, int End) BlockSpan(IReadOnlyList<ScriptStep> steps, int index)
    {
        if (index < 0 || index >= steps.Count) return (index, index);
        var f = steps[index].Flow;
        if (f?.Kind == FlowKind.WaitUntil && index > 0 && steps[index - 1].Flow is { Kind: FlowKind.WaitInit } init && init.PairId == f.Id)
        {
            int end = FlowValidator.FindMatchingClose(steps, index);
            return end >= index ? (index - 1, end) : (index, index);
        }
        if (f?.Kind is FlowKind.While or FlowKind.Repeat && index >= 2 &&
            steps[index - 1].Flow is { Kind: FlowKind.TimedLoopClock } clk && clk.PairId == f.Id &&
            steps[index - 2].Flow is { Kind: FlowKind.TimedLoopDo } tdo && tdo.PairId == f.Id)
        {
            int end = FlowValidator.FindMatchingClose(steps, index - 2);
            return end >= index ? (index - 2, end) : (index, index);
        }
        if (steps[index].Boundary && f is not { Kind: FlowKind.ElseIf or FlowKind.Else or FlowKind.SwitchCase or FlowKind.SwitchDefault or FlowKind.RepeatUntil }
            && steps[index].Source.TrimEnd() != "end" && !steps[index].Source.EndsWith("end", StringComparison.Ordinal))
        {
            int end = FlowValidator.FindMatchingClose(steps, index);
            if (end >= index) return (index, end);
        }
        return (index, index);
    }

    internal static (int Start, int End) BranchSpan(IReadOnlyList<ScriptStep> steps, int branchHeaderIndex)
    {
        int start = branchHeaderIndex;
        int depth = 0;
        for (int i = start + 1; i < steps.Count; i++)
        {
            if (steps[i].Boundary)
            {
                var first = LuaSyntax.Lex(steps[i].Source).FirstOrDefault().Text;
                if (first is "if" or "for" or "while" or "repeat" or "do" or "function" || (first == "local" && steps[i].Source.Contains("function", StringComparison.Ordinal)))
                    depth++;
                else if (first is "elseif" or "else" && depth == 0)
                    return (start, i - 1);
                else if (first is "end" or "until")
                {
                    if (depth == 0) return (start, i - 1);
                    depth--;
                }
            }
        }
        return (start, start);
    }

    internal static void CanDeleteRange(IReadOnlyList<ScriptStep> steps, int start, int end, IReadOnlyList<ScriptRow>? scripts = null)
    {
        var deletedLabelIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = start; i <= end && i < steps.Count; i++)
            if (steps[i].Flow?.Kind == FlowKind.Label && !string.IsNullOrEmpty(steps[i].Flow!.Id))
                deletedLabelIds.Add(steps[i].Flow!.Id);

        if (deletedLabelIds.Count > 0)
        {
            for (int i = 0; i < steps.Count; i++)
            {
                if (i >= start && i <= end) continue;
                if (steps[i].Flow is { Kind: FlowKind.Goto } g && g.TargetId != null && deletedLabelIds.Contains(g.TargetId))
                    throw new FormatException($"要删除的标签“{g.LabelName}”正被第 {i + 1} 步跳转引用，请先修改或删除该跳转步骤。");
            }
        }
    }

    internal static List<ScriptStep> DeleteRange(IReadOnlyList<ScriptStep> steps, int start, int end, IReadOnlyList<ScriptRow>? scripts = null)
    {
        var next = steps.ToList();
        if (next[start].Boundary && next[start].Flow?.Kind is FlowKind.ElseIf or FlowKind.Else or FlowKind.SwitchCase or FlowKind.SwitchDefault)
        {
            var (bStart, bEnd) = BranchSpan(next, start);
            start = bStart; end = bEnd;
        }
        CanDeleteRange(steps, start, end, scripts);
        if (next[start].Flow?.Kind is FlowKind.SwitchCase or FlowKind.SwitchDefault)
        {
            // Keep SwitchIfEnd only if another branch remains inside the Switch
            next.RemoveRange(start, end - start + 1);
            ReconcileSwitchBranches(next);
        }
        else
        {
            if (start == 0 && end + 1 < next.Count)
            {
                string p = next[end + 1].Prefix;
                if (p.StartsWith("\r\n", StringComparison.Ordinal)) next[end + 1] = next[end + 1] with { Prefix = p[2..] };
                else if (p.StartsWith('\n')) next[end + 1] = next[end + 1] with { Prefix = p[1..] };
            }
            next.RemoveRange(start, end - start + 1);
        }
        FlowValidator.Reconcile(next);
        FlowValidator.ValidateAll(next, scripts);
        return next;
    }

    private static void ReconcileSwitchBranches(List<ScriptStep> steps)
    {
        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i].Flow?.Kind != FlowKind.Switch) continue;
            string pid = steps[i].Flow!.Id;
            int close = FlowValidator.FindMatchingClose(steps, i);
            if (close <= i) continue;
            bool hasBranches = false;
            int ifEndIdx = -1;
            for (int k = i + 1; k < close; k++)
            {
                if (steps[k].Flow?.PairId == pid && steps[k].Flow?.Kind is FlowKind.SwitchCase or FlowKind.SwitchDefault) hasBranches = true;
                if (steps[k].Flow?.PairId == pid && steps[k].Flow?.Kind == FlowKind.SwitchIfEnd) ifEndIdx = k;
            }
            if (!hasBranches && ifEndIdx >= 0) steps.RemoveAt(ifEndIdx);
        }
    }

    internal static List<ScriptStep> DuplicateBlock(IReadOnlyList<ScriptStep> steps, int start, int end, IReadOnlyList<ScriptRow>? scripts = null)
    {
        var existingIds = steps.Where(s => s.Flow != null).Select(s => s.Flow!.Id).ToHashSet(StringComparer.Ordinal);
        var existingLabelNames = steps.Where(s => s.Flow?.Kind == FlowKind.Label && s.Flow.LabelName != null)
            .Select(s => s.Flow!.LabelName!).ToHashSet(StringComparer.Ordinal);

        var idMap = new Dictionary<string, string>(StringComparer.Ordinal);
        string MapId(string? oldId)
        {
            if (string.IsNullOrEmpty(oldId)) return "";
            if (!idMap.TryGetValue(oldId, out var fresh))
            {
                do { fresh = FlowStep.NewId(); } while (!existingIds.Add(fresh));
                idMap[oldId] = fresh;
            }
            return fresh;
        }

        // Map all internal IDs/PairIds/LoopIds defined inside the copied range first
        for (int i = start; i <= end; i++)
        {
            if (steps[i].Flow is { } f)
            {
                MapId(f.Id);
                if (!string.IsNullOrEmpty(f.LoopId) && steps[i].Boundary && f.Kind is FlowKind.For or FlowKind.While or FlowKind.Repeat or FlowKind.WaitWhile)
                    MapId(f.LoopId);
                if (!string.IsNullOrEmpty(f.PairId) && (f.Kind is FlowKind.Switch or FlowKind.WaitUntil || f.PairId == f.Id))
                    MapId(f.PairId);
            }
        }

        var labelNameMap = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = start; i <= end; i++)
        {
            if (steps[i].Flow is { Kind: FlowKind.Label } lbl && !string.IsNullOrEmpty(lbl.LabelName))
            {
                string baseName = lbl.LabelName!;
                string candidate = baseName + "_copy";
                for (int n = 2; !existingLabelNames.Add(candidate); n++) candidate = $"{baseName}_copy{n}";
                labelNameMap[lbl.Id] = candidate;
            }
        }

        var clones = new List<ScriptStep>(end - start + 1);
        for (int i = start; i <= end; i++)
        {
            var src = steps[i];
            if (src.Flow is not { } f)
            {
                clones.Add(src);
                continue;
            }
            string newId = idMap[f.Id];
            string? newPair = !string.IsNullOrEmpty(f.PairId) && idMap.TryGetValue(f.PairId, out var mp) ? mp : f.PairId;
            string? newLoop = !string.IsNullOrEmpty(f.LoopId) && idMap.TryGetValue(f.LoopId, out var ml) ? ml : f.LoopId;
            string? newTargetId = f.Kind == FlowKind.Goto && !string.IsNullOrEmpty(f.TargetId) && idMap.TryGetValue(f.TargetId, out var mt) ? mt : f.TargetId;
            string? newLabelName = f.Kind == FlowKind.Label && labelNameMap.TryGetValue(f.Id, out var nl) ? nl
                : f.Kind == FlowKind.Goto && !string.IsNullOrEmpty(f.TargetId) && labelNameMap.TryGetValue(f.TargetId, out var ng) ? ng
                : f.LabelName;

            var nf = f with { Id = newId, PairId = newPair, LoopId = newLoop, TargetId = newTargetId, LabelName = newLabelName, PlainSource = false };
            clones.Add(nf.Row(src, policy: src.Policy));
        }

        if (clones.Count > 0 && !clones[0].Prefix.Contains('\n'))
        {
            string nl = steps.Any(s => s.Prefix.Contains("\r\n", StringComparison.Ordinal) || s.Source.Contains("\r\n", StringComparison.Ordinal)) ? "\r\n" : "\n";
            string indent = new(' ', Math.Max(0, steps[start].Depth) * 2);
            clones[0] = clones[0] with { Prefix = nl + indent + clones[0].Prefix };
        }

        var next = steps.ToList();
        next.InsertRange(end + 1, clones);
        FlowValidator.Reconcile(next);
        FlowValidator.ValidateAll(next, scripts);
        return next;
    }

    internal static (List<ScriptStep> Steps, int NewIndex) MoveBlock(
        IReadOnlyList<ScriptStep> steps, int index, int direction, IReadOnlyList<ScriptRow>? scripts = null)
    {
        static bool IsBranchSlot(ScriptStep step, string token) =>
            step.Flow?.Kind is FlowKind.SwitchCase or FlowKind.SwitchDefault ||
            (step.Boundary && token is "elseif" or "else");

        static void CheckSibling(ScriptStep step, string token)
        {
            if (IsBranchSlot(step, token))
                throw new FormatException("不能将步骤直接跨越分支槽位线；如需跨分支或调整块顺序，请先移出块再重放。");
        }

        if (direction is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(direction));
        var row = steps[index];
        var toks = LuaSyntax.Lex(row.Source);
        string head = toks.Count > 0 ? toks[0].Text : "";
        if (row.Boundary && head is "end" or "until")
            throw new FormatException("不能单独移动块结束标记（请选中整块起始行进行移动）。");

        if (IsBranchSlot(row, head))
            throw new FormatException("分支槽位属于所属条件/Switch 结构，请移动整个外层块或编辑分支。");

        var (start, end) = BlockSpan(steps, index);
        var list = steps.ToList();
        var block = list.GetRange(start, end - start + 1);
        int insertAt;
        if (direction < 0)
        {
            if (start == 0) throw new FormatException("已经在脚本最顶部。");
            int prev = start - 1;
            // Skip backwards over invisible scaffolds belonging to sibling/enclosing frame
            while (prev > 0 && list[prev].IsScaffold && !list[prev].Boundary) prev--;
            if (list[prev].Boundary)
            {
                string pHead = LuaSyntax.Lex(list[prev].Source).FirstOrDefault().Text;
                CheckSibling(list[prev], pHead);
                if (pHead is "end" or "until")
                {
                    // Find matching opening header of that preceding block: move ABOVE that entire sibling block!
                    int sibStart = FindMatchingOpen(list, prev);
                    // Wait: if the previous row was closing an inner timed/wait wrapper, BlockSpan on sibStart expands WaitInit/TimedDo!
                    var (fullSibStart, _) = BlockSpan(list, sibStart);
                    insertAt = fullSibStart;
                }
                else
                {
                    // Moving step OUT above its enclosing container header (or TimedClock/SwitchEval right after container header)!
                    int targetHeader = prev;
                    if (list[targetHeader].Flow?.Kind is FlowKind.WaitWhile)
                    {
                        // Walk out past WaitClock & WaitUntil (& WaitInit)
                        targetHeader = Math.Max(0, targetHeader - 2);
                        var (ws, _) = BlockSpan(list, targetHeader);
                        targetHeader = ws;
                    }
                    else if (list[targetHeader].Flow?.Kind is FlowKind.While or FlowKind.Repeat && targetHeader >= 2 &&
                             list[targetHeader - 1].Flow?.Kind == FlowKind.TimedLoopClock)
                    {
                        var (ts, _) = BlockSpan(list, targetHeader);
                        targetHeader = ts;
                    }
                    insertAt = targetHeader;
                }
            }
            else
            {
                insertAt = prev;
            }
        }
        else
        {
            if (end >= list.Count - 1) throw new FormatException("已经在脚本最末尾。");
            int next = end + 1;
            while (next < list.Count - 1 && list[next].IsScaffold && !list[next].Boundary) next++;
            if (list[next].Boundary)
            {
                string nHead = LuaSyntax.Lex(list[next].Source).FirstOrDefault().Text;
                CheckSibling(list[next], nHead);
                if (nHead is "end" or "until")
                {
                    // Check if we're leaving WaitWhile -> jump past WaitEnd
                    int close = next;
                    if (close + 1 < list.Count && list[close].Flow?.Kind == FlowKind.WaitWhileEnd)
                    {
                        while (close < list.Count - 1 && !(list[close].Boundary && !list[close].IsScaffold)) close++;
                    }
                    else if (close + 1 < list.Count && list[close + 1].Flow?.Kind == FlowKind.TimedLoopEnd)
                    {
                        close++;
                    }
                    insertAt = close + 1;
                }
                else
                {
                    var (_, sibEnd) = BlockSpan(list, next);
                    insertAt = sibEnd + 1;
                }
            }
            else
            {
                insertAt = next + 1;
            }
        }

        // Perform atomic relocation of [start .. end] -> insertAt
        if (insertAt < start)
        {
            list.RemoveRange(start, block.Count);
            list.InsertRange(insertAt, block);
            NormalizeMoveBoundaryNewlines(list, insertAt, block.Count);
            FlowValidator.Reconcile(list);
            FlowValidator.ValidateAll(list, scripts);
            return (list, insertAt + (index - start));
        }
        else
        {
            int adjusted = insertAt - block.Count;
            list.RemoveRange(start, block.Count);
            list.InsertRange(adjusted, block);
            NormalizeMoveBoundaryNewlines(list, adjusted, block.Count);
            FlowValidator.Reconcile(list);
            FlowValidator.ValidateAll(list, scripts);
            return (list, adjusted + (index - start));
        }
    }

    private static void NormalizeMoveBoundaryNewlines(List<ScriptStep> list, int movedStart, int count)
    {
        if (list.Count == 0) return;
        string nl = list.Any(s => s.Prefix.Contains("\r\n", StringComparison.Ordinal) || s.Source.Contains("\r\n", StringComparison.Ordinal)) ? "\r\n" : "\n";
        // Remove only the separator at the new head. Additional blank lines and comments belong to the row.
        if (movedStart == 0)
        {
            string first = list[0].Prefix;
            int strip = first.StartsWith("\r\n", StringComparison.Ordinal) ? 2 : first.StartsWith('\n') ? 1 : 0;
            list[0] = list[0] with { Prefix = first[strip..] };
        }
        if (movedStart > 0 && !list[movedStart].Prefix.Contains('\n'))
            list[movedStart] = list[movedStart] with { Prefix = nl + list[movedStart].Prefix };
        int after = movedStart + count;
        if (after < list.Count && !list[after].Prefix.Contains('\n'))
            list[after] = list[after] with { Prefix = nl + list[after].Prefix };
    }

    private static int FindMatchingOpen(IReadOnlyList<ScriptStep> steps, int closeIndex)
    {
        int depth = 0;
        for (int i = closeIndex; i >= 0; i--)
        {
            if (!steps[i].Boundary) continue;
            var head = LuaSyntax.Lex(steps[i].Source).FirstOrDefault().Text;
            if (head is "end" or "until") depth++;
            else if (head is "if" or "for" or "while" or "repeat" or "do" or "function"
                || (head == "local" && steps[i].Source.Contains("function", StringComparison.Ordinal)))
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return closeIndex;
    }

    // WinUI normalizes CR/LF. Restore the original bytes outside the edited span.
    internal static string MergeEditorText(string original, string edited)
    {
        string old = original.ReplaceLineEndings("\n"), next = edited.ReplaceLineEndings("\n");
        if (old == next) return original;
        int left = 0, right = 0;
        while (left < Math.Min(old.Length, next.Length) && old[left] == next[left]) left++;
        while (right < Math.Min(old.Length, next.Length) - left && old[^(right+1)] == next[^(right+1)]) right++;
        int Offset(int count)
        {
            int pos = 0;
            while (count-- > 0 && pos < original.Length)
            {
                if (original[pos++] == '\r' && pos < original.Length && original[pos] == '\n') pos++;
            }
            return pos;
        }
        string nl = original.Contains("\r\n") ? "\r\n" : "\n";
        return original[..Offset(left)] + next[left..^right].ReplaceLineEndings(nl) + original[Offset(old.Length-right)..];
    }

    internal static string DetectNewline(IReadOnlyList<ScriptStep> list, string trailing)
        => list.Any(s => s.Prefix.Contains("\r\n", StringComparison.Ordinal) || s.Source.Contains("\r\n", StringComparison.Ordinal))
           || trailing.Contains("\r\n", StringComparison.Ordinal)
            ? "\r\n"
            : "\n";

    internal static int InsertSteps(
        List<ScriptStep> list,
        ref string candidateTrailing,
        int rawAt,
        int depth,
        IReadOnlyList<ScriptStep> items)
    {
        if (items.Count == 0) return Math.Clamp(rawAt, 0, list.Count);
        int at = Math.Clamp(rawAt, 0, list.Count);
        string nl = DetectNewline(list, candidateTrailing);
        string indent = new(' ', Math.Max(0, depth) * 2);
        string firstPrefix;

        if (at < list.Count)
        {
            string orig = list[at].Prefix;
            int split = orig.LastIndexOf('\n') + 1;
            if (split > 0 && string.IsNullOrWhiteSpace(orig[split..]))
            {
                firstPrefix = orig[..split] + indent;
                list[at] = list[at] with { Prefix = nl + orig[split..] };
            }
            else
            {
                firstPrefix = at == 0 ? "" : nl + indent;
                list[at] = list[at] with { Prefix = nl + orig };
            }
        }
        else if (string.IsNullOrWhiteSpace(candidateTrailing))
        {
            firstPrefix = at == 0 ? "" : nl + indent;
        }
        else
        {
            firstPrefix = candidateTrailing + nl + indent;
            candidateTrailing = "";
        }

        for (int k = 0; k < items.Count; k++)
        {
            var item = items[k];
            if (k == 0)
                item = item with { Prefix = firstPrefix };
            else if (nl == "\r\n" && item.Prefix.Contains('\n') && !item.Prefix.Contains("\r\n", StringComparison.Ordinal))
                item = item with { Prefix = item.Prefix.Replace("\n", "\r\n", StringComparison.Ordinal) };
            list.Insert(at + k, item);
        }
        return at;
    }

    internal static List<ScriptStep> BuildWhileOrRepeatSequence(FlowStep head, int depth, List<ScriptStep> body, string nl = "\n")
    {
        var list = new List<ScriptStep>();
        string ind = new(' ', depth * 2);
        bool timed = head.TimeoutMs is > 0;
        int loopDepth = timed ? depth + 1 : depth;
        string lInd = new(' ', loopDepth * 2);
        string bInd = lInd + "  ";

        if (timed)
        {
            list.Add(new FlowStep { Kind = FlowKind.TimedLoopDo, Id = FlowStep.NewId(), PairId = head.Id }.Row() with { Depth = depth });
            list.Add(new FlowStep { Kind = FlowKind.TimedLoopClock, Id = FlowStep.NewId(), PairId = head.Id, TimeoutMs = head.TimeoutMs }.Row() with { Depth = loopDepth, Prefix = nl + lInd });
        }

        list.Add(head.Row() with { Depth = loopDepth, Prefix = timed ? nl + lInd : "" });
        foreach (var s in body) list.Add(s);

        if (head.IntervalMs is > 0)
        {
            list.Add(new FlowStep
            {
                Kind = FlowKind.TimedLoopWait, Id = FlowStep.NewId(), PairId = head.Id, LoopId = head.LoopId,
                Condition = head.Condition, IntervalMs = head.IntervalMs, LoopNegateWait = head.Kind == FlowKind.Repeat
            }.Row() with { Depth = loopDepth + 1, Prefix = nl + bInd });
        }

        if (head.Kind == FlowKind.Repeat)
        {
            list.Add(new FlowStep
            {
                Kind = FlowKind.RepeatUntil, Id = FlowStep.NewId(), PairId = head.Id, LoopId = head.LoopId,
                Condition = head.Condition, TimeoutMs = head.TimeoutMs
            }.Row() with { Depth = loopDepth, Prefix = nl + lInd });
        }
        else
        {
            list.Add(new ScriptStep(null, [], "end") { Label = "结束循环", Boundary = true, Depth = loopDepth, Prefix = nl + lInd });
        }

        if (timed)
            list.Add(new FlowStep { Kind = FlowKind.TimedLoopEnd, Id = FlowStep.NewId(), PairId = head.Id }.Row() with { Depth = depth, Prefix = nl + ind });

        return list;
    }

    internal static List<ScriptStep> BuildWaitUntilSequence(FlowStep wu, int depth, List<ScriptStep> body, string nl = "\n")
    {
        var list = new List<ScriptStep>();
        string ind = new(' ', depth * 2);
        string ind1 = ind + "  ";
        string ind2 = ind1 + "  ";
        if (!string.IsNullOrEmpty(wu.ResultVar) && !wu.ResultAssign)
        {
            list.Add(new FlowStep { Kind = FlowKind.WaitInit, Id = FlowStep.NewId(), PairId = wu.Id, ResultVar = wu.ResultVar }
                .Row() with { Depth = depth });
        }
        list.Add(wu.Row() with { Depth = depth, Prefix = list.Count > 0 ? nl + ind : "" });
        list.Add(new FlowStep { Kind = FlowKind.WaitClock, Id = FlowStep.NewId(), PairId = wu.Id }.Row() with { Depth = depth + 1, Prefix = nl + ind1 });
        list.Add(new FlowStep { Kind = FlowKind.WaitWhile, Id = FlowStep.NewId(), PairId = wu.Id, LoopId = wu.Id, Condition = wu.Condition, TimeoutMs = wu.TimeoutMs }.Row() with { Depth = depth + 1, Prefix = nl + ind1 });
        list.Add(new FlowStep { Kind = FlowKind.WaitAttempt, Id = FlowStep.NewId(), PairId = wu.Id }.Row() with { Depth = depth + 2, Prefix = nl + ind2 });
        foreach (var s in body) list.Add(s);
        if (wu.IntervalMs is > 0)
            list.Add(new FlowStep { Kind = FlowKind.WaitPacing, Id = FlowStep.NewId(), PairId = wu.Id, Condition = wu.Condition, IntervalMs = wu.IntervalMs }.Row() with { Depth = depth + 2, Prefix = nl + ind2 });
        list.Add(new FlowStep { Kind = FlowKind.WaitWhileEnd, Id = FlowStep.NewId(), PairId = wu.Id }.Row() with { Depth = depth + 1, Prefix = nl + ind1 });
        if (!string.IsNullOrEmpty(wu.ResultVar))
            list.Add(new FlowStep { Kind = FlowKind.WaitResultSet, Id = FlowStep.NewId(), PairId = wu.Id, ResultVar = wu.ResultVar, Condition = wu.Condition }.Row() with { Depth = depth + 1, Prefix = nl + ind1 });
        if (wu.OnTimeout == "stop")
            list.Add(new FlowStep { Kind = FlowKind.WaitTimeoutStop, Id = FlowStep.NewId(), PairId = wu.Id, Condition = wu.Condition, TimeoutReason = wu.TimeoutReason }.Row() with { Depth = depth + 1, Prefix = nl + ind1 });
        list.Add(new ScriptStep(null, [], "end") { Label = "结束等待", Boundary = true, Depth = depth, Prefix = nl + ind });
        return list;
    }

    internal static int RebuildWaitUntilBlock(List<ScriptStep> copy, int editIndex, FlowStep prior, FlowStep wu, string nl = "\n")
    {
        var (bs, be) = BlockSpan(copy, editIndex);
        string pid = prior.PairId ?? prior.Id;
        int whileStart = copy.FindIndex(bs, be - bs + 1, s => s.Flow?.Kind == FlowKind.WaitWhile && s.Flow.PairId == pid);
        int attemptIdx = copy.FindIndex(bs, be - bs + 1, s => s.Flow?.Kind == FlowKind.WaitAttempt && s.Flow.PairId == pid);
        int whileEndIdx = copy.FindIndex(bs, be - bs + 1, s => s.Flow?.Kind == FlowKind.WaitWhileEnd && s.Flow.PairId == pid);
        if (whileStart < bs || attemptIdx <= whileStart || whileEndIdx <= attemptIdx ||
            FlowValidator.FindMatchingClose(copy, whileStart) != whileEndIdx)
            throw new FormatException("等待块内部边界不明确，为避免破坏嵌套结构已取消重建，请在 Lua 模式编辑。");

        int userEnd = whileEndIdx - 1;
        if (userEnd > attemptIdx && copy[userEnd].Flow?.Kind == FlowKind.WaitPacing && copy[userEnd].Flow?.PairId == pid)
            userEnd--;
        // Keep the body, including its tail label, verbatim. Only the known
        // scaffold for this pair can be replaced. A hand-edited gap is unsafe.
        var userBody = copy.GetRange(attemptIdx + 1, userEnd - attemptIdx);
        int d = copy[bs].Depth;
        var expected = BuildWaitUntilSequence(prior, d, userBody, nl);
        var old = copy.GetRange(bs, be - bs + 1);
        if (old.Count != expected.Count || old.Where((s, i) =>
                s.Flow?.Kind != expected[i].Flow?.Kind ||
                s.Flow?.PairId != expected[i].Flow?.PairId ||
                (s.Flow == null && s.Source != expected[i].Source)).Any())
            throw new FormatException("等待块结构已被手动修改，请在 Lua 模式核对。");
        var rebuilt = BuildWaitUntilSequence(wu, d, userBody, nl);
        for (int i = 0; i < old.Count - 1; i++)
        {
            if (i > attemptIdx - bs && i <= userEnd - bs) continue;
            var before = old[i];
            int target = rebuilt.FindIndex(s => s.Flow?.Kind == before.Flow!.Kind && s.Flow?.PairId == pid);
            if (target < 0)
            {
                if (i != 0 && !string.IsNullOrWhiteSpace(before.Prefix))
                    throw new FormatException("待删除的等待步骤带有注释或分隔符，请先在 Lua 中调整。");
                continue;
            }
            if (i > 0 && target == 0 && !string.IsNullOrWhiteSpace(before.Prefix))
                throw new FormatException("等待头带有独立注释，请在 Lua 中调整。");
            var updated = rebuilt[target].Flow! with { Id = before.Flow!.Id };
            rebuilt[target] = updated.Row(rebuilt[target]) with
            {
                Prefix = i == 0 && target != 0 ? rebuilt[target].Prefix : before.Prefix
            };
        }
        rebuilt[0] = rebuilt[0] with { Prefix = old[0].Prefix };
        rebuilt[^1] = old[^1];
        copy.RemoveRange(bs, old.Count);
        copy.InsertRange(bs, rebuilt);
        return bs + rebuilt.TakeWhile(s => s.IsScaffold).Count();
    }

    internal static int RebuildTimedLoopBlock(List<ScriptStep> copy, int editIndex, FlowStep prior, FlowStep headFlow, string nl = "\n")
    {
        var (bs, be) = BlockSpan(copy, editIndex);
        int headerIdx = editIndex;
        int closeIdx = FlowValidator.FindMatchingClose(copy, headerIdx);
        if (closeIdx <= headerIdx)
            throw new FormatException("循环块边界不明确，为避免破坏结构已取消重建。");
        int bodyStart = headerIdx + 1;
        int bodyEnd = closeIdx - 1;
        string pid = prior.PairId ?? prior.Id;
        bool timed = prior.TimeoutMs is > 0, nextTimed = headFlow.TimeoutMs is > 0;
        bool paced = prior.IntervalMs is > 0;
        if (headerIdx - bs != (timed ? 2 : 0) || be - closeIdx != (timed ? 1 : 0) ||
            (timed && copy[be].Flow != null && (copy[be].Flow?.Kind != FlowKind.TimedLoopEnd || copy[be].Flow?.PairId != pid)) ||
            (prior.Kind == FlowKind.Repeat && (copy[closeIdx].Flow?.Kind != FlowKind.RepeatUntil || copy[closeIdx].Flow?.PairId != pid)) ||
            (paced && (bodyEnd < bodyStart || copy[bodyEnd].Flow?.Kind != FlowKind.TimedLoopWait || copy[bodyEnd].Flow?.PairId != pid)))
            throw new FormatException("循环计时或退出步骤已被手动修改，请先在 Lua 中核对。");
        if (paced) bodyEnd--;
        // A ContinueAnchor belongs to the body. Rebuilding just the pacing and clock must not discard its ID or comments.
        var userBody = copy.GetRange(bodyStart, bodyEnd - bodyStart + 1);
        var rebuilt = BuildWhileOrRepeatSequence(headFlow, copy[bs].Depth, userBody, nl);
        int nextHead = nextTimed ? 2 : 0;
        int nextClose = rebuilt.Count - (nextTimed ? 2 : 1);
        void Keep(int from, int to)
        {
            var old = copy[from];
            if (to < 0)
            {
                if (from != bs && !string.IsNullOrWhiteSpace(old.Prefix))
                    throw new FormatException("要移除的计时行带有注释或分隔符，请先在 Lua 中调整。");
                return;
            }
            if (from != bs && to == 0 && !string.IsNullOrWhiteSpace(old.Prefix))
                throw new FormatException("循环头带有独立注释，请先在 Lua 中调整。");
            if (old.Flow == null) rebuilt[to] = old;
            else
            {
                var updated = rebuilt[to].Flow! with { Id = old.Flow.Id };
                rebuilt[to] = updated.Row(rebuilt[to]) with { Prefix = from == bs && to > 0 ? rebuilt[to].Prefix : old.Prefix };
            }
        }
        if (timed)
        {
            Keep(bs, nextTimed ? 0 : -1);
            Keep(bs + 1, nextTimed ? 1 : -1);
            Keep(be, nextTimed ? rebuilt.Count - 1 : -1);
        }
        Keep(headerIdx, nextHead);
        Keep(closeIdx, nextClose);
        if (paced) Keep(closeIdx - 1, headFlow.IntervalMs is > 0 ? nextClose - 1 : -1);
        rebuilt[0] = rebuilt[0] with { Prefix = copy[bs].Prefix };
        copy.RemoveRange(bs, be - bs + 1);
        copy.InsertRange(bs, rebuilt);
        return bs + rebuilt.TakeWhile(s => s.IsScaffold).Count();
    }
}
