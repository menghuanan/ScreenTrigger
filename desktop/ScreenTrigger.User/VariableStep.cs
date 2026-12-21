using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ScreenTrigger.User;

// The comment belongs to the assignment. Only exact, regenerated statements are editable.
internal sealed record VariableStep(string Name, string Display, string Operation, string Input = "",
    string Field = "", string Right = "", string RightType = "数值", bool Assign = false)
{
    // No extra bytes in existing v2 markers. Editing requires an exact source round trip.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DataOptions? Data { get; init; }

    internal static readonly Dictionary<string, string> Queries = new()
    {
        ["文字定位"] = "find_text", ["读取 OCR"] = "ocr", ["目标识别"] = "find_target",
        ["颜色识别"] = "find_color", ["像素取色"] = "get_pixel_color", ["截图"] = "capture_screen",
        ["等待出现"] = "wait_for_target", ["等待消失"] = "wait_until_target_disappear",
        ["等待任一"] = "wait_for_any_target", ["等待全部"] = "wait_for_all_targets",
        ["点击目标"] = "click_target", ["移动到目标"] = "move_to_target"
    };
    internal static readonly string[] Values = ["数值", "文本", "布尔", "空数组", "引用字段", "转数值", "转文本", "转布尔"];
    internal static readonly string[] Tests = ["等于", "不等于", "小于", "小于等于", "大于", "大于等于", "包含",
        "是缺值", "有值", "为真", "为假", "并且", "或者", "取反"];
    internal static readonly HashSet<string> BinaryOps = ["等于", "不等于", "小于", "小于等于", "大于", "大于等于", "包含", "并且", "或者"];
    internal static readonly string[] Paths = ["found", "count", "matches", "matches[1].text", "matches[1].confidence",
        "matches[1].center", "matches[1].center.x", "matches[1].center.y", "matches[1].bbox",
        "matches[1].polygon", "matches[1].target_id", "frame_id", "status", "elapsed_ms", "truncated",
        "condition_met", "attempts", "results", "results[1].target_id", "results[1].found", "results[1].truncated",
        "matches[1].evidence", "data.offset", "data.algorithm", "data.multi_orb", "data.anchor.found",
        "dispatch.dispatched", "data.rgb", "data.rgb.r", "data.rgb.g",
        "data.rgb.b", "data.image", "data.change_percent", "data.stable_ms", "data.progress_percent", "data.total", "data.complete", "data.reason", "next_page", "data.selected_id", "data.selected_index", "data.attempted", "data.skipped", "data.ready", "data.point.x", "data.point.y", "data.mode"];
    internal bool Query => Queries.ContainsKey(Operation);
    internal bool Binary => BinaryOps.Contains(Operation);
    internal bool Reference => Operation is "引用字段" or "转数值" or "转文本" or "转布尔" || Tests.Contains(Operation);
    internal string Title => Data is { Scope: "局部" or "执行" or "会话共享" or "持久化" } data
        ? $"{data.Scope} · {Operation} · {data.Counter} → {Display} ({Name})"
        : $"{(Assign ? "赋值" : "保存")} · {Display} ({Name})";
    private const string Marker = "--[[ScreenTrigger.v2:";
    private static readonly Regex PathPattern = new(@"\A[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*|\[[1-9][0-9]{0,3}\])*\z", RegexOptions.CultureInvariant);
    private static readonly Regex Segments = new(@"[A-Za-z_][A-Za-z0-9_]*|\[[0-9]+\]");
    private static readonly HashSet<string> Members = new(("version kind status elapsed_ms found count matches truncated frame_id geometry_revision space " +
        "target_id sample_no target_revision evidence condition_id matched skipped confidence text center bbox x y width height polygon model_id language " +
        "condition_met attempts results dispatch dispatched action_id data rgb point r g b image image_id format sha256 origin sample_elapsed_ms change_percent stable_ms progress_percent total complete reason next_page selected_id selected_index ready mode offset algorithm multi_orb attempted anchor revision present request_id value type").Split(' '));

    internal static string Quote(string text) => text.Length == 0 ? "\"\"" : new StepField("文本", FieldKind.Text).Literal(text);

    internal static string FormatLiteral(string type, string text) => type switch
    {
        "文本" => Quote(text),
        "数值" when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n)
            => n.ToString("R", CultureInfo.InvariantCulture),
        "布尔" when text is "true" or "false" => text,
        "空数组" => "json_array({})",
        _ => throw new FormatException($"请检查{type}值。")
    };

    internal static string Root(string path) => path.Split(['.', '['], 2)[0];

    internal static string Access(string path, string? query = null, bool allowCustomFields = false)
    {
        if (query != null && path.Length == 0) return query;
        if (!PathPattern.IsMatch(path)) throw new FormatException("请填写变量名及字段路径，数组下标从 1 开始。");
        var parts = Segments.Matches(path).Select(m => m.Value).ToList();
        string value = query ?? parts[0];
        if (query == null) parts.RemoveAt(0);
        if (parts.Count == 0) return value;
        if (parts.Count > 12) throw new FormatException("字段路径过深。");
        var body = new StringBuilder("(function(v) ");
        foreach (string part in parts)
        {
            if (part[0] != '[' && !allowCustomFields && !Members.Contains(part))
                throw new FormatException($"未知字段 {part}。");
            string key = part[0] == '[' ? part : "." + part;
            body.Append("if type(v) ~= \"table\" or v == json_null then return json_null end v = v").Append(key).Append(' ');
        }
        return body.Append("if v == nil then return json_null end return v end)(").Append(value).Append(')').ToString();
    }

    string QuerySource()
    {
        string api = Queries[Operation];
        string args = "";
        if (Operation is "像素取色" or "颜色识别")
        {
            var numbers = Input.Split(',', StringSplitOptions.TrimEntries);
            bool rgb = Operation == "颜色识别";
            if (numbers.Length != (rgb ? 3 : 2) || numbers.Any(x => !int.TryParse(x, NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var n) || x.StartsWith('+') || rgb && n is < 0 or > 255))
                throw new FormatException(rgb ? "请输入 0–255 的 R,G,B。" : "请输入两个整数 X,Y。");
            args = rgb ? $"{{color_space=\"rgb\", color={{r={numbers[0]},g={numbers[1]},b={numbers[2]}}}}}" : string.Join(",", numbers);
        }
        else if (Operation is not ("截图" or "读取 OCR"))
        {
            if (string.IsNullOrEmpty(Input)) throw new FormatException("请填写查找文字或目标 ID。");
            args = Quote(Input);
            if (Operation is "等待任一" or "等待全部")
            {
                var ids = Input.Split(',', StringSplitOptions.TrimEntries);
                if (ids.Any(string.IsNullOrEmpty) || ids.Length > 100 || ids.Distinct().Count() != ids.Length)
                    throw new FormatException("请填写 1 到 100 个不同的目标 ID。");
                args = "{" + string.Join(",", ids.Select(Quote)) + "}";
            }
            if (api.StartsWith("wait_", StringComparison.Ordinal))
            {
                var timeout = FormatLiteral("数值", Right.Length == 0 ? "30" : Right);
                if (timeout.StartsWith('-')) throw new FormatException("等待秒数不能为负。");
                args += ", " + timeout;
            }
        }
        return Access(Field, $"{api}_v2({args})");
    }

    internal static string CompareLua(string op, string leftLua, string? rightLua = null)
    {
        string numeric = "type(a) == \"number\" and type(b) == \"number\" and a ";
        string equal = "a ~= nil and a ~= json_null and type(a) == type(b) and a ";
        string body = op switch
        {
            "转数值" => "(type(a) == \"string\" or type(a) == \"number\") and tonumber(a) or json_null",
            "转文本" => "(type(a) == \"string\" or type(a) == \"number\" or type(a) == \"boolean\") and tostring(a) or json_null",
            "转布尔" => "nil",
            "是缺值" => "a == nil or a == json_null",
            "有值" => "a ~= nil and a ~= json_null",
            "等于" => equal + "== b", "不等于" => equal + "~= b",
            "小于" => numeric + "< b", "大于" => numeric + "> b",
            "小于等于" => numeric + "<= b", "大于等于" => numeric + ">= b",
            "包含" => "type(a) == \"string\" and type(b) == \"string\" and string.find(a,b,1,true) ~= nil",
            "为真" => "a == true", "为假" or "取反" => "a == false",
            "并且" => "a == true and b == true", "或者" => "a == true or b == true",
            _ => throw new FormatException("未知变量操作。")
        };
        if (op == "转布尔")
            return $"(function(a) if a == true or a == \"true\" then return true end if a == false or a == \"false\" then return false end return json_null end)({leftLua})";
        return $"(function(a,b) return {body} end)({leftLua}, {rightLua ?? "nil"})";
    }

    internal static void CheckCompareTypes(string op, string left, string right)
    {
        if (DataOptions.Numeric(left) && DataOptions.Numeric(right) && left != "数值" && right != "数值" && left != right)
            throw new FormatException("不能比较不同空间的坐标。");
        if (DataOptions.Numeric(left)) left = "数值";
        if (DataOptions.Numeric(right)) right = "数值";
        bool binary = BinaryOps.Contains(op);
        if (binary && left != "任意" && right != "任意" && left != right)
            throw new FormatException("左右值类型不同，请先显式转换。");
        if (op is "大于" or "小于" or "小于等于" or "大于等于" && left != "任意" && left != "数值")
            throw new FormatException("大小比较仅支持数值。");
        if (op == "包含" && left != "任意" && left != "文本")
            throw new FormatException("包含比较仅支持文本。");
        if (op is "并且" or "或者" or "为真" or "为假" or "取反" && left != "任意" && left != "布尔")
            throw new FormatException("逻辑操作仅支持布尔值。");
    }

    string Expression()
    {
        if (Data != null) return Data.Expression(this);
        if (Query) return QuerySource();
        if (!Reference) return FormatLiteral(Operation, Input);
        string left = Access(Input);
        if (Operation == "引用字段") return left;
        string right = Binary ? (RightType == "引用字段" ? Access(Right) : FormatLiteral(RightType, Right)) : "nil";
        return CompareLua(Operation, left, right);
    }

    internal string Source()
    {
        if (!LuaSyntax.Identifier(Name) || string.IsNullOrWhiteSpace(Display))
            throw new FormatException("请填写显示名和合法 Lua 标识符，避开关键字及内置名称。");
        var metadata = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(this));
        return $"{(Assign ? "" : "local ")}{Name} = {Marker}{metadata}]] {Expression()}";
    }

    internal static VariableStep? Read(string source)
    {
        int index = source.IndexOf(Marker, StringComparison.Ordinal);
        if (index < 0) return null;
        int start = index + Marker.Length, end = source.IndexOf("]]", start, StringComparison.Ordinal);
        if (end < 0) return null;
        try
        {
            var step = JsonSerializer.Deserialize<VariableStep>(Convert.FromBase64String(source[start..end]));
            if (step is { Name: not null, Display: not null, Operation: not null, Input: not null, Field: not null,
                          Right: not null, RightType: not null } && step.Source() == source) return step;
        }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException) { }
        return null;
    }

    internal ScriptStep Row(ScriptStep? previous = null) =>
        (previous ?? new ScriptStep(null, [], "")) with { Variable = this, Source = Source(), Label = Title };

    // The path is checked against the current value, including indexes after a saved list.
    internal static string FieldType(string type, string path)
    {
        if (type == "任意")
        {
            if (string.IsNullOrEmpty(path)) return "任意";
            if (!PathPattern.IsMatch("x" + path)) throw new FormatException($"字段路径 {path} 格式无效。");
            return "任意";
        }
        foreach (Match part in Segments.Matches(path))
        {
            string key = part.Value;
            if (key.StartsWith('[') && type.EndsWith("[]", StringComparison.Ordinal))
            {
                type = type[..^2];
                continue;
            }
            type = (type, key) switch {
                ("result", "matches") => "match[]",
                ("result", "results") => "result[]",
                ("result", "data") => "data",
                ("result", "dispatch") => "dispatch",
                ("result", "found" or "condition_met" or "truncated") => "布尔",
                ("result", "elapsed_ms" or "attempts" or "count" or "version" or "target_revision" or "sample_elapsed_ms") => "数值",
                ("result", "kind" or "status" or "frame_id") => "文本",
                ("result" or "match", "sample_no" or "geometry_revision") => "数值",
                ("result" or "match", "space" or "target_id") => "文本",
                ("match", "evidence") => "leaf[]",
                ("match", "center") or ("data", "origin" or "point") => "point",
                ("match", "polygon") => "point[]",
                ("match", "bbox") => "rect",
                ("match", "language" or "model_id") or ("match" or "leaf", "text") => "文本",
                ("match" or "leaf", "confidence") => "数值",
                ("leaf", "condition_id") or ("dispatch", "action_id") => "文本",
                ("leaf", "skipped" or "matched") or ("dispatch", "dispatched") => "布尔",
                ("data", "total" or "selected_index" or "offset") => "数值",
                ("data", "complete" or "ready" or "multi_orb") => "布尔",
                ("result", "next_page") or ("data", "selected_id" or "reason" or "mode" or "algorithm") => "文本",
                ("data", "attempted" or "skipped") => "文本[]",
                ("data", "anchor") => "result",
                ("data", "image") => "image",
                ("data", "rgb") => "rgb",
                ("data", "change_percent" or "stable_ms" or "progress_percent") => "数值",
                ("image", "image_id" or "sha256" or "format") => "文本",
                ("point" or "rect", "x" or "y") or ("rect" or "image", "width" or "height") or ("rgb", "r" or "g" or "b") => "数值",
                _ => throw new FormatException($"字段路径 {path} 在 {key} 处不适用于当前值。")
            };
        }
        return type;
    }

    internal static Dictionary<string, string> CollectScopeTypes(IEnumerable<ScriptStep> steps)
        => FlowValidator.CollectVisibleVariables(steps);

    internal static Dictionary<string, VariableStep> Validate(IEnumerable<ScriptStep> steps)
        => FlowValidator.ValidateAll(steps).Variables;

    internal static void Rename(List<ScriptStep> rows, string old, string name)
    {
        if (rows.Any(row => row.Variable == null && row.Flow == null &&
            LuaSyntax.Lex(row.Source).Any(t => t.Text == old || t.Text == name)))
            throw new FormatException("手写 Lua 可能引用原名或新名，请先在源码中核对，未自动改动。");
        if (rows.Count(row => row.Variable is { Assign: false } v && (v.Name == name || v.Name == old)) > 1 ||
            rows.Count(row => row.Flow?.DeclaredResultVar() is { Assign: false } dv && (dv.Name == name || dv.Name == old)) > 1)
            throw new FormatException("新变量名已被占用。");
        string Replace(string path) => Root(path) == old ? name + path[old.Length..] : path;
        string? ReplaceOpt(string? path) => path != null && Root(path) == old ? name + path[old.Length..] : path;
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Variable is { } s)
            {
                var next = s with
                {
                    Data = s.Data is { Scope: "局部" } local && local.Counter == old ? local with { Counter = name } : s.Data,
                    Name = s.Name == old ? name : s.Name,
                    Input = s.Reference || s.Data?.InputType == "引用字段" ? Replace(s.Input) : s.Input,
                    Right = (s.Binary || s.Data != null) && s.RightType == "引用字段" ? Replace(s.Right) : s.Right,
                    Field = s.Data != null && s.Operation == "条件累加" ? Replace(s.Field) : s.Field
                };
                if (next != s) rows[i] = next.Row(rows[i]);
            }
            else if (rows[i].Flow is { } f)
            {
                var cond = f.Condition == null ? null : f.Condition with
                {
                    Clauses = f.Condition.Clauses.Select(c => c with
                    {
                        LeftPath = Replace(c.LeftPath),
                        Right = c.RightType == "引用字段" ? Replace(c.Right) : c.Right
                    }).ToArray()
                };
                var callArgs = f.CallArgs?.ToDictionary(
                    kv => kv.Key,
                    kv => kv.Value.Mode == "var" ? kv.Value with { Value = Replace(kv.Value.Value) } : kv.Value);
                var next = f with
                {
                    Automation = f.Automation is { } a && AutomationOptions.NeedsVariable(a.Op)
                        ? a with { Input = Replace(a.Input) } : f.Automation,
                    Condition = cond,
                    IndexVar = f.IndexVar == old ? name : f.IndexVar,
                    ResultVar = f.ResultVar == old ? name : f.ResultVar,
                    CountVar = ReplaceOpt(f.CountVar),
                    SwitchVar = ReplaceOpt(f.SwitchVar),
                    ReturnValue = f.ReturnMode == "var" ? ReplaceOpt(f.ReturnValue) : f.ReturnValue,
                    CallArgs = callArgs
                };
                if (!Equals(next, f)) rows[i] = next.Row(rows[i]);
            }
        }
        Validate(rows);
    }
}
