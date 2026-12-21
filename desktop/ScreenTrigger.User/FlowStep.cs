using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ScreenTrigger.User;

internal enum FlowKind
{
    If, ElseIf, Else,
    Switch, SwitchEval, SwitchCase, SwitchDefault, SwitchIfEnd,
    For, While, Repeat, RepeatUntil, WaitUntil,
    TimedLoopDo, TimedLoopClock, TimedLoopWait, TimedLoopEnd,
    WaitInit, WaitClock, WaitWhile, WaitAttempt, WaitPacing, WaitWhileEnd, WaitResultSet, WaitTimeoutStop,
    ContinueAnchor,
    Break, Continue, StopScript, ReturnValue,
    Label, Goto, CallScript,
    Hotkey, FindText, ClickText, WaitTarget, WaitText, VisualAssert, WaitColor, WaitChange, WaitStable, Progress, Automation
}

internal sealed record FlowRegion(int X, int Y, int Width, int Height)
{
    internal void Validate()
    {
        if (Width < 10 || Height < 10)
            throw new FormatException("识别区域宽高至少为 10 个物理像素。");
    }

    internal string ToLua()
    {
        Validate();
        return string.Create(CultureInfo.InvariantCulture, $"{{x={X},y={Y},width={Width},height={Height}}}");
    }

    internal string Describe() => $"{X},{Y} ({Width}×{Height})";
}

internal sealed record ConditionClause(
    string Op,
    string LeftPath,
    string RightType = "数值",
    string Right = "",
    bool Negated = false,
    bool LeftAllowCustom = false,
    bool RightAllowCustom = false)
{
    internal bool Binary => VariableStep.BinaryOps.Contains(Op);

    internal string ToLua()
    {
        if (string.IsNullOrWhiteSpace(LeftPath))
            throw new FormatException("条件左值不能为空。");
        string left = VariableStep.Access(LeftPath, allowCustomFields: LeftAllowCustom);
        string? right = Binary
            ? (RightType == "引用字段"
                ? VariableStep.Access(Right, allowCustomFields: RightAllowCustom)
                : VariableStep.FormatLiteral(RightType, Right))
            : null;
        string core = VariableStep.CompareLua(Op, left, right);
        return Negated ? $"(not ({core}))" : core;
    }

    internal string Describe()
    {
        string core = Binary ? $"{LeftPath} {Op} {(RightType == "引用字段" ? Right : RightType == "文本" ? $"\"{Right}\"" : Right)}"
                             : $"{LeftPath} {Op}";
        return Negated ? $"非 ({core})" : core;
    }
}

internal sealed record ConditionExpr(
    string Combine,
    IReadOnlyList<ConditionClause> Clauses,
    bool Negated = false)
{
    internal string ToLua()
    {
        if (Combine is not ("and" or "or"))
            throw new FormatException("条件组合方式必须为 and 或 or。");
        if (Clauses is null || Clauses.Count == 0)
            throw new FormatException("条件至少需要一条子规则。");
        string joined = string.Join($" {Combine} ", Clauses.Select(c => c.ToLua()));
        string wrapped = Clauses.Count > 1 ? $"({joined})" : joined;
        return Negated ? $"(not {wrapped})" : wrapped;
    }

    internal string Describe()
    {
        if (Clauses == null || Clauses.Count == 0) return "未配置条件";
        string sep = Combine == "or" ? " 或 " : " 且 ";
        string core = string.Join(sep, Clauses.Select(c => c.Describe()));
        return Negated ? $"取反 ({core})" : core;
    }
}

internal sealed record CallArgSpec(string ParamType, string Mode, string Value)
{
    // Mode: "literal" | "var" | "default"
    internal string ToLua(bool allowCustomVar = false)
    {
        if (Mode == "default")
            throw new InvalidOperationException("默认值参数不应直接生成 Lua。");
        if (Mode == "var")
            return VariableStep.Access(Value, allowCustomFields: allowCustomVar);
        return ParamType switch
        {
            "string" => VariableStep.Quote(Value),
            "number" => VariableStep.FormatLiteral("数值", Value),
            "boolean" => VariableStep.FormatLiteral("布尔", Value),
            "object" => JsonToLuaObject(Value),
            "array" => JsonToLuaArray(Value),
            _ => throw new FormatException($"不支持的参数类型 {ParamType}。")
        };
    }

