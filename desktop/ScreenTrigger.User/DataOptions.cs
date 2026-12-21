using System.Globalization;
using System.Text.RegularExpressions;
using static ScreenTrigger.User.VariableStep;

namespace ScreenTrigger.User;

// Only closed choices select code. All user values go through Access, FormatLiteral or Quote.
internal sealed record DataOptions(string InputType = "引用字段", string Rounding = "不取整",
    string LeftUnit = "数值", string RightUnit = "数值", bool Global = false, bool Children = false,
    string Counter = "")
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Scope { get; init; }

    internal static readonly Dictionary<string, string[]> Groups = new()
    {
        ["数学与坐标运算"] = ["加", "减", "乘", "除"],
        ["文本处理"] = ["字面替换", "分割", "截取", "首尾去空格"],
        ["OCR 正则提取"] = ["首个匹配", "全部匹配"],
        ["运行与失败计数"] = ["初始化", "增加", "减少", "条件累加", "重置", "读取计数"],
        ["日期与时间"] = ["日期","时间","日期时间","秒时间戳","毫秒时间戳","区间判断"],
        ["JSON 解析"] = ["提取 JSON 值","JSON 路径存在"],
        ["共享与持久变量"] = ["读取变量","写入变量","删除变量","原子累加"],
        ["列表与数组"] = ["新建列表", "追加", "索引", "删除", "长度"]
    };
    internal static readonly string[] Units = ["数值", "screen_physical", "window_client_physical", "image_pixel"];
    internal static readonly string[] Roundings = ["不取整", "向下", "向上", "四舍五入"];
    internal static string Group(string op) => Groups.FirstOrDefault(g => g.Value.Contains(op)).Key
        ?? throw new FormatException("未知变量处理操作。");

    internal static bool IsList(string type) => type is "任意" or "空数组" || type.EndsWith("[]", StringComparison.Ordinal);
    internal static bool Numeric(string type) => Units.Contains(type);
    internal static string ItemType(string list) => list.EndsWith("[]", StringComparison.Ordinal) ? list[..^2] : "任意";

    internal string ResultType(VariableStep s, Func<string, string> resolve)
    {
        string left = InputType == "引用字段" ? resolve(s.Input) : InputType;
        string right = s.RightType == "引用字段" ? resolve(s.Right) : s.RightType;
        static void Require(string actual, string expected)
        {
            if (actual != expected && actual != "任意")
                throw new FormatException($"需要{expected}，实际为{actual}。");
        }
        switch (Group(s.Operation))
        {
            case "日期与时间":
                return s.Operation switch { "区间判断" => "布尔", "秒时间戳" or "毫秒时间戳" => "数值", _ => "文本" };
            case "JSON 解析":
                Require(left, "文本");
                return s.Operation == "提取 JSON 值" ? "任意" : "布尔";
            case "共享与持久变量":
                if (s.Operation == "原子累加") Require(left, "数值");
                if (s.Operation is "写入变量" or "删除变量" && Scope != "局部") Require(right, "数值");
                if (Scope == "局部")
                    return s.Operation == "读取变量" ? resolve(Counter) : s.Operation == "删除变量" ? "任意" : left;
                return "任意";
            case "数学与坐标运算":
                if (left != "数值") Require(left, LeftUnit);
                if (right != "数值") Require(right, RightUnit);
                return Unit();
            case "文本处理":
            case "OCR 正则提取":
                Require(left, "文本");
                return s.Operation is "分割" or "全部匹配" ? "文本[]" : "文本";
            case "运行与失败计数":
                if (s.Operation == "条件累加") Require(resolve(s.Field), "布尔");
                if (!Global && s.Operation != "初始化") Require(resolve(s.Name), "数值");
                return "数值";
            default:
                if (s.Operation == "新建列表") return "任意[]";
                if (!IsList(left)) throw new FormatException("请选择列表或识别结果的 matches 字段。");
                if (s.Operation is "索引" or "删除") Require(right, "数值");
                string item = ItemType(left);
                if (s.Operation == "追加" && item != "任意" && right != "空值") Require(right, item);
                return s.Operation switch { "索引" => item, "长度" => "数值", _ => item + "[]" };
        }
    }

    private string Unit()
    {
        if (!Numeric(LeftUnit) || !Numeric(RightUnit) ||
            LeftUnit != "数值" && RightUnit != "数值" && LeftUnit != RightUnit)
            throw new FormatException("不能混合不同坐标空间。");
        return LeftUnit != "数值" ? LeftUnit : RightUnit;
    }

    private static string Value(string kind, string text) => kind switch
    {
        "引用字段" => Access(text),
        "空值" => "json_null",
        "文本" or "数值" or "布尔" => FormatLiteral(kind, text),
        _ => throw new FormatException("请选择有效的操作数类型。")
    };

    internal string Expression(VariableStep s)
    {
        if (InputType == null || s.RightType == null || Counter == null || !Roundings.Contains(Rounding) ||
            !Numeric(LeftUnit) || !Numeric(RightUnit))
            throw new FormatException("变量处理配置不完整。");
        return Group(s.Operation) switch
        {
            "日期与时间" => Calendar(s),
            "JSON 解析" => Json(s),
            "共享与持久变量" => Variable(s),
            "数学与坐标运算" => Arithmetic(s),
            "文本处理" or "OCR 正则提取" => Text(s),
            "运行与失败计数" => Count(s),
            _ => ListValue(s)
        };
    }

    private string Calendar(VariableStep s)
    {
        string zone = Scope switch { "本地" => "local", "UTC" => "utc", _ => throw new FormatException("请选择时区。") };
        string kind = s.Operation switch { "日期" => "date", "时间" => "time", "日期时间" => "datetime",
            "秒时间戳" => "s", "毫秒时间戳" => "ms", _ => "between" };
        string args = "";
        if (kind == "between")
        {
            bool Date(string value, out DateOnly d) => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d);
            bool Time(string value) => TimeOnly.TryParseExact(value, "HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
            if (!(Time(s.Input) && Time(s.Right)) && !(Date(s.Input, out var start) && Date(s.Right, out var end) && start <= end))
                throw new FormatException("请填写两个有效时刻，或按先后顺序填写两个日期。");
            args = $",{Quote(s.Input)},{Quote(s.Right)}";
        }
        return $"wall_time_v2('{zone}','{kind}'{args})";
    }

    private static string Json(VariableStep s)
    {
        try
        {
            using var path = System.Text.Json.JsonDocument.Parse(s.Field);
            var items = path.RootElement;
            if (items.ValueKind != System.Text.Json.JsonValueKind.Array || items.GetArrayLength() > 32 ||
                items.EnumerateArray().Any(x => x.ValueKind != System.Text.Json.JsonValueKind.String &&
                    (x.ValueKind != System.Text.Json.JsonValueKind.Number || !x.TryGetInt32(out int n) || n is < 1 or > 1048576)))
                throw new FormatException("路径须为字段名或从 1 开始的下标，最多 32 层。");
        }
        catch (System.Text.Json.JsonException) { throw new FormatException("路径须为 JSON 数组。"); }
        string call = $"parse_json_v2({Access(s.Input)},{Quote(s.Field)})";
        return s.Operation == "提取 JSON 值" ? $"({call})" : $"(function(_,exists) return exists end)({call})";
    }

    internal static string[] RevisionChoices(IEnumerable<ScriptStep> steps, int at,
        IReadOnlyDictionary<string, string> visible, string scope, string key) =>
        steps.Take(at).Reverse().Select(row => row.Variable).OfType<VariableStep>()
            .DistinctBy(v => v.Name)
            .Where(v => v.Data is { } data && data.Scope == scope && data.Counter == key && visible.ContainsKey(v.Name))
            .Select(v => v.Name + ".revision").ToArray();

    private string Variable(VariableStep s)
    {
        if (string.IsNullOrWhiteSpace(Counter) || System.Text.Encoding.UTF8.GetByteCount(Counter) > 128)
            throw new FormatException("请填写不超过 128 字节的键名。");
        string op = s.Operation switch { "读取变量" => "read", "写入变量" => "set", "删除变量" => "delete", _ => "add" };
        string value = op is "read" or "delete" ? "json_null" : Value(InputType, s.Input);
        if (Scope == "局部")
        {
            if (!LuaSyntax.Identifier(Counter) || op != "read" && s.Name != Counter ||
                op == "delete" && !s.Assign || op == "add")
                throw new FormatException("局部写入和删除请将键名与结果名设为同一标识符。原子累加适用于共享范围。");
            return op == "read" ? Counter : op == "delete" ? "nil" : value;
        }
        string scope = Scope switch { "执行" => "execution", "会话共享" => "session", "持久化" => "persistent",
            _ => throw new FormatException("请选择变量范围。") };
        if (op == "add" && InputType != "引用字段" &&
            (InputType != "数值" || !long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var delta)
             || delta is < -9007199254740991 or > 9007199254740991))
            throw new FormatException("原子累加需要安全整数或整数变量，范围为 ±9007199254740991。");
        string args = op == "read" ? "" : $",{value}";
        if (op is "set" or "delete")
        {
            if (s.RightType != "引用字段" && (s.RightType != "数值" || !long.TryParse(s.Right, NumberStyles.None,
                CultureInfo.InvariantCulture, out var revision) || revision > 9007199254740991))
                throw new FormatException("请填写非负修订或引用读取结果的 revision。");
            args += "," + Value(s.RightType, s.Right);
        }
        return $"variable_v2('{scope}',{Quote(Counter)},'{op}'{args})";
    }

    private static string Operand(string kind, string input, string unit)
    {
        if (kind is not ("引用字段" or "数值")) throw new FormatException("请选择数值或变量。");
        string value = Value(kind, input);
        if (kind == "引用字段")
        {
            var match = Regex.Match(input, @"\A(.+)\.(?:center|bbox|polygon\[\d+\])\.[xy]\z");
            if (match.Success)
            {
                if (unit == "数值") throw new FormatException("请为识别坐标指定像素空间。");
                string space = Access(match.Groups[1].Value + ".space");
                return $"(function(v,u) assert(u=={Quote(unit)},'识别坐标空间不符') return v end)({value},{space})";
            }
        }
        else if (unit != "数值" && !int.TryParse(input, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            throw new FormatException("像素坐标必须是整数。");
        return value;
    }

    private string Arithmetic(VariableStep s)
    {
        bool pixel = Unit() != "数值";
        string left = Operand(InputType, s.Input, LeftUnit);
        string right = Operand(s.RightType, s.Right, RightUnit);
        string op = s.Operation switch { "加" => "+", "减" => "-", "乘" => "*", _ => "/" };
        if (op == "/" && s.RightType == "数值" && double.Parse(right, CultureInfo.InvariantCulture) == 0)
            throw new FormatException("除数不能为零。");
        string round = Rounding switch
        {
            "不取整" => "", "向下" => "v=math.floor(v) ", "向上" => "v=math.ceil(v) ",
            "四舍五入" => "v=v<0 and math.ceil(v-0.5) or math.floor(v+0.5) ",
            _ => throw new FormatException("请选择取整方式。")
        };
        static string Check(string name, string unit) => unit == "数值" ? "" :
            $"assert({name}%1==0 and {name}>=-2147483648 and {name}<=2147483647,'坐标须为 32 位整数') ";
        return "(function(a,b) local function finite(n) return type(n)=='number' and n==n and math.abs(n)<math.huge end " +
            "assert(finite(a) and finite(b),'操作数必须是有限数值') " + Check("a", LeftUnit) + Check("b", RightUnit) +
            (op == "/" ? "assert(b~=0,'除数不能为零') " : "") +
            $"local v=(a+0.0){op}b assert(finite(v),'运算结果非有限') " + round +
            (pixel ? Check("v", Unit()) + "v=math.floor(v) " : "") + $"return v end)({left},{right})";
    }

    private static int Natural(string text, int min, string label)
    {
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < min)
            throw new FormatException($"{label}必须是大于等于 {min} 的整数。");
        return n;
    }

    private string Text(VariableStep s)
    {
        if (InputType is not ("文本" or "引用字段")) throw new FormatException("请选择文本或变量。");
        string input = Value(InputType, s.Input);
        if (s.Operation is "首个匹配" or "全部匹配")
        {
            if (s.Right.EnumerateRunes().Count() > 512) throw new FormatException("正则表达式最多 512 个字符。");
            int group = Natural(s.Field, 0, "捕获组");
            return $"regex_extract_v2({input},{Quote(s.Right)},{group},'{(s.Operation == "首个匹配" ? "first" : "all")}')";
        }
        string body;
        if (s.Operation == "截取")
        {
            int start = Natural(s.Right, 1, "起点"), length = Natural(s.Field, 0, "长度");
            body = $"if {start}>n then return '' end local i=utf8.offset(t,{start}) " +
                $"local j=utf8.offset(t,math.min(n+1,{(long)start + length})) return string.sub(t,i,j-1)";
        }
        else if (s.Operation == "首尾去空格")
            body = "local i=string.find(t,'%S') if not i then return '' end " +
                "local j=#t while j>i and string.find(string.sub(t,j,j),'%s') do j=j-1 end return string.sub(t,i,j)";
        else
        {
            if (s.Right.Length == 0) throw new FormatException("分隔符或查找文字不能为空。");
            bool split = s.Operation == "分割";
            // Plain search treats pattern metacharacters and replacement percent signs literally.
            body = $"local key={Quote(s.Right)} local out={{}} local i=1 " +
                "while true do local a,b=string.find(t,key,i,true) if not a then break end " +
                "table.insert(out,string.sub(t,i,a-1)) " +
                (split ? "" : $"table.insert(out,{Quote(s.Field)}) ") +
                "i=b+1 end table.insert(out,string.sub(t,i)) return " + (split ? "json_array(out)" : "table.concat(out)");
        }
        return "(function(t) assert(type(t)=='string','需要文本') local n=assert(utf8.len(t),'无效 UTF-8') " +
            body + $" end)({input})";
    }

    private string Count(VariableStep s)
    {
        string op = s.Operation switch { "初始化" => "init", "重置" => "reset", "读取计数" => "read", _ => "add" };
        int amount = op == "read" ? 0 : Natural(s.Input, 0, "计数值");
        if (s.Operation == "减少") amount = -amount;
        string condition = s.Operation == "条件累加" ? Access(s.Field) : "true";
        string expr;
        if (Global)
        {
            if (string.IsNullOrWhiteSpace(Counter) || Counter.EnumerateRunes().Count() > 64)
                throw new FormatException("请填写 1–64 个字符的计数名称。");
            expr = $"execution_counter_v2({Quote(Counter)},__st_c and '{op}' or 'read',{amount},{(Children ? "true" : "false")})";
        }
        else
        {
            if (op != "init" && !s.Assign) throw new FormatException("本次调用计数请先初始化，然后赋给原变量。");
            expr = op is "init" or "reset" ? amount.ToString(CultureInfo.InvariantCulture)
                : $"(function(n) assert(type(n)=='number' and n%1==0 and n>=-9007199254740991 and n<=9007199254740991,'计数必须是安全整数') " +
                  $"local v=n+(__st_c and {amount} or 0) assert(v>=-9007199254740991 and v<=9007199254740991,'计数溢出') return v end)({s.Name})";
        }
        return $"(function(__st_c) assert(type(__st_c)=='boolean','计数条件必须是布尔值') return {expr} end)({condition})";
    }

    internal const string CheckList = "assert(type(t)=='table' and t~=json_null,'需要列表') " +
        "local n=0 for k in pairs(t) do n=n+1 assert(type(k)=='number' and k%1==0 and k>=1 and k<=#t,'列表下标必须连续') end " +
        "assert(n==#t,'列表存在空洞，请使用 json_null') ";

    private static string ListValue(VariableStep s)
    {
        if (s.Operation == "新建列表") return "json_array({})";
        if (s.Data?.InputType != "引用字段") throw new FormatException("请选择列表变量。");
        string source = Access(s.Input);
        string value = "nil", body;
        if (s.Operation == "长度") body = "return n";
        else if (s.Operation == "追加")
        {
            value = Value(s.RightType, s.Right);
            body = "local out=json_array(t) if v==nil then v=json_null end table.insert(out,v) return out";
        }
        else
        {
            value = s.RightType == "引用字段" ? Access(s.Right)
                : Natural(s.Right, 1, "列表下标").ToString(CultureInfo.InvariantCulture);
            body = "assert(type(v)=='number' and v%1==0 and v>=1 and v<=n,'列表下标越界：'..tostring(v)..'，长度 '..n) " +
                (s.Operation == "索引" ? "return t[v]" : "local out=json_array(t) table.remove(out,v) return out");
        }
        return $"(function(t,v) {CheckList}{body} end)({source},{value})";
    }
}