    private static string JsonToLuaObject(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new FormatException("对象参数必须是合法 JSON 对象（如 {\"k\":1}）。");
            return ElementToLua(doc.RootElement);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"对象参数 JSON 无效：{ex.Message}", ex);
        }
    }

    private static string JsonToLuaArray(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new FormatException("数组参数必须是合法 JSON 数组（如 [1,2]）。");
            return ElementToLua(doc.RootElement);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"数组参数 JSON 无效：{ex.Message}", ex);
        }
    }

    private static string ElementToLua(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => "json_null",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Number => el.GetDouble() is var d && double.IsFinite(d)
            ? d.ToString("R", CultureInfo.InvariantCulture)
            : throw new FormatException("数值参数必须是有限数字。"),
        JsonValueKind.String => VariableStep.Quote(el.GetString() ?? ""),
        JsonValueKind.Array => "json_array({" + string.Join(", ", el.EnumerateArray().Select(ElementToLua)) + "})",
        JsonValueKind.Object => "{" + string.Join(", ", el.EnumerateObject().Select(p => $"[{VariableStep.Quote(p.Name)}]={ElementToLua(p.Value)}")) + "}",
        _ => throw new FormatException("参数包含不支持的 JSON 类型。")
    };
}

internal sealed record FlowStep
{
    internal const string MarkerPrefix = "--[[ScreenTrigger.flow:";
    internal static readonly Regex TrailingPrefixMarker = new(
        @"--\[\[ScreenTrigger\.flow:([A-Za-z0-9+/=]+)\]\] ?\z",
        RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public FlowKind Kind { get; init; }
    public string Id { get; init; } = "";
    public string? PairId { get; init; }

    // Branches / Loops / Conditions
    public ConditionExpr? Condition { get; init; }
    public string? LoopId { get; init; }
    public string? CountMode { get; init; }       // literal | variable | list (ResultVar is the item)
    public string? CountLiteral { get; init; }
    public string? CountVar { get; init; }
    public bool CountAllowCustom { get; init; }
    public string? IndexVar { get; init; }
    public int? IntervalMs { get; init; }
    public int? TimeoutMs { get; init; }
    public string? OnTimeout { get; init; }       // "continue" | "stop" | "branch"
    public string? TimeoutReason { get; init; }
    public bool LoopNegateWait { get; init; }     // For TimedLoopWait (false for while, true for repeat)
    public string? ResultVar { get; init; }
    public bool ResultAssign { get; init; }

    // Switch
    public string? SwitchSourceMode { get; init; } // "var" | "target" | "text"
    public string? SwitchVar { get; init; }
    public bool SwitchVarAllowCustom { get; init; }
    public string? SwitchQueryInput { get; init; }
    public string? SwitchMatchMode { get; init; }
    public string? CaseType { get; init; }         // "文本" | "数值" | "布尔"
    public string? CaseValue { get; init; }
    public bool IsFirstBranch { get; init; }

    // Exit / Label / Goto
    public string? StopReason { get; init; }
    public string? ReturnMode { get; init; }       // "void" | "var" | "数值" | "文本" | "布尔" | "空数组"
    public string? ReturnValue { get; init; }
    public bool ReturnAllowCustom { get; init; }
    public string? LabelName { get; init; }
    public string? TargetId { get; init; }

    // CallScript
    public string? ScriptId { get; init; }
    public string? ScriptName { get; init; }
    public Dictionary<string, CallArgSpec>? CallArgs { get; init; }
    public Dictionary<string, bool>? CallArgCustomVars { get; init; }

    // Hotkey / OCR / Wait / Assert
    public string[]? Keys { get; init; }
    public string? TextQuery { get; init; }
    public string? MatchMode { get; init; }        // "exact" | "contains" | "fuzzy"
    public FlowRegion? Region { get; init; }
    public double? MinConfidence { get; init; }
    public int? MatchIndex { get; init; }
    public string? Granularity { get; init; }
    public string? Button { get; init; }
    public int? Clicks { get; init; }
    public int? OffsetX { get; init; }
    public int? OffsetY { get; init; }
    public string? WaitMode { get; init; }         // "appear" | "disappear"
    public string? TargetIdInput { get; init; }
    public double? TimeoutSec { get; init; }
    public double? IntervalSec { get; init; }
    public AutomationOptions? Automation { get; init; }
    public SamplingOptions? Sampling { get; init; }
    public string? AssertMode { get; init; }       // "saved" | "target" | "text"
    public string? AssertExpect { get; init; }     // "found" | "missing" | "min_confidence"
    public string? Message { get; init; }

    [JsonIgnore]
    internal bool PlainSource { get; init; }

    internal bool IsScaffold => Kind is
        FlowKind.SwitchEval or FlowKind.SwitchIfEnd or
        FlowKind.TimedLoopDo or FlowKind.TimedLoopClock or FlowKind.TimedLoopWait or FlowKind.TimedLoopEnd or
        FlowKind.WaitInit or FlowKind.WaitClock or FlowKind.WaitWhile or FlowKind.WaitAttempt or
        FlowKind.WaitPacing or FlowKind.WaitWhileEnd or FlowKind.WaitResultSet or FlowKind.WaitTimeoutStop or
        FlowKind.ContinueAnchor;

    internal bool OpensContainer => Kind is
        FlowKind.If or FlowKind.Switch or FlowKind.For or FlowKind.While or FlowKind.Repeat or FlowKind.WaitUntil
        or FlowKind.TimedLoopDo or FlowKind.WaitWhile;

    internal bool OpensBranch => Kind is
        FlowKind.ElseIf or FlowKind.Else or FlowKind.SwitchCase or FlowKind.SwitchDefault;

    internal static string NewId() => Guid.NewGuid().ToString("N")[..12];

    internal static bool IsValidLuaVarName(string? name) => !string.IsNullOrEmpty(name) && LuaSyntax.Identifier(name);

    internal static bool IsPlainLuaVarAssign(FlowKind kind) => kind is
        FlowKind.CallScript or FlowKind.FindText or FlowKind.ClickText or FlowKind.WaitTarget or FlowKind.WaitText
        or FlowKind.WaitColor or FlowKind.WaitChange or FlowKind.WaitStable or FlowKind.Progress or FlowKind.Automation;

    internal static string EffectiveResultType(FlowKind kind) => kind switch
    {
        FlowKind.CallScript => "任意",
        FlowKind.WaitUntil or FlowKind.FindText or FlowKind.ClickText or FlowKind.WaitTarget or FlowKind.WaitText
        or FlowKind.WaitColor or FlowKind.WaitChange or FlowKind.WaitStable or FlowKind.Progress or FlowKind.Automation => "result",
        FlowKind.For => "数值",
        _ => ""
    };

    internal (string Name, string Type, bool Assign)? DeclaredResultVar()
    {
        if (Kind == FlowKind.For && IsValidLuaVarName(IndexVar))
            return (IndexVar!, "数值", false);
        if (Kind == FlowKind.WaitInit && IsValidLuaVarName(ResultVar))
            return (ResultVar!, "result", false);
        if (IsPlainLuaVarAssign(Kind) && IsValidLuaVarName(ResultVar))
            return (ResultVar!, EffectiveResultType(Kind), ResultAssign);
        return null;
    }

    internal string Title => Kind switch
    {
        FlowKind.If => $"如果 · {Condition?.Describe() ?? "未配置条件"}",
        FlowKind.ElseIf => $"否则如果 · {Condition?.Describe() ?? "未配置条件"}",
        FlowKind.Else => "否则",
        FlowKind.Switch => $"多分支 Switch · {DescribeSwitchSource()}",
        FlowKind.SwitchCase => $"分支 Case · {DescribeCaseLiteral()}",
        FlowKind.SwitchDefault => "默认分支 Default",
        FlowKind.For when CountMode == "list" => $"遍历 {CountVar} · {IndexVar}, {ResultVar}",
        FlowKind.For => $"定次循环 · {DescribeFor()}",
        FlowKind.While => $"条件循环 (While) · {Condition?.Describe() ?? ""}{FormatTimingTag()}",
        FlowKind.Repeat => $"后测循环 (Repeat){FormatTimingTag()}",
        FlowKind.RepeatUntil => $"直到满足 · {Condition?.Describe() ?? ""}" + (TimeoutMs is > 0 ? $" (或超时 {TimeoutMs}ms)" : ""),
        FlowKind.WaitUntil => $"等待满足再向下 · {Condition?.Describe() ?? ""}{FormatTimingTag()}",
        FlowKind.Break => "跳出循环 (break)",
        FlowKind.Continue => "跳过本次循环 (continue)",
        FlowKind.StopScript => $"主动结束脚本 · {(string.IsNullOrEmpty(StopReason) ? "script_requested" : StopReason)}",
        FlowKind.ReturnValue => $"返回调用结果 · {DescribeReturn()}",
        FlowKind.Label => $"标签 ::{LabelName}::",
        FlowKind.Goto => $"跳转到 ::{LabelName}::",
        FlowKind.CallScript => DescribeCallScript(),
        FlowKind.Hotkey => Keys is { Length: > 0 } ? $"组合快捷键 · {string.Join(" + ", Keys)}" : "组合快捷键",
        FlowKind.FindText => $"OCR 文字定位 · \"{TextQuery}\"" + (IsValidLuaVarName(ResultVar) ? $" → {ResultVar}" : ""),
        FlowKind.ClickText => $"OCR 文字点击 · \"{TextQuery}\" ({Button ?? "left"})" + (IsValidLuaVarName(ResultVar) ? $" → {ResultVar}" : ""),
        FlowKind.WaitTarget => $"{(WaitMode == "disappear" ? "等待目标消失" : "等待目标出现")} · {TargetIdInput}" + (IsValidLuaVarName(ResultVar) ? $" → {ResultVar}" : ""),
        FlowKind.WaitText => $"{(WaitMode == "disappear" ? "等待文字消失" : "等待文字出现")} · \"{TextQuery}\"" + (IsValidLuaVarName(ResultVar) ? $" → {ResultVar}" : ""),
        FlowKind.Automation => Automation?.Title + (ResultVar == null ? "" : $" · {ResultVar}"),
        FlowKind.WaitColor or FlowKind.WaitChange or FlowKind.WaitStable or FlowKind.Progress =>
            $"{SamplingOptions.Title(Kind)} · {ResultVar}" + (Kind == FlowKind.Progress ? ".data.progress_percent (%)" : ""),
        FlowKind.VisualAssert => $"视觉断言 · {DescribeAssert()}",
        _ => Kind.ToString()
    };

    private string DescribeSwitchSource() => SwitchSourceMode switch
    {
        "target" => $"目标结果({SwitchQueryInput})",
        "text" => $"OCR结果(\"{SwitchQueryInput}\")",
        _ => SwitchVar ?? ""
    };

    private string DescribeCaseLiteral() => CaseType == "文本" ? $"\"{CaseValue}\"" : (CaseValue ?? "");

    private string DescribeFor()
    {
        string count = CountMode == "variable" ? (CountVar ?? "") : (CountLiteral ?? "1");
        string idx = IsValidLuaVarName(IndexVar) ? $", 索引 {IndexVar}" : "";
        return $"{count} 次{idx}";
    }

    private string FormatTimingTag()
    {
        List<string> parts = [];
        if (IntervalMs is > 0) parts.Add($"间隔 {IntervalMs}ms");
        if (TimeoutMs is > 0) parts.Add($"超时 {TimeoutMs}ms");
        return parts.Count > 0 ? " [" + string.Join(", ", parts) + "]" : "";
    }

    private string DescribeReturn() => ReturnMode switch
    {
        null or "void" => "无返回值",
        "var" => ReturnValue ?? "",
        "空数组" => "[]",
        "文本" => $"\"{ReturnValue}\"",
        _ => ReturnValue ?? ""
    };

    private string DescribeCallScript()
    {
        string target = string.IsNullOrWhiteSpace(ScriptName) ? (ScriptId ?? "") : ScriptName!;
        string res = IsValidLuaVarName(ResultVar) ? $" → {ResultVar}" : "";
        return $"调用子脚本 · {target}{res}";
    }

    private string DescribeAssert() => AssertMode switch
    {
        "target" => $"{TargetIdInput} ({AssertExpectText()})",
        "text" => $"\"{TextQuery}\" ({AssertExpectText()})",
        _ => Condition?.Describe() ?? "saved"
    };

    private string AssertExpectText() => AssertExpect switch
    {
        "missing" => "期望缺失",
        "min_confidence" => $"置信度≥{MinConfidence?.ToString("0.##", CultureInfo.InvariantCulture) ?? "0.8"}",
        _ => "期望存在"
    };

    internal string Source(ActionPolicySpec? policy = null)
    {
        string body = RenderBody(policy);
        if (Kind == FlowKind.Hotkey && (policy is null or { IsAllInherit: true }) && !NeedsHotkeyMarker())
            return body;
        string b64 = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(this, JsonOpts));
        string marker = $"{MarkerPrefix}{b64}]] ";

        if (Kind == FlowKind.FindText ||
            (IsPlainLuaVarAssign(Kind) && Kind != FlowKind.CallScript && IsValidLuaVarName(ResultVar)))
        {
            int eq = body.IndexOf(" = ", StringComparison.Ordinal);
            if (eq >= 0) return body[..(eq + 3)] + marker + body[(eq + 3)..];
        }
        if (Kind == FlowKind.CallScript && IsValidLuaVarName(ResultVar))
        {
            int eq = body.IndexOf(" = ", StringComparison.Ordinal);
            if (eq >= 0) return body[..(eq + 3)] + marker + body[(eq + 3)..];
        }
        return marker + body;
    }

    private bool NeedsHotkeyMarker() => !PlainSource && !string.IsNullOrEmpty(Id);

    internal string RenderBody(ActionPolicySpec? policy = null) => Kind switch
    {
        FlowKind.Automation => BindOptionalResult((Automation ?? throw new FormatException("缺少动作参数。")).Render(this)),
        FlowKind.If => $"if ({Need(Condition).ToLua()}) then",
        FlowKind.ElseIf => $"elseif ({Need(Condition).ToLua()}) then",
        FlowKind.Else => "else",

        FlowKind.Switch => "do",
        FlowKind.SwitchEval => $"local __st_sw_{NeedStr(PairId)} = {RenderSwitchExpr()}",
        FlowKind.SwitchCase => $"{(IsFirstBranch ? "if" : "elseif")} __st_sw_{NeedStr(PairId)} == {FormatCaseLiteral()} then",
        FlowKind.SwitchDefault => IsFirstBranch ? "if true then" : "else",
        FlowKind.SwitchIfEnd => "end",

        FlowKind.For => RenderFor(),
        FlowKind.While => TimeoutMs is > 0
            ? $"while ({Need(Condition).ToLua()}) and (get_time() < __st_dl_{LoopOrPairId()}) do"
            : $"while ({Need(Condition).ToLua()}) do",
        FlowKind.Repeat => "repeat",
        FlowKind.RepeatUntil => TimeoutMs is > 0
            ? $"until ({Need(Condition).ToLua()}) or (get_time() >= __st_dl_{LoopOrPairId()})"
            : $"until ({Need(Condition).ToLua()})",
        FlowKind.WaitUntil => "do",

        FlowKind.TimedLoopDo => "do",
        FlowKind.TimedLoopClock => $"local __st_dl_{NeedStr(PairId)} = get_time() + {MsToLuaSec(TimeoutMs ?? 0)}",
        FlowKind.TimedLoopWait => LoopNegateWait
            ? $"if not ({Need(Condition).ToLua()}) then wait({MsToLuaSec(IntervalMs ?? 0)}) end"
            : $"if ({Need(Condition).ToLua()}) then wait({MsToLuaSec(IntervalMs ?? 0)}) end",
        FlowKind.TimedLoopEnd => "end",

        FlowKind.WaitInit => $"local {NeedIdent(ResultVar)} = {{condition_met=false,found=false,elapsed_ms=0,attempts=0}}",
        FlowKind.WaitClock => $"local __st_t0_{NeedStr(PairId)}, __st_tries_{NeedStr(PairId)} = get_time(), 0",
        FlowKind.WaitWhile => TimeoutMs is > 0
            ? $"while not ({Need(Condition).ToLua()}) and (get_time() - __st_t0_{NeedStr(PairId)} < {MsToLuaSec(TimeoutMs.Value)}) do"
            : $"while not ({Need(Condition).ToLua()}) do",
        FlowKind.WaitAttempt => $"__st_tries_{NeedStr(PairId)} = __st_tries_{NeedStr(PairId)} + 1",
        FlowKind.WaitPacing => $"if not ({Need(Condition).ToLua()}) then wait({MsToLuaSec(IntervalMs ?? 0)}) end",
        FlowKind.WaitWhileEnd => "end",
        FlowKind.WaitResultSet => $"{NeedIdent(ResultVar)} = (function(__st_ok) return {{condition_met=__st_ok,found=__st_ok,elapsed_ms=math.floor((get_time()-__st_t0_{NeedStr(PairId)})*1000),attempts=__st_tries_{NeedStr(PairId)}}} end)({Need(Condition).ToLua()})",
        FlowKind.WaitTimeoutStop => $"if not ({Need(Condition).ToLua()}) then stop_script({VariableStep.Quote(string.IsNullOrEmpty(TimeoutReason) ? "等待条件超时" : TimeoutReason!)}) end",

        FlowKind.ContinueAnchor => $"::__st_cont_{NeedStr(LoopId)}::",
        FlowKind.Break => "break",
        FlowKind.Continue => $"goto __st_cont_{NeedStr(LoopId)}",
        FlowKind.StopScript => $"stop_script({VariableStep.Quote(string.IsNullOrEmpty(StopReason) ? "script_requested" : StopReason!)})",
        FlowKind.ReturnValue => RenderReturn(),
        FlowKind.Label => $"::{NeedIdent(LabelName)}::",
        FlowKind.Goto => $"goto {NeedIdent(LabelName)}",
        FlowKind.CallScript => RenderCallScript(),
        FlowKind.Hotkey => RenderHotkey(policy),
        FlowKind.FindText => RenderFindText(),
        FlowKind.ClickText => RenderClickText(policy),
        FlowKind.WaitTarget => RenderWaitTarget(),
        FlowKind.WaitText => RenderWaitText(),
        FlowKind.WaitColor or FlowKind.WaitChange or FlowKind.WaitStable or FlowKind.Progress =>
            BindOptionalResult((Sampling ?? throw new FormatException("缺少采样设置。")).Render(this)),
        FlowKind.VisualAssert => RenderVisualAssert(),
        _ => throw new FormatException($"不支持的流程节点类型：{Kind}")
    };

    private string LoopOrPairId() => NeedStr(string.IsNullOrEmpty(LoopId) ? PairId : LoopId);

    private string RenderSwitchExpr() => SwitchSourceMode switch
    {
        "target" => $"find_target_v2({VariableStep.Quote(SwitchQueryInput ?? "")}).found",
        "text" => $"find_text_v2({VariableStep.Quote(SwitchQueryInput ?? "")}, {VariableStep.Quote(SwitchMatchMode ?? "exact")}).found",
        _ => VariableStep.Access(SwitchVar ?? "", allowCustomFields: SwitchVarAllowCustom)
    };

    private string FormatCaseLiteral() => CaseType switch
    {
        "文本" => VariableStep.Quote(CaseValue ?? ""),
        "数值" => VariableStep.FormatLiteral("数值", CaseValue ?? ""),
        "布尔" => VariableStep.FormatLiteral("布尔", CaseValue ?? ""),
        _ => throw new FormatException("Switch 分支类型仅支持文本、数值或布尔。")
    };

    private string RenderFor()
    {
        string idx = string.IsNullOrWhiteSpace(IndexVar) ? "_" : NeedIdent(IndexVar);
        if (CountMode == "list")
        {
            string item = NeedIdent(ResultVar);
            if (idx == item || string.IsNullOrWhiteSpace(IndexVar))
                throw new FormatException("遍历需要不同的索引名和元素名。");
            string list = VariableStep.Access(CountVar ?? "");
            return $"for {idx}, {item} in ipairs((function(t) {DataOptions.CheckList}return t end)({list})) do";
        }
        if (CountMode == "variable")
        {
            string expr = VariableStep.Access(CountVar ?? "", allowCustomFields: CountAllowCustom);
            return $"for {idx} = 1, (function(__st_n) if type(__st_n) ~= \"number\" or __st_n ~= __st_n or __st_n == math.huge or __st_n == -math.huge or __st_n < 0 or math.floor(__st_n) ~= __st_n then error(\"循环次数必须是非负整数\") end return __st_n end)({expr}) do";
        }
        if (!int.TryParse(CountLiteral ?? "", NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int count) || count < 0)
            throw new FormatException("循环次数必须是非负整数（0 或正整数）。");
        return string.Create(CultureInfo.InvariantCulture, $"for {idx} = 1, {count} do");
    }

    private string RenderReturn() => ReturnMode switch
    {
        null or "void" => "return",
        "var" => $"return {VariableStep.Access(ReturnValue ?? "", allowCustomFields: ReturnAllowCustom)}",
        _ => $"return {VariableStep.FormatLiteral(ReturnMode!, ReturnValue ?? "")}"
    };

    private string RenderCallScript()
    {
        if (string.IsNullOrWhiteSpace(ScriptId))
            throw new FormatException("请选择目标子脚本。");
        var entries = new List<string>();
        if (CallArgs != null)
        {
            foreach (var (key, spec) in CallArgs.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (spec.Mode == "default") continue;
                bool custom = CallArgCustomVars != null && CallArgCustomVars.TryGetValue(key, out bool allow) && allow;
                string kLua = LuaSyntax.Identifier(key) ? key : $"[{VariableStep.Quote(key)}]";
                entries.Add($"{kLua}={spec.ToLua(custom)}");
            }
        }
        string argsLua = "{" + string.Join(",", entries) + "}";
        return BindOptionalResult($"call_script({VariableStep.Quote(ScriptId)}, {argsLua})");
    }

    private string BindOptionalResult(string call)
    {
        if (!ResultAssign && string.IsNullOrEmpty(ResultVar)) return call;
        string target = NeedIdent(ResultVar);
        return ResultAssign ? $"{target} = {call}" : $"local {target} = {call}";
    }

    internal static void ValidateHotkeyKeys(IReadOnlyList<string>? keys)
    {
        if (keys == null || keys.Count is < 1 or > 5)
            throw new FormatException("组合快捷键需要选择 1 到 5 个标准按键。");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in keys)
        {
            if (string.IsNullOrWhiteSpace(raw) || !raw.All(char.IsAscii) || !StepField.Keys.Contains(raw.ToLowerInvariant()))
                throw new FormatException($"不支持的按键名称：{raw}");
            if (!seen.Add(raw))
                throw new FormatException($"组合快捷键中按键 \"{raw}\" 重复。");
        }
    }

    private string RenderHotkey(ActionPolicySpec? policy)
    {
        ValidateHotkeyKeys(Keys);
        string args = string.Join(", ", Keys!.Select(k => VariableStep.Quote(k.ToLowerInvariant())));
        if (policy is { IsAllInherit: false })
        {
            var normalized = policy.NormalizeFor(false, false);
            normalized.Validate(false, false);
            if (!normalized.IsAllInherit)
                return $"action_with_policy({normalized.ToLuaTable()}, \"hotkey\", {args})";
        }
        return $"hotkey({args})";
    }

    private string RenderTextOptions(bool click)
    {
        List<string> fields = [];
        if (click && Clicks is 2)
            fields.Add("clicks=2");
        if (click && Region != null)
            fields.Add($"region={Region.ToLua()}");
        if (MinConfidence is double th)
        {
            if (!double.IsFinite(th) || th < 0 || th > 1)
                throw new FormatException("最低置信度须在 0 到 1 之间。");
            fields.Add(string.Create(CultureInfo.InvariantCulture, $"min_confidence={th:R}"));
        }
        if (MatchIndex is int idx)
        {
            if (idx < 1) throw new FormatException("匹配序号须大于等于 1。");
            fields.Add(string.Create(CultureInfo.InvariantCulture, $"match_index={idx}"));
        }
        if (Granularity is { Length: > 0 } gran)
        {
            if (gran != "block") throw new FormatException("当前版本仅支持整块文字框（block）粒度。");
            fields.Add($"granularity={VariableStep.Quote(gran)}");
        }
        return fields.Count > 0 ? "{" + string.Join(",", fields) + "}" : "";
    }

    private string TextMode() => (MatchMode ?? "exact") is var m && m is "exact" or "contains" or "fuzzy"
        ? m : throw new FormatException("匹配模式必须为 exact、contains 或 fuzzy。");

    private string RequireNonEmptyText(string? val, string label)
    {
        if (string.IsNullOrEmpty(val)) throw new FormatException($"请填写{label}。");
        return val;
    }

    private string RenderFindTextCall()
    {
        string text = VariableStep.Quote(RequireNonEmptyText(TextQuery, "查找文字"));
        string mode = VariableStep.Quote(TextMode());
        string opts = RenderTextOptions(click: false);
        if (opts.Length > 0)
        {
            string reg = Region != null ? Region.ToLua() : "nil";
            return $"find_text_v2({text}, {mode}, {reg}, {opts})";
        }
        return Region != null
            ? $"find_text_v2({text}, {mode}, {Region.ToLua()})"
            : $"find_text_v2({text}, {mode})";
    }

    private string RenderFindText()
    {
        string call = RenderFindTextCall();
        string targetVar = NeedIdent(ResultVar);
        return ResultAssign ? $"{targetVar} = {call}" : $"local {targetVar} = {call}";
    }

    private string RenderClickText(ActionPolicySpec? policy)
    {
        string text = VariableStep.Quote(RequireNonEmptyText(TextQuery, "查找文字"));
        string mode = VariableStep.Quote(TextMode());
        string btn = (Button ?? "left") is var b && b is "left" or "right" or "middle"
            ? b : throw new FormatException("鼠标按钮必须为 left、right 或 middle。");
        if (Clicks is not (null or 1 or 2)) throw new FormatException("点击次数须为 1 或 2。");
        int ox = OffsetX ?? 0, oy = OffsetY ?? 0;
        string opts = RenderTextOptions(click: true);
        var argParts = new List<string> { text, mode, ox.ToString(CultureInfo.InvariantCulture), oy.ToString(CultureInfo.InvariantCulture), VariableStep.Quote(btn) };
        if (opts.Length > 0) argParts.Add(opts);

        string call;
        if (policy is { IsAllInherit: false })
        {
            var normalized = policy.NormalizeFor(true, true);
            normalized.Validate(true, true);
            call = !normalized.IsAllInherit
                ? $"action_with_policy({normalized.ToLuaTable()}, \"click_text_v2\", {string.Join(", ", argParts)})"
                : $"click_text_v2({string.Join(", ", argParts)})";
        }
        else
        {
            call = $"click_text_v2({string.Join(", ", argParts)})";
        }
        return BindOptionalResult(call);
    }

    private string RenderWaitTarget()
    {
        string id = VariableStep.Quote(RequireNonEmptyText(TargetIdInput, "目标 ID"));
        string fn = WaitMode == "disappear" ? "wait_until_target_disappear_v2" : "wait_for_target_v2";
        double t = ValidateSeconds(TimeoutSec ?? 30, "超时秒数");
        var args = new List<string> { id, FormatSec(t) };
        if (IntervalSec is double iv) args.Add(FormatSec(ValidateSeconds(iv, "采样间隔")));
        return BindOptionalResult($"{fn}({string.Join(", ", args)})");
    }

    private string RenderWaitText()
    {
        string text = VariableStep.Quote(RequireNonEmptyText(TextQuery, "查找文字"));
        string mode = VariableStep.Quote(TextMode());
        string fn = WaitMode == "disappear" ? "wait_until_text_disappear_v2" : "wait_for_text_v2";
        double t = ValidateSeconds(TimeoutSec ?? 30, "超时秒数");
        var args = new List<string> { text, mode, FormatSec(t) };
        string opts = RenderTextOptions(click: false);
        bool hasReg = Region != null;
        bool hasOpts = opts.Length > 0;
        if (IntervalSec is double iv) args.Add(FormatSec(ValidateSeconds(iv, "采样间隔")));
        else if (hasReg || hasOpts) args.Add("nil");
        if (hasReg) args.Add(Region!.ToLua());
        else if (hasOpts) args.Add("nil");
        if (hasOpts) args.Add(opts);
        return BindOptionalResult($"{fn}({string.Join(", ", args)})");
    }

    private string RenderVisualAssert()
    {
        string msg = VariableStep.Quote(RequireNonEmptyText(Message, "断言失败提示消息"));
        if ((AssertMode ?? "saved") == "saved")
            return $"assert({Need(Condition).ToLua()}, {msg})";

        string call = AssertMode == "target"
            ? $"find_target_v2({VariableStep.Quote(RequireNonEmptyText(TargetIdInput, "目标 ID"))})"
            : RenderFindTextCall();
        string check = (AssertExpect ?? "found") switch
        {
            "missing" => "(__st_r.found == false)",
            "min_confidence" => BuildMinConfAssertCheck(),
            _ => "(__st_r.found == true)"
        };
        return $"do local __st_r = {call} assert({check}, {msg}) end";
    }

    private string BuildMinConfAssertCheck()
    {
        double th = MinConfidence ?? 0.8;
        if (!double.IsFinite(th) || th < 0 || th > 1)
            throw new FormatException("最低置信度须在 0 到 1 之间。");
        return string.Create(CultureInfo.InvariantCulture,
            $"(__st_r.found == true and type(__st_r.matches) == \"table\" and type(__st_r.matches[1]) == \"table\" and type(__st_r.matches[1].confidence) == \"number\" and __st_r.matches[1].confidence >= {th:R})");
    }

    private static string NonEmptyOrNil(string s) => s.Length > 0 ? s : "nil";

    private static double ValidateSeconds(double sec, string name)
    {
        if (!double.IsFinite(sec) || sec < 0) throw new FormatException($"{name}不能为负数。");
        return sec;
    }

    private static string FormatSec(double sec) => sec.ToString("R", CultureInfo.InvariantCulture);
    private static string MsToLuaSec(int ms) => ms < 0
        ? throw new FormatException("时长不能为负。")
        : (ms / 1000m).ToString("G29", CultureInfo.InvariantCulture);

    private static ConditionExpr Need(ConditionExpr? c) => c ?? throw new FormatException("请配置条件表达式。");
    private static string NeedStr(string? s) => !string.IsNullOrEmpty(s) ? s : throw new FormatException("内部流程标识缺失。");
    private static string NeedIdent(string? s) => IsValidLuaVarName(s)
        ? s! : throw new FormatException($"请填写合法 Lua 标识符（避开关键字与内置名）：{s}");

    internal static (FlowStep Step, ActionPolicySpec? Policy)? Read(string source, string detachedPrefixMarkerB64 = "")
    {
        string? b64 = null;
        string body = source;
        if (detachedPrefixMarkerB64.Length > 0)
        {
            b64 = detachedPrefixMarkerB64;
        }
        else
        {
            int idx = source.IndexOf(MarkerPrefix, StringComparison.Ordinal);
            if (idx >= 0)
            {
                int start = idx + MarkerPrefix.Length;
                int end = source.IndexOf("]]", start, StringComparison.Ordinal);
                if (end >= 0)
                {
                    b64 = source[start..end];
                    body = (source[..idx] + source[(end + 2)..].TrimStart(' ')).Trim();
                }
            }
        }
        if (string.IsNullOrEmpty(b64)) return null;
        try
        {
            var step = JsonSerializer.Deserialize<FlowStep>(Convert.FromBase64String(b64), JsonOpts);
            if (step == null || string.IsNullOrEmpty(step.Id)) return null;
            ActionPolicySpec? policy = ExtractPolicyIfPresent(body);
            string expected = step.Source(policy);
            string full = detachedPrefixMarkerB64.Length > 0
                ? $"{MarkerPrefix}{b64}]] {source}"
                : source;
            if (expected != full) return null;
            return (step, policy);
        }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static ActionPolicySpec? ExtractPolicyIfPresent(string statement)
    {
        var tokens = LuaSyntax.Lex(statement);
        int at = 0;
        if (tokens.Count >= 4 && tokens[0].Text == "local" && tokens[2].Text == "=") at = 3;
        else if (tokens.Count >= 3 && tokens[1].Text == "=") at = 2;
        if (at + 5 >= tokens.Count || tokens[at].Text != "action_with_policy" || tokens[at + 1].Text != "(")
            return null;
        return ActionPolicyCodec.TryParseLuaTable(tokens, at + 2, tokens.Count - 1, out _, out var spec)
            ? spec : null;
    }

    internal ScriptStep Row(ScriptStep? previous = null, ActionPolicySpec? policy = null, string? fullSourceOverride = null)
    {
        string rendered = fullSourceOverride ?? Source(policy ?? previous?.Policy);
        var baseRow = previous ?? new ScriptStep(null, [], rendered);
        return baseRow with
        {
            Flow = this,
            Source = rendered,
            Label = Title,
            Policy = policy ?? previous?.Policy,
            Boundary = Kind is FlowKind.If or FlowKind.ElseIf or FlowKind.Else
                or FlowKind.Switch or FlowKind.SwitchCase or FlowKind.SwitchDefault or FlowKind.SwitchIfEnd
                or FlowKind.For or FlowKind.While or FlowKind.Repeat or FlowKind.RepeatUntil
                or FlowKind.WaitUntil or FlowKind.TimedLoopDo or FlowKind.TimedLoopEnd
                or FlowKind.WaitWhile or FlowKind.WaitWhileEnd
        };
    }
}
