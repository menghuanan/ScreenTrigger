using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ScreenTrigger.Contracts;
using ScreenTrigger.Host;
using ScreenTrigger.User;

internal static class Program
{
    private static readonly List<object> results = [];
    private static int failures;
    private static string output = "";
    private static JsonElement cases;
    private static readonly JsonSerializerOptions reportJson = new() { WriteIndented = true };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length >= 2 && args[0].StartsWith("flow-", StringComparison.Ordinal))
            return FlowArtifacts.Run(args);
        if (args.Length > 1 && Path.GetFileName(args[0]) == "main.py") return FaultPeer.Run(args);
        if (args.Length != 2 || args[0] is not ("types" or "config" or "protocol" or "faults" or "points" or "updates" or "assembly" or "assembly-targets" or "assembly-actions" or "execution")) return 2;
        output = Path.GetFullPath(args[1]);
        if (Directory.Exists(output)) throw new IOException("证据目录已存在。");
        Directory.CreateDirectory(output);
        using var source = JsonDocument.Parse(File.ReadAllBytes("schema/contract-cases.json"));
        cases = source.RootElement.GetProperty("cases");
        if (args[0] == "types") await TypeCases();
        if (args[0] == "updates") await ReleaseCases();
        if (args[0] == "execution")
        {
            using var vectors = JsonDocument.Parse(File.ReadAllBytes("schema/recognition-v2.cases.json"));
            foreach (var vector in vectors.RootElement.EnumerateArray())
                await Check("058/" + vector.GetProperty("id").GetString(), () => {
                    bool valid = RecognitionView.IsValid(vector.GetProperty("value"));
                    Require(valid == vector.GetProperty("expect").GetProperty("valid").GetBoolean(), "识别契约不一致");
                    return Task.FromResult<object?>(valid);
                });
            await Check("051/stop-selected-and-all", ExecutionCases.Stop);
            foreach (var kind in new[] { "script", "monitor" })
                await Check($"053/{kind}/late-response", () => ExecutionCases.Late(kind));
        }
        if (args[0] is "assembly" or "assembly-targets") await AutomationCases(true);
        if (args[0] is "assembly" or "assembly-actions") await AutomationCases(false);
        if (args[0] == "assembly") await AssemblyCases();
        if (args[0] == "points")
        {
            foreach (double scale in new[] { 1, 1.25, 1.5, 2, 3 })
                await Check($"pick/dip-{scale}", () =>
                {
                    var pixel = new PixelPoint(-200, 65);
                    var edge = new PixelPoint(-100, 140);
                    foreach (var p in new[] { pixel, edge })
                    {
                        var local = p.ToOverlayDip(scale, -300, 40);
                        if (Math.Round(local.X * scale) - 300 != p.X || Math.Round(local.Y * scale) + 40 != p.Y)
                            throw new Exception($"标签与实际物理点不一致 {p}");
                    }
                    return Task.FromResult<object?>(new { scale, pixel, edge });
                });
        }
        if (args[0] == "config") await ConfigCases();
        if (args[0] == "protocol") await ProtocolCases();
        if (args[0] == "faults") await FaultCases();
        File.WriteAllText(Path.Combine(output,"results.json"),JsonSerializer.Serialize(results,reportJson));
        Console.WriteLine($"{results.Count - failures}/{results.Count} passed");
        return failures == 0 ? 0 : 1;
    }

    private static async Task AutomationCases(bool targets)
    {
        await Check(targets ? "093-101/targets" : "102-110/actions", () =>
        {
            List<ScriptStep> rows = [];
            foreach (var op in AutomationOptions.Titles.Keys)
            {
                bool visual = op is "batch" or "priority" or "positions" or "page" or "relative" or "targetClick"
                    or "capture" or "ocr" or "release" or "png";
                if (visual != targets) continue;
                string input = op switch { "key" => "a", "sequence" => "0 a\n50 tab\n100 enter",
                    "restorePoint" => "vsavePoint", "page" => "vpositions", "ocr" or "png" or "release" => "vcapture", _ => "" };
                string mode = op switch { "key" => "按住", "positions" => "全部（分页）", _ => AutomationOptions.Modes(op).FirstOrDefault() ?? "" };
                rows.Add(new FlowStep { Kind = FlowKind.Automation, Id = FlowStep.NewId(),
                    ResultVar = AutomationOptions.HasResult(op) ? "v" + op : null,
                    Automation = new(op, ["a","b"], input, -5, 8, 12, 24, Ms: 120, Mode: mode) }.Row()
                    with { Prefix = "\n", Before = op == "sequence" ? new(PolicyMode.Custom, 20, 20) : null });
            }
            var source = ScriptAssembly.Write(rows, "");
            var parsed = ScriptAssembly.Read(source, out var tail);
            Require(parsed.Count == rows.Count && parsed.All(s => s.Flow?.Automation != null) &&
                    ScriptAssembly.Write(parsed, tail) == source, "多目标与动作步骤回读丢失");
            FlowValidator.ValidateAll(parsed);
            if (targets)
            {
                var fields = JsonDocument.Parse("""
                    [{"name":"count","value":100},{"name":"truncated","value":true},{"name":"next_page","value":"token"},
                     {"name":"data","value":[{"name":"complete","value":true},{"name":"total","value":101},{"name":"offset","value":100}]},
                     {"name":"matches","truncated":true,"value":[{"name":"1","value":[
                      {"name":"bbox","value":[{"name":"x","value":-7},{"name":"y","value":2},{"name":"width","value":4},{"name":"height","value":5}]},
                      {"name":"evidence","value":[{"name":"1","value":[{"name":"condition_id","value":"color1"},{"name":"matched","value":true}]}]}]}]}]
                    """).RootElement;
                string preview = ScreenTrigger.User.Status.RunFeedback.DebugMetrics(fields);
                Require(preview.Contains("准确总数 101") && preview.Contains("还有下一页") &&
                    preview.Contains("#101 框 (-7, 2, 4, 5)") && preview.Contains("color1 命中"), "快照丢失已保留的分页明细");
                var imageStep = new FlowStep { Kind = FlowKind.Automation, Id = FlowStep.NewId(),
                    ResultVar = "readback", Automation = new("ocr", [], "image", Mode: "子脚本参数") };
                FlowValidator.ValidateAll([imageStep.Row()]);
                Require(imageStep.Row().Source.Contains("args[\"image\"]") &&
                    imageStep.Row().Source.Contains("assert("), "子脚本未校验截图引用");
                var missing = imageStep with { Automation = new("ocr", [], "missing", Mode: "截图引用变量") };
                try { FlowValidator.ValidateAll([missing.Row()]); throw new Exception("接受了未声明的截图引用"); }
                catch (FormatException) { }
                Require(source.Contains("click_target_v2(\"a\", -5, 8, \"left\", 120, 1)") &&
                    VariableStep.FieldType("result", ".data.total") == "数值", "相对点击或统计字段生成错误");
                return Task.FromResult<object?>(source);
            }
            Require(source.Split("wait_random(").Length == 2 && source.Contains("key_up") &&
                    source.Contains("drag_targets_v2"), "动作属性生成错误");
            try { AutomationOptions.ValidatePairs(parsed); throw new Exception("未阻止未配对鼠标边沿"); }
            catch (FormatException) { }
            foreach (string invalid in new[] { "10 a\n0 b", "10 a 按下", "0 a 释放", "0 a);error()" })
            {
                try { new AutomationOptions("sequence", [], invalid).Render(new()); throw new Exception("未拒绝无效序列"); }
                catch (FormatException) { }
            }
            return Task.FromResult<object?>(source);
        });
    }

    private static async Task AssemblyCases()
    {
        await Check("115/shared-variables", () =>
        {
            VariableStep Store(string name, string scope, string op, string key, string input = "",
                string type = "文本", string revision = "", bool assign = false) =>
                new(name, name, op, input, Right: revision, RightType: revision.Contains('.') ? "引用字段" : "数值",
                    Assign: assign) { Data = new(type, Counter: key) { Scope = scope } };
            var steps = new VariableStep[] {
                Store("payload", "局部", "写入变量", "payload", "{\"nested\":[false,0,null,[]]}"),
                Store("textCopy", "局部", "读取变量", "payload"),
                Store("payload", "局部", "删除变量", "payload", assign: true),
                new("obj", "对象", "提取 JSON 值", "textCopy", "[]") { Data = new() },
                Store("before", "会话共享", "读取变量", "订单"),
                Store("saved", "会话共享", "写入变量", "订单", "obj", "引用字段", "before.revision"),
                Store("counter", "执行", "原子累加", "订单", "1", "数值"),
                Store("deleted", "执行", "删除变量", "订单", revision: "counter.revision")
            };
            var rows = steps.Select(v => v.Row() with { Prefix = "\n" }).ToList();
            string source = ScriptAssembly.Write(rows, "");
            var parsed = ScriptAssembly.Read(source, out var tail);
            FlowValidator.ValidateAll(parsed);
            Require(parsed.Select(r => r.Variable).SequenceEqual(steps) && ScriptAssembly.Write(parsed, tail) == source,
                "共享变量保存重开丢失范围、值或修订");
            var form = new[] {
                Store("initial", "局部", "写入变量", "initial", "7", "数值"),
                Store("ownCount", "执行", "原子累加", "订单", "1", "数值"),
                Store("before", "会话共享", "读取变量", "订单"),
                Store("savedState", "会话共享", "写入变量", "订单", "initial", "引用字段", "before.revision"),
                Store("removedState", "会话共享", "删除变量", "订单", revision: "savedState.revision")
            };
            var formRows = ScriptAssembly.Read(ScriptAssembly.Write(form.Select(v => v.Row() with { Prefix = "\n" }).ToList(), ""));
            FlowValidator.ValidateAll(formRows);
            string[] Choices(int at, string scope, string key) => DataOptions.RevisionChoices(formRows, at,
                FlowValidator.CollectVisibleVariables(formRows, at), scope, key);
            Require(Choices(3, "会话共享", "订单").SequenceEqual(["before.revision"]) &&
                Choices(4, "会话共享", "订单").SequenceEqual(["savedState.revision", "before.revision"]) &&
                Choices(4, "执行", "订单").SequenceEqual(["ownCount.revision"]) &&
                Choices(4, "会话共享", "其他").Length == 0, "修订候选必须匹配作用域、键和插入位置");
            foreach (var invalid in new[] {
                Store("a", "局部", "原子累加", "a", "1", "数值"),
                Store("a", "执行", "原子累加", "n", "0.5", "数值"),
                Store("a", "会话共享", "原子累加", "n", "9007199254740992", "数值"),
                Store("a", "执行", "写入变量", "k", "x", revision: "-1"),
                Store("a", "会话共享", "读取变量", new string('中', 43))
            })
            {
                try { invalid.Source(); throw new Exception("接受了无效共享变量步骤"); }
                catch (FormatException) { }
            }
            string writer = source + "\nobj.nested[1]=true; saved.value.nested[1]=true" +
                "\nassert(payload==nil and counter.value==1 and not deleted.present and deleted.revision==2)" +
                "\nreturn {before.present,saved.revision,saved.type}";
            File.WriteAllText(Path.Combine(output, "shared-writer.lua"), writer);
            return Task.FromResult<object?>(writer);
        });
        await Check("111-117/data-tools", () =>
        {
            var steps = new VariableStep[] {
                new("textValue", "输入", "文本", "{\"中\":[false]}"),
                new("item", "解析", "提取 JSON 值", "textValue", "[\"中\",1]") { Data = new() },
                new("seen", "存在", "JSON 路径存在", "textValue", "[\"中\",1]") { Data = new() },
                new("night", "跨日", "区间判断", "23:00:00", Right: "01:00:00", RightType: "文本")
                    { Data = new("文本") { Scope = "UTC" } },
                new("first", "读取", "读取变量") { Data = new("文本", Counter: "a") { Scope = "持久化" } },
                new("saved", "保存", "写入变量", "item", Right: "first.revision", RightType: "引用字段")
                    { Data = new(Counter: "a") { Scope = "持久化" } },
                new("total", "累加", "原子累加", "1") { Data = new("数值", Counter: "n") { Scope = "会话共享" } }
            };
            var rows = steps.Select(v => v.Row() with { Prefix = "\n" }).ToList();
            string source = ScriptAssembly.Write(rows, "");
            var parsed = ScriptAssembly.Read(source, out var tail);
            FlowValidator.ValidateAll(parsed);
            Require(parsed.Count == rows.Count && parsed.All(s => s.Variable != null) &&
                ScriptAssembly.Write(parsed, tail) == source && source.Contains("parse_json_v2") &&
                source.Contains("wall_time_v2") && source.Contains("variable_v2('persistent'"), "数据步骤回读不一致");
            var move = new AutomationOptions("move", [], X: 300, Y: -400) { PixelsPerSecond = 250 };
            Require(move.Render(new()).Contains("y+(-400), 2)") && (move with { X = 0, Y = 0 }).Render(new()) == "do end",
                "速度换算或零位移错误");
            foreach (double speed in new[] { 0, -1, 99, double.NaN })
            {
                try { (move with { PixelsPerSecond = speed }).Render(new()); throw new Exception("接受了非法速度"); }
                catch (FormatException) { }
            }
            string Save(string name) => new AutomationOptions("savePoint", []).Render(new() { ResultVar = name });
            string Restore(string name) => new AutomationOptions("restorePoint", [], name).Render(new());
            string script = source + "\nlocal firstPoint=" + Save("firstPoint") +
                "\nlocal secondPoint=" + Save("secondPoint") + "\n" + move.Render(new()) +
                "\n" + Restore("secondPoint") + "\n" + Restore("firstPoint") +
                "\nreturn {seen,item,saved.value,saved.revision,total.value}";
            File.WriteAllText(Path.Combine(output, "data-tools.lua"), script);
            File.WriteAllText(Path.Combine(output, "reject-point.lua"), Restore("missingPoint"));
            return Task.FromResult<object?>(script);
        });
        await Check("089-092/sampling", () =>
        {
            var region = new FlowRegion(-120, 0, 100, 10);
            var samples = new FlowStep[]
            {
                new() { Kind = FlowKind.WaitColor, Id = "c89", ResultVar = "colorWait",
                    Sampling = new("disappear", 5, "#FF0010", -80, 8) },
                new() { Kind = FlowKind.WaitChange, Id = "c90", ResultVar = "changed", Region = region,
                    Sampling = new("tolerant", 4, Reference: "previous", Threshold: 1.5) },
                new() { Kind = FlowKind.WaitStable, Id = "c91", ResultVar = "stable", TimeoutSec = 3,
                    Sampling = new("exact", Duration: 0.5) },
                new() { Kind = FlowKind.Progress, Id = "c92", ResultVar = "bar", Region = region,
                    Sampling = new("left", 3, "#00FF00") }
            };
            var source = string.Join("\n", samples.Select(s => s.Source()));
            var read = ScriptAssembly.Read(source);
            Require(read.Select(r => r.Flow).SequenceEqual(samples), "采样步骤重开丢失");
            FlowValidator.ValidateAll(read);
            Require(ScriptAssembly.UsesResults(source) && ScriptAssembly.OcrUsage(source) == (false, false)
                && source.Contains("point={x=-80,y=8}") && source.Contains("threshold=1.5")
                && source.Contains("duration=0.5") && source.Contains("color={r=0,g=255,b=0}"), "采样源码无效");
            foreach (var field in new[] { "progress_percent", "change_percent", "stable_ms" })
                Require(VariableStep.FieldType("result", ".data." + field) == "数值", "统计字段无法比较");
            var snapshot = JsonSerializer.SerializeToElement(new object[] {
                new { name = "data", value = new[] { new { name = "progress_percent", value = 37 } } },
                new { name = "matches", value = new[] { new { name = "1", value = new[] { new { name = "confidence", value = 0.96 } } } } }
            });
            Require(ScreenTrigger.User.Status.RunFeedback.DebugMetrics(snapshot).Trim() == "进度 37% · 首个候选分数 0.96",
                "调试预览混淆了分数与进度");
            foreach (var bad in new[] { samples[3] with { Region = null },
                samples[1] with { Sampling = new("exact", 2) },
                samples[0] with { Sampling = new("appear", 0, "0);stop_script()") } })
            {
                try { bad.Source(); throw new Exception("未拒绝无效采样选项"); }
                catch (FormatException) { }
            }
            return Task.FromResult<object?>(source);
        });
        await Check("084-088/variables", () => Task.FromResult<object?>(VariableCases.Write(output)));
        const string sample = "中文ñ🙂\n\"\\\t\u0001\"); stop_script() --";
        foreach (var action in ScreenTrigger.User.ScriptAssembly.Actions)
            await Check("assembly/" + action.Name, () => {
                var values = action.Fields.Select(f => f.Kind switch {
                    ScreenTrigger.User.FieldKind.Text => sample, ScreenTrigger.User.FieldKind.Target => "fixture-id",
                    ScreenTrigger.User.FieldKind.Milliseconds => "0.01", _ => f.Initial }).ToArray();
                var step = action.Create(values);
                var restored = ScreenTrigger.User.ScriptAssembly.Read(step.Source).Single();
                Require(restored.Action == action && restored.Values.SequenceEqual(values), step.Source);
                return Task.FromResult<object?>(new { step.Source });
            });
        await Check("assembly/custom-source", () => {
            const string raw = "-- before\r\nlocal text = [=[\r\nwait(666)\r\n]=]\r\nlocal function run(x)\r\n  if x then wait ( 1e-3 ); else type_text('yes') end\r\nend\r\nclick_at(-10, 12); return text -- after\r\n";
            var steps = ScriptAssembly.Read(raw, out var tail);
            Require(ScriptAssembly.Write(steps,tail) == raw && steps.Count(s => s.Action != null) == 3, "Mixed Lua lost content or actions");
            int i = steps.FindIndex(s => s.Title == "等待");
            Require(steps[i].Depth == 2 && steps[i].Values[0] == "1", "Nested timing");
            var prior = steps[i];
            steps[i] = prior.Action!.Create(["25"], prior);
            Require(ScriptAssembly.Write(steps,tail) == raw.Replace("1e-3","0.025"), "Edited adjacent code");
            var expression = ScriptAssembly.Read("click_at(x, y); wait(.25); type_text [=[two\nlines]=]");
            Require(expression.Count == 3 && expression[0].Action == null && expression[1].Values[0] == "250" && expression[2].Source.Contains("two"), "Expression boundary");
            return Task.FromResult<object?>(new { steps = steps.Select(s => s.Title) });
        });
        await Check("assembly/recording-four-actions", () => {
            const string pt = "{version=1,scope=\"region\",strategy=\"relative\",reference_width=800,reference_height=600,x=199,y=150}";
            const string path = "{" + pt + "," + pt + "," + pt + "}";
            const string keys = "{{offset_ms=0,down=true,key=\"ctrl\"},{offset_ms=20,down=true,scan_code=30,extended=false},{offset_ms=53,down=false,scan_code=30,extended=false},{offset_ms=61,down=false,key=\"ctrl\"}}";
            const string raw = "wait(0.000)\nclick_anchor("+pt+",\"left\",1,72)\ndrag_anchor("+path+",301)\nscroll_anchor("+pt+",-120)\nrecorded_keys(\"region\","+keys+")\n";
            var steps = ScriptAssembly.Read(raw, out var tail);
            Require(steps.Count == 5 && steps.All(s => s.Action != null) && ScriptAssembly.Write(steps,tail) == raw, "Recording did not translate");
            var drag = steps[2]; var values = (string[])drag.Values.Clone();
            values[0] = values[0].Replace("199 150","299 250"); steps[2] = drag.Action!.Create(values,drag);
            var key = steps[4]; values = (string[])key.Values.Clone(); values[1] = values[1].Replace("53 抬起", "55 抬起");
            steps[4] = key.Action!.Create(values,key);
            Require(ScriptAssembly.Write(steps,tail) == raw.Replace(path,path.Replace("x=199,y=150","x=299,y=250")).Replace("offset_ms=53","offset_ms=55"), "Recording edits changed other fields");
            var point = RecordingPoint.Parse("region relative 101 51 0 0");
            Require(point.FromScreen(-100,75,-200,25,201,101) == (50,25), "Scaled point with negative desktop origin");
            return Task.FromResult<object?>(new { titles = steps.Select(s => s.Title), path = drag.Values[0], keys = key.Values[1] });
        });
        await Check("assembly/065-067", () => {
            VariableStep[] items = [
                new("r", "按钮", "文字定位", "确定"),
                new("caption", "文字", "引用字段", "r.matches[1].text"),
                new("center", "坐标", "引用字段", "r.matches[1].center.x"),
                new("score", "分数", "大于等于", "r.matches[1].confidence", Right:"0.9"),
                new("ok", "已命中", "并且", "r.found", Right:"score", RightType:"引用字段"),
                new("n", "零", "数值", "0"), new("n", "修改", "数值", "2", Assign:true),
                new("less", "大小", "小于", "n", Right:"10"),
                new("flag", "假", "布尔", "false"), new("nothing", "空", "文本"),
                new("array", "数组", "空数组"), new("quoted", "引号", "文本", sample)
            ];
            string source = "-- r 注释\n" + string.Join("\n", items.Select(v => v.Source())) + "\ncustom('r')";
            var rows = ScriptAssembly.Read(source, out string tail);
            VariableStep.Validate(rows);
            Require(rows.Take(items.Length).Select(r => r.Variable).SequenceEqual(items), "Variable metadata lost");
            Require(ScriptAssembly.Write(rows, tail) == source && source.Split("find_text_v2(").Length == 2, "Duplicate OCR");
            VariableStep.Rename(rows, "r", "button");
            string changed = ScriptAssembly.Write(rows, tail);
            Require(changed.Contains("-- r 注释") && changed.EndsWith("custom('r')") &&
                    rows[1].Variable?.Input == "button.matches[1].text", "Unsafe rename");
            void Reject(Action edit)
            {
                try { edit(); } catch (FormatException) { return; }
                throw new InvalidOperationException("Invalid managed edit accepted");
            }
            Reject(() => (items[0] with { Name="end" }).Source());
            Reject(() => VariableStep.Validate([items[1].Row()]));
            Reject(() => VariableStep.Validate([items[0].Row(), (items[1] with { Input="r.matches.text" }).Row()]));
            Reject(() => VariableStep.Validate([new VariableStep("n", "文字", "文本", "2").Row(), items[7].Row()]));
            Reject(() => VariableStep.Validate([items[0].Row() with { Depth=1 }]));
            Reject(() => VariableStep.Rename(ScriptAssembly.Read(source+"\nlog(r)"), "r", "other"));
            Require(ScriptAssembly.OcrUsage(source) == (true,false) &&
                    ScriptAssembly.OcrUsage("ocr_v2(nil,nil,nil,true)") == (true,true), "Incorrect TXT detection");
            return Task.FromResult<object?>(new { source, changed });
        });
        await Check("assembly/ocr-output-detection", () => {
            Require(ScriptAssembly.OcrUsage("-- ocr(nil,nil,nil,true)\nlog('ocr(nil,nil,nil,true)')") == (false,false), "Read OCR from comment or string");
            Require(ScriptAssembly.OcrUsage("local b = ocr(nil, nil, nil, false)") == (true,false), "Read-only OCR");
            Require(ScriptAssembly.OcrUsage("if yes then local b=ocr(image(),{x=3,y=4},nil, true ) end") == (true,true), "Nested export");
            Require(ScriptAssembly.OcrUsage("ocr(nil,nil,'chosen-model',true)") == (false,true), "Explicit model prompted for a default");
            return Task.FromResult<object?>(new { matches = 4 });
        });
        await Check("assembly/action-with-policy", () => {
            var click = ScriptAssembly.Actions.First(a => a.First == "click_at");
            var clickPolicy = new ActionPolicySpec(
                PolicyMode.Custom, 30, 90,
                PolicyMode.Custom, -10, 15, 20, -25,
                PolicyMode.Custom, -3, 3, -4, 4);
            var wrapped = click.Create(["120", "240", "left", "1"], policy: clickPolicy);
            Require(wrapped.Source.Contains("action_with_policy(") && wrapped.Policy == clickPolicy, wrapped.Source);
            var parsed = ScriptAssembly.Read(wrapped.Source).Single();
            Require(parsed.Action == click && parsed.Policy == clickPolicy && parsed.Values.SequenceEqual(["120", "240", "left", "1"]), "Policy click_at roundtrip");

            var unwrapped = click.Create(["120", "240", "left", "1"], parsed, new ActionPolicySpec());
            Require(!unwrapped.Source.Contains("action_with_policy") && unwrapped.Policy == null, unwrapped.Source);

            const string wrappedAnchor = "action_with_policy({version=1,delay_ms={10,40},offset=false},\"click_anchor\",{version=1,scope=\"window\",strategy=\"relative\",reference_width=800,reference_height=600,x=50,y=60},\"left\",1,0)";
            var anchorStep = ScriptAssembly.Read(wrappedAnchor).Single();
            Require(anchorStep.Action?.First == "click_anchor" && anchorStep.Policy?.DelayMode == PolicyMode.Custom && anchorStep.Policy.OffsetMode == PolicyMode.Disabled, "Anchor policy roundtrip");

            var keyAction = ScriptAssembly.Actions.First(a => a.First == "press_key");
            bool rejected = false;
            try { new ActionPolicySpec(CurveMode: PolicyMode.Custom).Validate(false, false); }
            catch (FormatException) { rejected = true; }
            Require(rejected && keyAction.Create(["enter"], policy: new ActionPolicySpec(DelayMode: PolicyMode.Custom, DelayMin: 5, DelayMax: 10)).Source.Contains("action_with_policy("), "Key policy applicability");

            const string surroundingPrefix = "-- leading comment\r\nif ready then -- inner\r\n  local ok = custom(); ";
            const string surroundingSuffix = "; wait(200); return ok -- tail\r\nend\r\n";
            string baseSource = surroundingPrefix + "click_at(10, 20, \"left\", 1)" + surroundingSuffix;
            var seq = ScriptAssembly.Read(baseSource, out string endTail);
            int idx = seq.FindIndex(s => s.Action?.First == "click_at");
            Require(idx >= 0 && seq[idx].Depth > 0 && seq[idx].Prefix == "; ", "Nested context parsed");

            var p1 = new ActionPolicySpec(DelayMode: PolicyMode.Custom, DelayMin: 15, DelayMax: 45);
            var added = seq[idx].Action!.Create(seq[idx].Values, seq[idx], p1);
            Require(added.Prefix == seq[idx].Prefix && added.Depth == seq[idx].Depth && added.Boundary == seq[idx].Boundary && added.Label == seq[idx].Label,
                "Adding policy lost Prefix/Depth/Boundary/Label");
            seq[idx] = added;
            string afterAdd = ScriptAssembly.Write(seq, endTail);
            Require(afterAdd == surroundingPrefix + added.Source + surroundingSuffix, "Adding policy corrupted surrounding Lua: " + afterAdd);

            var seq2 = ScriptAssembly.Read(afterAdd, out string endTail2);
            int idx2 = seq2.FindIndex(s => s.Action?.First == "click_at");
            var p2 = new ActionPolicySpec(DelayMode: PolicyMode.Custom, DelayMin: 25, DelayMax: 60, OffsetMode: PolicyMode.Disabled);
            var modified = seq2[idx2].Action!.Create(seq2[idx2].Values, seq2[idx2], p2);
            Require(modified.Prefix == seq2[idx2].Prefix && modified.Depth == seq2[idx2].Depth && modified.Boundary == seq2[idx2].Boundary && modified.Label == seq2[idx2].Label,
                "Modifying policy lost Prefix/Depth/Boundary/Label");
            seq2[idx2] = modified;
            string afterModify = ScriptAssembly.Write(seq2, endTail2);
            Require(afterModify == surroundingPrefix + modified.Source + surroundingSuffix, "Modifying policy corrupted surrounding Lua: " + afterModify);

            var seq3 = ScriptAssembly.Read(afterModify, out string endTail3);
            int idx3 = seq3.FindIndex(s => s.Action?.First == "click_at");
            var removed = seq3[idx3].Action!.Create(seq3[idx3].Values, seq3[idx3], new ActionPolicySpec());
            Require(removed.Policy == null && removed.Prefix == seq3[idx3].Prefix && removed.Depth == seq3[idx3].Depth && removed.Boundary == seq3[idx3].Boundary && removed.Label == seq3[idx3].Label,
                "Removing policy lost Prefix/Depth/Boundary/Label");
            seq3[idx3] = removed;
            string afterRemove = ScriptAssembly.Write(seq3, endTail3);
            Require(afterRemove == surroundingPrefix + "click_at(10, 20, \"left\", 1)" + surroundingSuffix, "Removing policy corrupted surrounding Lua: " + afterRemove);

            return Task.FromResult<object?>(new { wrapped.Source, preserved_bytes = true });
        });
        await Check("assembly/068-byte-preserving-transaction", () => {
            const string before = "wait(1); -- eol\r\n\t-- keep\n\treturn true\r\n  ";
            var rows = ScriptAssembly.Read(before, out var tail);
            var added = new FlowStep { Kind = FlowKind.Hotkey, Id = "managed", Keys = ["s"] }.Row();
            ScriptAssembly.InsertSteps(rows, ref tail, 1, 0, [added]);
            var after = ScriptAssembly.Write(rows, tail);
            Require(after.Replace(added.Source + "\r\n", "") == before, "插入改变了旧字节");
            Require(ScriptAssembly.Read(after)[1].Flow?.Id == "managed", "快捷键标识丢失");
            Require(ScriptAssembly.MergeEditorText(before, "log(1)\r" + before.ReplaceLineEndings("\r")) ==
                "log(1)\r\n" + before, "Lua 切换破坏原换行");
            var marker = added.Source.Replace("]] ", "]]");
            Require(ScriptAssembly.Write(ScriptAssembly.Read(marker, out var t), t) == marker, "标记空格被重写");
            return Task.FromResult<object?>(new { before, after });
        });
        await Check("assembly/068-move-and-rollback", () => {
            const string block = "for i = 1, 2 do\n  if i == 1 then\n    wait(0.01)\n  end\nend";
            const string prefix = "-- keep\ncustom_unknown(1)\n";
            const string tail = "; -- trailing\n  ";
            string source = prefix + block + "\nwait(0.02)" + tail;
            var rows = ScriptAssembly.Read(source, out string trailing);
            var (down, at) = ScriptAssembly.MoveBlock(rows, 1, 1);
            string moved = ScriptAssembly.Write(down, trailing);
            Require(at == 2 && moved == prefix + "wait(0.02)\n" + block + tail, "068 split the nested block on move");
            var (back, original) = ScriptAssembly.MoveBlock(down, at, -1);
            Require(original == 1 && ScriptAssembly.Write(back, trailing) == source, "068 reverse move changed bytes");

            const string branches = "if true then\n  wait(1)\nelseif false then\n  wait(2)\nelse\n  wait(3)\nend";
            var arms = ScriptAssembly.Read(branches, out string suffix);
            FlowValidator.ValidateAll(arms);
            var rejected = new List<string>();
            foreach (var (index, direction) in new[] { (1, 1), (3, -1), (3, 1), (5, -1) })
            {
                try { ScriptAssembly.MoveBlock(arms, index, direction); }
                catch (FormatException ex) when (ex.Message.Contains("分支槽位", StringComparison.Ordinal))
                {
                    rejected.Add($"{index}/{direction}");
                    Require(ScriptAssembly.Write(arms, suffix) == branches, "068 rejection changed original");
                    continue;
                }
                throw new InvalidDataException($"068 crossed a branch at {index}/{direction}");
            }
            return Task.FromResult<object?>(new { source, moved, rejected, restored = ScriptAssembly.Write(back, trailing) });
        });
        await Check("assembly/075-jump-scope", () => {
            var label = new FlowStep { Kind = FlowKind.Label, Id = "dst", LabelName = "outside" };
            var jump = new FlowStep { Kind = FlowKind.Goto, Id = "jump", LabelName = "outside", TargetId = label.Id };
            var rows = new List<ScriptStep> { jump.Row(), label.Row() with { Prefix = "\n" } };
            string tail = "";
            ScriptAssembly.InsertSteps(rows, ref tail, 1, 0, [new ScriptStep(null, [], "wait(0.1)")]);
            FlowValidator.Reconcile(rows);
            FlowValidator.ValidateAll(rows);
            Require(rows.Count == 3 && rows[0].Flow?.TargetId == rows[2].Flow?.Id && rows[2].Flow?.Id == "dst",
                "075 insertion retargeted jump");
            string crossed = "local function inner()\n  " + jump.Row().Source + "\nend\n" + label.Row().Source;
            var invalid = ScriptAssembly.Read(crossed);
            Require(invalid.Count(r => r.Flow?.Kind is FlowKind.Goto or FlowKind.Label) == 2, "075 missing managed nodes");
            try { FlowValidator.ValidateAll(invalid); }
            catch (FormatException ex) when (ex.Message.Contains("跨函数边界", StringComparison.Ordinal))
            {
                return Task.FromResult<object?>(new { inserted = ScriptAssembly.Write(rows, tail), crossed, rejection = ex.Message });
            }
            throw new InvalidDataException("075 allowed jump out of function");
        });
        await Check("assembly/068-083-flow-and-blocks", () => {
            // 068: 2-level nested If inside For, duplicate -> unique IDs, ContinueAnchor remapped, surrounding unknown Lua preserved
            var outerFor = new FlowStep { Kind = FlowKind.For, Id = "for1", LoopId = "for1", CountMode = "literal", CountLiteral = "2", IndexVar = "i" };
            var innerIf = new FlowStep { Kind = FlowKind.If, Id = "if1", Condition = new ConditionExpr("and", [new ConditionClause("等于", "i", "数值", "1")]) };
            var contStep = new FlowStep { Kind = FlowKind.Continue, Id = "cont1", LoopId = "for1" };
            var endLine = new ScriptStep(null, [], "end") { Label = "结束", Boundary = true, Prefix = "\n" };
            var initialSteps = new List<ScriptStep>
            {
                new(null, [], "custom_unknown('preserve', 1)") { Label = "Lua 代码", Prefix = "-- keep comment\r\n" },
                outerFor.Row() with { Prefix = "\n", Depth = 0 },
                innerIf.Row() with { Prefix = "\n  ", Depth = 1 },
                contStep.Row() with { Prefix = "\n    ", Depth = 2 },
                endLine with { Depth = 1, Prefix = "\n  " },
                endLine with { Depth = 0, Prefix = "\n" }
            };
            FlowValidator.Reconcile(initialSteps);
            FlowValidator.ValidateAll(initialSteps);
            string builtSrc = ScriptAssembly.Write(initialSteps, "; -- trailing untouched\r\n");
            var parsed = ScriptAssembly.Read(builtSrc, out string parsedTail);
            Require(ScriptAssembly.Write(parsed, parsedTail) == builtSrc && builtSrc.StartsWith("-- keep comment\r\ncustom_unknown('preserve', 1)", StringComparison.Ordinal), "068 prefix roundtrip");

            var (fStart, fEnd) = ScriptAssembly.BlockSpan(parsed, 1);
            var duped = ScriptAssembly.DuplicateBlock(parsed, fStart, fEnd);
            var forIds = duped.Where(s => s.Flow?.Kind == FlowKind.For).Select(s => s.Flow!.LoopId).ToArray();
            var anchorIds = duped.Where(s => s.Flow?.Kind == FlowKind.ContinueAnchor).Select(s => s.Flow!.LoopId).ToArray();
            Require(forIds.Length == 2 && forIds[0] != forIds[1] && anchorIds.Distinct().Count() == 2 && anchorIds[0] == forIds[0] && anchorIds[1] == forIds[1], "068/073 duplicated loop/continue IDs collided");

            var lineMap = FlowValidator.BuildLineMap(duped);
            Require(lineMap.Count == duped.Count && lineMap[1].StartLine >= 2, "068 LineMap failed");

            // 068 & 072: moving Break outside loop throws & preserves steps
            var forBrk = new List<ScriptStep>
            {
                new FlowStep { Kind = FlowKind.For, Id = "fb1", LoopId = "fb1", CountMode = "literal", CountLiteral = "3" }.Row() with { Depth = 0 },
                new FlowStep { Kind = FlowKind.Break, Id = "bk1" }.Row() with { Prefix = "\n  ", Depth = 1 },
                new(null, [], "end") { Boundary = true, Prefix = "\n", Depth = 0 }
            };
            bool rejected = false;
            try { ScriptAssembly.MoveBlock(forBrk, 1, -1); } catch (FormatException) { rejected = true; }
            Require(rejected, "072 allowed moving break outside loop");

            // 070: Negative For count rejected
            bool negForRejected = false;
            try { new FlowStep { Kind = FlowKind.For, Id = "neg", LoopId = "neg", CountMode = "literal", CountLiteral = "-2" }.RenderBody(); }
            catch (FormatException) { negForRejected = true; }
            Require(negForRejected, "070 accepted negative loop count");

            // 073: Repeat forward local before continue rejected
            var repBad = new List<ScriptStep>
            {
                new FlowStep { Kind = FlowKind.Repeat, Id = "rp1", LoopId = "rp1" }.Row() with { Depth = 0 },
                new FlowStep { Kind = FlowKind.Continue, Id = "c_bad", LoopId = "rp1" }.Row() with { Prefix = "\n  ", Depth = 1 },
                new VariableStep("x", "X", "数值", "1").Row() with { Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.ContinueAnchor, Id = "ca1", LoopId = "rp1" }.Row() with { Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.RepeatUntil, Id = "ru1", PairId = "rp1", LoopId = "rp1", Condition = new ConditionExpr("and", [new ConditionClause("等于", "x", "数值", "1")]) }.Row() with { Prefix = "\n", Depth = 0 }
            };
            bool badLocalJumpRejected = false;
            try { FlowValidator.ValidateAll(repBad); } catch (FormatException) { badLocalJumpRejected = true; }
            Require(badLocalJumpRejected, "073 allowed forward jump over local before repeat until");

            // 075: Label/Goto rename sync, delete protection, forward-into-block rejection & duplicate remapping
            var lbl = new FlowStep { Kind = FlowKind.Label, Id = "lbl_stable", LabelName = "step_a" };
            var gt = new FlowStep { Kind = FlowKind.Goto, Id = "gt_stable", TargetId = "lbl_stable", LabelName = "step_a" };
            var lblSteps = new List<ScriptStep>
            {
                lbl.Row() with { Depth = 0 },
                new ScriptStep(null, [], "wait(0.05)") { Prefix = "\n", Depth = 0 },
                gt.Row() with { Prefix = "\n", Depth = 0 }
            };
            lblSteps[0] = (lbl with { LabelName = "step_renamed" }).Row(lblSteps[0]);
            FlowValidator.Reconcile(lblSteps);
            Require(lblSteps[2].Flow?.LabelName == "step_renamed" && lblSteps[2].Source.Contains("goto step_renamed"), "075 Goto did not follow stable Label rename");
            bool delProtected = false;
            try { ScriptAssembly.CanDeleteRange(lblSteps, 0, 0); } catch (FormatException) { delProtected = true; }
            Require(delProtected, "075 deleted label still referenced by goto");
            var dupLabelBlock = ScriptAssembly.DuplicateBlock(lblSteps, 0, 2);
            Require(dupLabelBlock[3].Flow?.Id != lbl.Id && dupLabelBlock[5].Flow?.TargetId == dupLabelBlock[3].Flow?.Id, "075 Duplicate did not remap internal goto/label");

            // 068: lossless insert (comment once, EOL comment, semicolon, trailing whitespace, CRLF, rollback, hotkey stable ID)
            const string insBase = "wait(1)\n-- keep once\nreturn true\n\n  ";
            var insSteps = ScriptAssembly.Read(insBase, out string insTail);
            string insCandTail = insTail;
            var insWait = new VariableStep("v_ins", "V", "数值", "1").Row();
            ScriptAssembly.InsertSteps(insSteps, ref insCandTail, 1, 0, [insWait]);
            string insWritten = ScriptAssembly.Write(insSteps, insCandTail);
            Require(insWritten.Split("-- keep once").Length == 2 && insWritten.EndsWith("return true\n\n  ", StringComparison.Ordinal),
                "068 comment duplicated or trailing whitespace lost: " + insWritten);

            const string crlfSemi = "wait(1); -- eol\r\nreturn true\r\n";
            var crlfSteps = ScriptAssembly.Read(crlfSemi, out string crlfTail);
            string crlfCandTail = crlfTail;
            ScriptAssembly.InsertSteps(crlfSteps, ref crlfCandTail, 1, 0, [new VariableStep("v2", "V2", "数值", "2").Row()]);
            string crlfWritten = ScriptAssembly.Write(crlfSteps, crlfCandTail);
            Require(crlfWritten.Contains("\r\n", StringComparison.Ordinal) && crlfWritten.Split("-- eol").Length == 2,
                "068 CRLF or EOL comment broken: " + crlfWritten);

            const string plainHkLua = "hotkey(\"ctrl\", \"s\"); -- hk eol\r\nreturn true\r\n";
            var plainHkRead = ScriptAssembly.Read(plainHkLua, out string plainHkTail);
            Require(plainHkRead.Count == 2 && plainHkRead[0].Flow?.Kind == FlowKind.Hotkey && plainHkRead[0].Flow?.PlainSource == true
                    && ScriptAssembly.Write(plainHkRead, plainHkTail) == plainHkLua, "068 plain hotkey modified");
            var hkDelay = new ActionPolicySpec(DelayMode: PolicyMode.Custom, DelayMin: 10, DelayMax: 30);
            plainHkRead[0] = plainHkRead[0].Flow!.Row(plainHkRead[0], hkDelay);
            string hkWithPol = ScriptAssembly.Write(plainHkRead, plainHkTail);
            Require(hkWithPol.Contains("action_with_policy({version=1,delay_ms={10,30}}, \"hotkey\", \"ctrl\", \"s\"); -- hk eol\r\nreturn true\r\n", StringComparison.Ordinal),
                "068/078 policy add on plain hotkey corrupted EOL comment or CRLF");
            plainHkRead = ScriptAssembly.Read(hkWithPol, out plainHkTail);
            plainHkRead[0] = (plainHkRead[0].Flow! with { PlainSource = true }).Row(plainHkRead[0], new ActionPolicySpec());
            Require(ScriptAssembly.Write(plainHkRead, plainHkTail) == plainHkLua, "068 policy remove on hotkey failed roundtrip");

            // 068 candidate validation failure rollback preserves original source/steps/trailing
            string snapBeforeFail = ScriptAssembly.Write(crlfSteps, crlfTail);
            var badCandidate = crlfSteps.ToList();
            badCandidate.Insert(0, new FlowStep { Kind = FlowKind.Break, Id = "bad_brk" }.Row() with { Depth = 0 });
            bool rollbackCaught = false;
            try { FlowValidator.Reconcile(badCandidate); FlowValidator.ValidateAll(badCandidate); } catch (FormatException) { rollbackCaught = true; }
            Require(rollbackCaught && ScriptAssembly.Write(crlfSteps, crlfTail) == snapBeforeFail, "068 failed candidate validation corrupted base");

            // 069: If/ElseIf variable scope isolation
            var ifOuter = new List<ScriptStep>
            {
                new VariableStep("outer", "O", "文本", "go").Row() with { Depth = 0 },
                new FlowStep { Kind = FlowKind.If, Id = "if_a", Condition = new ConditionExpr("and", [new ConditionClause("等于", "outer", "文本", "go")]) }.Row() with { Prefix = "\n", Depth = 0 },
                new VariableStep("inner_only", "I", "数值", "7").Row() with { Prefix = "\n  ", Depth = 1 },
                new VariableStep("outer", "Shadow", "数值", "99").Row() with { Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.ElseIf, Id = "elif_a", Condition = new ConditionExpr("and", [new ConditionClause("等于", "outer", "文本", "go")]) }.Row() with { Prefix = "\n", Depth = 0 },
                new(null, [], "end") { Boundary = true, Prefix = "\n", Depth = 0 }
            };
            FlowValidator.ValidateAll(ifOuter);
            Require(FlowValidator.FindEnclosingIfHeader(ifOuter, 4) == 1, "069 FindEnclosingIfHeader failed");
            var atElse = FlowValidator.CollectVisibleVariables(ifOuter, 4, branchCondition: true);
            Require(!atElse.ContainsKey("inner_only") && atElse["outer"] == "文本", "069 候选泄漏");
            var ifLeak = ifOuter.ToList();
            ifLeak[4] = (ifLeak[4].Flow! with { Condition = new ConditionExpr("and", [new ConditionClause("等于", "inner_only", "数值", "7")]) }).Row(ifLeak[4]);
            bool leakRejected = false;
            try { FlowValidator.ValidateAll(ifLeak); } catch (FormatException) { leakRejected = true; }
            Require(leakRejected, "069 allowed ElseIf to reference If-branch local");

            // 077: Switch single valid case, 3 distinct cases, two switches isolated, duplicate numeric literals point to 2nd case
            var swVar = new VariableStep("s", "S", "文本", "done").Row() with { Depth = 0 };
            List<ScriptStep> BuildSwitchBlock(string pid, params (string Type, string Val)[] cases)
            {
                var list = new List<ScriptStep>
                {
                    new FlowStep { Kind = FlowKind.Switch, Id = pid, PairId = pid, SwitchSourceMode = "var", SwitchVar = "s" }.Row() with { Prefix = "\n", Depth = 0 },
                    new FlowStep { Kind = FlowKind.SwitchEval, Id = pid + "_e", PairId = pid, SwitchSourceMode = "var", SwitchVar = "s" }.Row() with { Prefix = "\n  ", Depth = 1 },
                };
                for (int idx = 0; idx < cases.Length; idx++)
                {
                    list.Add(new FlowStep
                    {
                        Kind = FlowKind.SwitchCase, Id = $"{pid}_c{idx}", PairId = pid,
                        CaseType = cases[idx].Type, CaseValue = cases[idx].Val, IsFirstBranch = idx == 0
                    }.Row() with { Prefix = "\n  ", Depth = 1 });
                }
                list.Add(new FlowStep { Kind = FlowKind.SwitchDefault, Id = pid + "_d", PairId = pid, IsFirstBranch = cases.Length == 0 }.Row() with { Prefix = "\n  ", Depth = 1 });
                list.Add(new FlowStep { Kind = FlowKind.SwitchIfEnd, Id = pid + "_ie", PairId = pid }.Row() with { Prefix = "\n  ", Depth = 1 });
                list.Add(new(null, [], "end") { Boundary = true, Prefix = "\n", Depth = 0 });
                return list;
            }
            var oneCase = new List<ScriptStep> { swVar };
            oneCase.AddRange(BuildSwitchBlock("sw_one", ("文本", "done")));
            FlowValidator.Reconcile(oneCase);
            FlowValidator.ValidateAll(oneCase);
            var firstArm = oneCase.ToList();
            firstArm.Insert(4, new ScriptStep(null, [], "wait(1)") { Prefix = "\n    ", Depth = 2 });
            FlowValidator.ValidateAll(firstArm);
            bool crossedSwitch = false;
            try { ScriptAssembly.MoveBlock(firstArm, 4, -1); }
            catch (FormatException ex) when (ex.Message.Contains("分支槽位", StringComparison.Ordinal))
            { crossedSwitch = true; }
            Require(crossedSwitch, "077 moved a statement ahead of the first Case");
            var copied = ScriptAssembly.DuplicateBlock(firstArm, 1, firstArm.Count - 1);
            var switches = copied.Where(r => r.Flow?.Kind == FlowKind.Switch).Select(r => r.Flow!.Id).ToArray();
            Require(switches.Length == 2 && switches.Distinct().Count() == 2 &&
                switches.All(id => copied.Count(r => r.Flow is { Kind: FlowKind.SwitchCase, IsFirstBranch: true }
                    && r.Flow.PairId == id) == 1), "077 Switch copy shares branch ownership");

            var threeCases = new List<ScriptStep> { swVar };
            threeCases.AddRange(BuildSwitchBlock("sw_three_1", ("文本", "done"), ("文本", "missed"), ("数值", "1")));
            threeCases.AddRange(BuildSwitchBlock("sw_three_2", ("文本", "done"), ("布尔", "true")));
            FlowValidator.Reconcile(threeCases);
            FlowValidator.ValidateAll(threeCases);

            // 077 deleting first SwitchCase promotes second SwitchCase to IsFirstBranch=true; deleting all cases promotes Default
            int firstCaseIdx = threeCases.FindIndex(s => s.Flow?.Id == "sw_three_1_c0");
            var minusFirstCase = ScriptAssembly.DeleteRange(threeCases, firstCaseIdx, firstCaseIdx);
            FlowValidator.Reconcile(minusFirstCase);
            FlowValidator.ValidateAll(minusFirstCase);
            var promotedCase = minusFirstCase.First(s => s.Flow?.Id == "sw_three_1_c1");
            Require(promotedCase.Flow?.IsFirstBranch == true && promotedCase.Source.Contains("if __st_sw_sw_three_1 == ", StringComparison.Ordinal),
                "077 deleting first SwitchCase failed to promote 2nd case to if");
            int nextCase1 = minusFirstCase.FindIndex(s => s.Flow?.Id == "sw_three_1_c1");
            var minusSecond = ScriptAssembly.DeleteRange(minusFirstCase, nextCase1, nextCase1);
            int nextCase2 = minusSecond.FindIndex(s => s.Flow?.Id == "sw_three_1_c2");
            var onlyDefault = ScriptAssembly.DeleteRange(minusSecond, nextCase2, nextCase2);
            FlowValidator.Reconcile(onlyDefault);
            FlowValidator.ValidateAll(onlyDefault);
            Require(onlyDefault.First(s => s.Flow?.Id == "sw_three_1_d").Source.Contains("if true then", StringComparison.Ordinal),
                "077 deleting all cases failed to promote SwitchDefault");

            var dupSwitch = new List<ScriptStep>
            {
                new VariableStep("s", "S", "数值", "1").Row() with { Depth = 0 },
                new FlowStep { Kind = FlowKind.Switch, Id = "sw1", PairId = "sw1", SwitchSourceMode = "var", SwitchVar = "s" }.Row() with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.SwitchEval, Id = "se1", PairId = "sw1", SwitchSourceMode = "var", SwitchVar = "s" }.Row() with { Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.SwitchCase, Id = "sc1", PairId = "sw1", CaseType = "数值", CaseValue = "1", IsFirstBranch = true }.Row() with { Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.SwitchCase, Id = "sc2", PairId = "sw1", CaseType = "数值", CaseValue = "1.0", IsFirstBranch = false }.Row() with { Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.SwitchIfEnd, Id = "sie1", PairId = "sw1" }.Row() with { Prefix = "\n  ", Depth = 1 },
                new(null, [], "end") { Boundary = true, Prefix = "\n", Depth = 0 }
            };
            string dupMsg = "";
            try { FlowValidator.ValidateAll(dupSwitch); } catch (FormatException ex) { dupMsg = ex.Message; }
            Require(dupMsg.Contains("第 5 步", StringComparison.Ordinal) && dupMsg.Contains("1.0", StringComparison.Ordinal) && dupMsg.Contains("重复的同类型"),
                "077 expected error on 2nd case (step 5): " + dupMsg);

            // 078..083: Hotkey, FindText, ClickText, WaitTarget, WaitText, VisualAssert roundtrip + OcrUsage
            var flowActions = new[]
            {
                new FlowStep { Kind = FlowKind.Hotkey, Id = "hk1", Keys = ["ctrl", "shift", "s"] }.Row(),
                new FlowStep { Kind = FlowKind.FindText, Id = "ft1", TextQuery = "确定", MatchMode = "contains", Region = new(10, 20, 100, 40), MinConfidence = 0.85, MatchIndex = 2, Granularity = "block", ResultVar = "ft" }.Row(),
                new FlowStep { Kind = FlowKind.ClickText, Id = "ct1", TextQuery = "确定", MatchMode = "exact", OffsetX = 2, OffsetY = -3, Button = "left", Clicks = 2, Region = new(-20, 10, 80, 30), ResultVar = "ct" }.Row(),
                new FlowStep { Kind = FlowKind.WaitTarget, Id = "wt1", WaitMode = "disappear", TargetIdInput = "t-load", TimeoutSec = 5, IntervalSec = 0.1, ResultVar = "wt" }.Row(),
                new FlowStep { Kind = FlowKind.WaitText, Id = "wtx1", WaitMode = "appear", TextQuery = "完成", MatchMode = "exact", Region = new(-20, 10, 80, 30), TimeoutSec = 2, IntervalSec = 0.2, MinConfidence = 0.9, MatchIndex = 1, ResultVar = "wtx" }.Row(),
                new FlowStep { Kind = FlowKind.VisualAssert, Id = "va1", AssertMode = "saved", Condition = new ConditionExpr("and", [new ConditionClause("为真", "ct.found")]), Message = "未点到确定" }.Row(),
                new FlowStep { Kind = FlowKind.VisualAssert, Id = "va2", AssertMode = "text", TextQuery = "完成", MatchMode = "exact", Region = new(-10, 5, 60, 20), MinConfidence = 0.8, AssertExpect = "min_confidence", Message = "置信度不足" }.Row(),
            };
            Require(!flowActions[1].Source.Contains("region={", StringComparison.Ordinal) && flowActions[1].Source.Contains(", {x=10,y=20,width=100,height=40}, {", StringComparison.Ordinal),
                "079 find_text_v2 placed region in options");
            Require(flowActions[2].Source.Contains("region={x=-20,y=10,width=80,height=30}", StringComparison.Ordinal) && flowActions[2].Source.Contains("clicks=2", StringComparison.Ordinal),
                "080 click_text_v2 missing options.region or clicks=2");
            Require(!flowActions[4].Source.Contains("region={", StringComparison.Ordinal) && flowActions[4].Source.Contains("0.2, {x=-20,y=10,width=80,height=30}, {min_confidence=0.9", StringComparison.Ordinal),
                "082 wait_for_text_v2 leaked region into options: " + flowActions[4].Source);
            Require(!flowActions[6].Source.Contains("region={", StringComparison.Ordinal) && flowActions[6].Source.Contains("find_text_v2(\"完成\", \"exact\", {x=-10,y=5,width=60,height=20}, {min_confidence=0.8})", StringComparison.Ordinal),
                "083 VisualAssert leaked region into options: " + flowActions[6].Source);
            Require(ActionPolicyCodec.Supports("click_text_v2", out bool cv, out bool off) && cv && off, "click_text_v2 policy support missing");
            string flowLua = string.Join("\n", flowActions.Select(s => s.Source));
            var flowRead = ScriptAssembly.Read(flowLua);
            Require(flowRead.Count == flowActions.Length && flowRead.All(s => s.Flow != null) && flowRead[0].Flow?.Id == "hk1", "078..083 flow steps or hotkey Id lost on Read");
            Require(ScriptAssembly.OcrUsage(flowLua) == (true, false) && ScriptAssembly.UsesResults(flowLua), "079..082 OcrUsage/UsesResults mismatch");
            var policyClick = flowActions[2].Flow!.Row(policy: new ActionPolicySpec(DelayMode: PolicyMode.Custom,
                OffsetMode: PolicyMode.Disabled)).Source;
            Require(policyClick.Contains("action_with_policy(") && ScriptAssembly.UsesResults(policyClick)
                && ScriptAssembly.OcrUsage(policyClick) == (true, false)
                && ScriptAssembly.Read(policyClick).Single().Flow?.Kind == FlowKind.ClickText,
                "080 policy-wrapped click must request the model and v2 capability without TXT");
            foreach (string unrelated in new[] { "-- " + policyClick, "log('click_text_v2')",
                "action_with_policy({version=1},'type_text','click_text_v2')",
                "other.action_with_policy({version=1},'click_text_v2','确定')" })
                Require(!ScriptAssembly.UsesResults(unrelated) && ScriptAssembly.OcrUsage(unrelated) == (false, false),
                    "080 unrelated string or method treated as a text click");
            FlowStep.ValidateHotkeyKeys(["S"]);
            FlowStep.ValidateHotkeyKeys(["Ctrl", "Shift", "alt", "win", "S"]);
            foreach (string[] invalid in new string[][] { [], ["ctrl", "CTRL"], ["unknown"], ["K"] })
            {
                bool rejectedCombo = false;
                try { FlowStep.ValidateHotkeyKeys(invalid); } catch (FormatException) { rejectedCombo = true; }
                Require(rejectedCombo, "078 invalid hotkey accepted: " + string.Join("+", invalid));
            }
            Require(ScriptAssembly.Read("hotkey('K')").Single().Flow == null,
                "078 non-ASCII key silently converted to an executable ASCII key");
            FlowStep[] optionalBindings = [
                new() { Kind = FlowKind.CallScript, Id = "sub", ScriptId = "child" },
                flowActions[2].Flow!, flowActions[3].Flow!, flowActions[4].Flow!
            ];
            foreach (var binding in optionalBindings)
            {
                string ignored = (binding with { ResultVar = "", ResultAssign = false }).RenderBody();
                Require(!ignored.StartsWith("local "), $"{binding.Kind} cannot omit optional result");
                foreach (var invalid in new[] { ("bad-name", false), ("end", false), ("", true) })
                {
                    bool invalidBinding = false;
                    try { _ = (binding with { ResultVar = invalid.Item1, ResultAssign = invalid.Item2 }).RenderBody(); }
                    catch (FormatException) { invalidBinding = true; }
                    Require(invalidBinding, $"{binding.Kind} silently dropped invalid result binding");
                }
            }
            bool invalid6Keys = false;
            try { FlowStep.ValidateHotkeyKeys(["ctrl", "shift", "alt", "win", "a", "b"]); } catch (FormatException) { invalid6Keys = true; }
            Require(invalid6Keys, "078 allowed 6 hotkey keys");

            // 071/082 Item 08: nested WaitUntil PairId isolation
            var ready = new ConditionExpr("and", [new ConditionClause("为真", "ready")]);
            var outer = new FlowStep { Kind = FlowKind.WaitUntil, Id = "wu1", PairId = "wu1", TimeoutMs = 2000, IntervalMs = 50, Condition = ready };
            var inner = outer with { Id = "wu2", PairId = "wu2", TimeoutMs = 1000, IntervalMs = 20 };
            var nestedWait = new List<ScriptStep> { new VariableStep("ready", "R", "布尔", "false").Row() };
            var body = ScriptAssembly.BuildWaitUntilSequence(inner, 2, [
                new FlowStep { Kind = FlowKind.Continue, Id = "inner_continue", LoopId = "wu2" }.Row() with { Prefix = "\n        " }
            ]);
            body[0] = body[0] with { Prefix = "\n    -- keep inner\n    " };
            body.Add(new ScriptStep(null, [], "log(\"after_inner\")") { Prefix = "\n    " });
            body.Add(new FlowStep { Kind = FlowKind.Continue, Id = "outer_continue", LoopId = "wu1" }.Row() with { Prefix = "\n    " });
            nestedWait.AddRange(ScriptAssembly.BuildWaitUntilSequence(outer, 0, body));
            nestedWait[1] = nestedWait[1] with { Prefix = "\n" };
            FlowValidator.Reconcile(nestedWait);
            FlowValidator.ValidateAll(nestedWait);
            var afterWu1Read = ScriptAssembly.Read(ScriptAssembly.Write(nestedWait, ""));
            Require(afterWu1Read.Count == nestedWait.Count && afterWu1Read.Any(s => s.Source.Contains("after_inner")), "071 nested WaitUntil lost inner/sibling steps");
            var innerSpan = ScriptAssembly.BlockSpan(nestedWait, nestedWait.FindIndex(s => s.Flow?.Id == "wu2"));
            var innerRemoved = ScriptAssembly.DeleteRange(nestedWait, innerSpan.Start, innerSpan.End);
            FlowValidator.Reconcile(innerRemoved);
            FlowValidator.ValidateAll(innerRemoved);
            Require(innerRemoved.Any(s => s.Source.Contains("after_inner")) && innerRemoved.Any(s => s.Flow is { Kind: FlowKind.WaitWhileEnd, PairId: "wu1" }),
                "071 deleting inner WaitUntil corrupted outer WaitUntil tail");

            // 071/082 Item 08: editing outer WaitUntil (preserving inner WaitUntil + Continue + trailing log) via UI rebuild helper
            var rebuildWaitCopy = nestedWait.ToList();
            int wu1HeadIdx = rebuildWaitCopy.FindIndex(s => s.Flow?.Id == "wu1");
            var wu1Prior = rebuildWaitCopy[wu1HeadIdx].Flow!;
            var wu1Updated = wu1Prior with
            {
                IntervalMs = 80,
                TimeoutMs = 3000,
                ResultVar = "wuOut",
                ResultAssign = false,
                OnTimeout = "stop",
                TimeoutReason = "nested_timeout"
            };
            ScriptAssembly.RebuildWaitUntilBlock(rebuildWaitCopy, wu1HeadIdx, wu1Prior, wu1Updated);
            FlowValidator.Reconcile(rebuildWaitCopy);
            FlowValidator.ValidateAll(rebuildWaitCopy);
            string rebuiltWuLua = ScriptAssembly.Write(rebuildWaitCopy, "");
            var rebuiltWuRead = ScriptAssembly.Read(rebuiltWuLua, out _);
            Require(rebuiltWuLua.Contains("-- keep inner") && rebuiltWuRead.Count(s => s.Flow?.Kind == FlowKind.ContinueAnchor) == 2 && rebuiltWuRead.Any(s => s.Flow?.Id == "wu2") && rebuiltWuRead.Any(s => s.Source.Contains("after_inner"))
                    && rebuiltWuRead.Any(s => s.Flow?.Kind == FlowKind.WaitTimeoutStop && s.Source.Contains("nested_timeout")),
                "071/082 RebuildWaitUntilBlock lost inner WaitUntil or trailing steps or ResultVar/TimeoutStop");

            // RebuildTimedLoopBlock preserves nested steps on timed While -> edited While
            var whPrior = new FlowStep { Kind = FlowKind.While, Id = "wh_edit", PairId = "wh_edit", LoopId = "wh_edit", TimeoutMs = 400, IntervalMs = 20,
                Condition = new ConditionExpr("and", [new ConditionClause("为真", "ready")]) };
            var timedLoop = new List<ScriptStep>
            {
                new VariableStep("ready", "R", "布尔", "true").Row() with { Depth = 0 },
                new FlowStep { Kind = FlowKind.TimedLoopDo, Id = "whd", PairId = "wh_edit" }.Row() with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.TimedLoopClock, Id = "whc", PairId = "wh_edit", TimeoutMs = 400 }.Row() with { Prefix = "\n  ", Depth = 1 },
                whPrior.Row() with { Prefix = "\n  ", Depth = 1 },
                new ScriptStep(null, [], "log(\"loop_body\")") { Prefix = "\n    ", Depth = 2 },
                new FlowStep { Kind = FlowKind.TimedLoopWait, Id = "whw", PairId = "wh_edit", LoopId = "wh_edit", IntervalMs = 20, Condition = whPrior.Condition }.Row() with { Prefix = "\n    ", Depth = 2 },
                new(null, [], "end") { Boundary = true, Prefix = "\n  ", Depth = 1 },
                new(null, [], "end") { Boundary = true, Prefix = "\n", Depth = 0 },
            };
            timedLoop[5] = timedLoop[5] with { Prefix = "\r\n    -- keep pacing\r\n    " };
            FlowValidator.Reconcile(timedLoop);
            FlowValidator.ValidateAll(timedLoop);
            ScriptAssembly.RebuildTimedLoopBlock(timedLoop, timedLoop.FindIndex(s => s.Flow?.Id == "wh_edit"), whPrior, whPrior with { IntervalMs = 60, TimeoutMs = 900 });
            FlowValidator.Reconcile(timedLoop);
            FlowValidator.ValidateAll(timedLoop);
            Require(timedLoop.Any(s => s.Source.Contains("loop_body")) && timedLoop.Any(s => s.Flow?.Kind == FlowKind.TimedLoopWait && s.Flow.IntervalMs == 60),
                "071 RebuildTimedLoopBlock failed");
            Require(timedLoop[5].Flow?.Id == "whw" && timedLoop[5].Prefix == "\r\n    -- keep pacing\r\n    " &&
                    timedLoop[2].Flow?.Id == "whc", "071 clock or pacing identity drift");

            // 075 Item 09: handwritten 3-token ::label:: conflict detection & HasExecutableAfter
            bool rawDupRejected = false;
            try
            {
                FlowValidator.ValidateAll([
                    new ScriptStep(null, [], "::raw_a::") { Depth = 0 },
                    new ScriptStep(null, [], "wait(0.1)") { Prefix = "\n", Depth = 0 },
                    new ScriptStep(null, [], "::raw_a::;") { Prefix = "\n", Depth = 0 },
                ]);
            }
            catch (FormatException) { rawDupRejected = true; }
            Require(rawDupRejected, "075 missed 3-token raw ::label:: duplicate");

            bool rawVsManaged1 = false, rawVsManaged2 = false;
            try
            {
                FlowValidator.ValidateAll([
                    new ScriptStep(null, [], "::raw_a::") { Depth = 0 },
                    new FlowStep { Kind = FlowKind.Label, Id = "lbl_r1", LabelName = "raw_a" }.Row() with { Prefix = "\n", Depth = 0 },
                ]);
            }
            catch (FormatException ex) { rawVsManaged1 = ex.Message.Contains("手写 Lua 标签", StringComparison.Ordinal); }
            try
            {
                FlowValidator.ValidateAll([
                    new FlowStep { Kind = FlowKind.Label, Id = "lbl_r2", LabelName = "raw_a" }.Row() with { Depth = 0 },
                    new ScriptStep(null, [], "::raw_a::") { Prefix = "\n", Depth = 0 },
                ]);
            }
            catch (FormatException ex) { rawVsManaged2 = ex.Message.Contains("手写 Lua 标签", StringComparison.Ordinal); }
            Require(rawVsManaged1 && rawVsManaged2, "075 bidirectional managed vs 3-token raw ::label:: conflict missed");

            // Strings/comments with ::label:: must NOT trigger false conflict
            FlowValidator.ValidateAll([
                new ScriptStep(null, [], "-- ::raw_a::") { Depth = 0 },
                new ScriptStep(null, [], "local tagStr = \"::raw_a::\"") { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.Label, Id = "lbl_r3", LabelName = "raw_a" }.Row() with { Prefix = "\n", Depth = 0 },
            ]);

            // Forward jump before local over label followed only by handwritten ::raw_tail::; succeeds; with executable code fails
            FlowValidator.ValidateAll([
                new FlowStep { Kind = FlowKind.Goto, Id = "gt_tail", TargetId = "lbl_tail", LabelName = "tail_target" }.Row() with { Depth = 0 },
                new VariableStep("loc_mid", "L", "数值", "1").Row() with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.Label, Id = "lbl_tail", LabelName = "tail_target" }.Row() with { Prefix = "\n", Depth = 0 },
                new ScriptStep(null, [], "::raw_tail::;") { Prefix = "\n", Depth = 0 },
            ]);
            bool rawExecAfterRejected = false;
            try
            {
                FlowValidator.ValidateAll([
                    new FlowStep { Kind = FlowKind.Goto, Id = "gt_tail2", TargetId = "lbl_tail2", LabelName = "tail_target2" }.Row() with { Depth = 0 },
                    new VariableStep("loc_mid", "L", "数值", "1").Row() with { Prefix = "\n", Depth = 0 },
                    new FlowStep { Kind = FlowKind.Label, Id = "lbl_tail2", LabelName = "tail_target2" }.Row() with { Prefix = "\n", Depth = 0 },
                    new ScriptStep(null, [], "::raw_tail:: local z = 2") { Prefix = "\n", Depth = 0 },
                ]);
            }
            catch (FormatException) { rawExecAfterRejected = true; }
            Require(rawExecAfterRejected, "075 HasExecutableAfter failed to catch executable token after raw ::label::");

            return Task.FromResult<object?>(new { scope = "068-083", count = flowRead.Count });
        });
        await Check("assembly/all-16-cards-roundtrip", () => {
            static ScriptRow MakeScriptRow(string id, string name, params object[] parameters) =>
                new(JsonSerializer.SerializeToElement(new { id, name, revision = 1, parameters }));
            var scriptsList = new[]
            {
                MakeScriptRow("sub-076", "FlowChild")
            };
            const string anchorPt = "{version=1,scope=\"region\",strategy=\"relative\",reference_width=800,reference_height=600,x=120,y=80}";
            var steps = new List<ScriptStep>
            {
                new VariableStep("btnHit", "按钮", "文字定位", "加载中").Row() with { Depth = 0 },
                new VariableStep("flag", "标志", "布尔", "false").Row() with { Prefix = "\n", Depth = 0 },
                new VariableStep("flagOk", "判断", "是缺值", "btnHit").Row() with { Prefix = "\n", Depth = 0 },
                // 070 For + 073 Continue + 072 Break
                new FlowStep { Kind = FlowKind.For, Id = "for16", CountMode = "literal", CountLiteral = "3", IndexVar = "idx" }.Row() with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.If, Id = "if_c16", Condition = new ConditionExpr("and", [new ConditionClause("等于", "idx", "数值", "1")]) }.Row() with { Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.Continue, Id = "cont16", LoopId = "for16" }.Row() with { Prefix = "\n    ", Depth = 2 },
                new(null, [], "end") { Boundary = true, Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.Break, Id = "brk16" }.Row() with { Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.ContinueAnchor, Id = "ca_for16", LoopId = "for16" }.Row() with { Prefix = "\n  ", Depth = 1 },
                new(null, [], "end") { Boundary = true, Prefix = "\n", Depth = 0 },
                // 069 If / ElseIf / Else + 074 Stop in gated branch
                new FlowStep { Kind = FlowKind.If, Id = "if16", Condition = new ConditionExpr("and", [new ConditionClause("为真", "btnHit.found")]) }.Row() with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.StopScript, Id = "stop16", StopReason = "abort_path" }.Row() with { Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.ElseIf, Id = "elif16", Condition = new ConditionExpr("and", [new ConditionClause("为真", "flag")]) }.Row() with { Prefix = "\n", Depth = 0 },
                new ScriptStep(null, [], "wait(0.02)") { Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.Else, Id = "else16" }.Row() with { Prefix = "\n", Depth = 0 },
                new ScriptStep(null, [], "wait(0.03)") { Prefix = "\n  ", Depth = 1 },
                new(null, [], "end") { Boundary = true, Prefix = "\n", Depth = 0 },
            };
            // 071 While, Repeat, WaitUntil (via real UI sequence builders)
            var whSeq = ScriptAssembly.BuildWhileOrRepeatSequence(new FlowStep
            {
                Kind = FlowKind.While, Id = "wh16", PairId = "wh16", LoopId = "wh16", TimeoutMs = 500, IntervalMs = 20,
                Condition = new ConditionExpr("and", [new ConditionClause("为真", "flag")])
            }, 0, []);
            whSeq[0] = whSeq[0] with { Prefix = "\n" };
            steps.AddRange(whSeq);
            var rpSeq = ScriptAssembly.BuildWhileOrRepeatSequence(new FlowStep
            {
                Kind = FlowKind.Repeat, Id = "rp16", PairId = "rp16", LoopId = "rp16", TimeoutMs = 400, IntervalMs = 15,
                Condition = new ConditionExpr("and", [new ConditionClause("为假", "flag")])
            }, 0, []);
            rpSeq[0] = rpSeq[0] with { Prefix = "\n" };
            steps.AddRange(rpSeq);
            var wuSeq = ScriptAssembly.BuildWaitUntilSequence(new FlowStep
            {
                Kind = FlowKind.WaitUntil, Id = "wu16", PairId = "wu16", LoopId = "wu16", TimeoutMs = 600, IntervalMs = 25,
                ResultVar = "wu16Res", Condition = new ConditionExpr("and", [new ConditionClause("为真", "btnHit.found")])
            }, 0, []);
            wuSeq[0] = wuSeq[0] with { Prefix = "\n" };
            steps.AddRange(wuSeq);
            steps.AddRange([
                // 075 Label + Goto + 076 CallScript + 077 Switch
                new FlowStep { Kind = FlowKind.Label, Id = "lbl16", LabelName = "step_retry" }.Row() with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.CallScript, Id = "cs16", ScriptId = "sub-076", ResultVar = "subOut" }.Row() with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.Switch, Id = "sw16", PairId = "sw16", SwitchSourceMode = "var", SwitchVar = "subOut" }.Row() with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.SwitchEval, Id = "sw16_e", PairId = "sw16", SwitchSourceMode = "var", SwitchVar = "subOut" }.Row() with { Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.SwitchCase, Id = "sw16_c1", PairId = "sw16", CaseType = "文本", CaseValue = "retry", IsFirstBranch = true }.Row() with { Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.Goto, Id = "gt16", TargetId = "lbl16", LabelName = "step_retry" }.Row() with { Prefix = "\n    ", Depth = 2 },
                new FlowStep { Kind = FlowKind.SwitchCase, Id = "sw16_c2", PairId = "sw16", CaseType = "文本", CaseValue = "ok", IsFirstBranch = false }.Row() with { Prefix = "\n  ", Depth = 1 },
                new ScriptStep(null, [], "log(\"ok\")") { Prefix = "\n    ", Depth = 2 },
                new FlowStep { Kind = FlowKind.SwitchDefault, Id = "sw16_d", PairId = "sw16", IsFirstBranch = false }.Row() with { Prefix = "\n  ", Depth = 1 },
                new ScriptStep(null, [], "log(\"default\")") { Prefix = "\n    ", Depth = 2 },
                new FlowStep { Kind = FlowKind.SwitchIfEnd, Id = "sw16_ie", PairId = "sw16" }.Row() with { Prefix = "\n  ", Depth = 1 },
                new(null, [], "end") { Boundary = true, Prefix = "\n", Depth = 0 },
                // 078..083 + legacy click_anchor + 074 ReturnValue
                new FlowStep { Kind = FlowKind.Hotkey, Id = "hk16", Keys = ["ctrl", "k"] }.Row() with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.FindText, Id = "ft16", TextQuery = "确定", MatchMode = "exact", ResultVar = "ftRes" }.Row() with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.ClickText, Id = "ct16", TextQuery = "确定", MatchMode = "exact", OffsetX = 1, OffsetY = 2, ResultVar = "ctRes" }
                    .Row(policy: new ActionPolicySpec(DelayMode: PolicyMode.Custom, DelayMin: 10, DelayMax: 20)) with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.WaitTarget, Id = "wt16", WaitMode = "appear", TargetIdInput = "t-1", TimeoutSec = 3, IntervalSec = 0.2, ResultVar = "wtRes" }.Row() with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.WaitText, Id = "wtx16", WaitMode = "disappear", TextQuery = "加载中", MatchMode = "exact", TimeoutSec = 4, IntervalSec = 0.2, ResultVar = "wtxRes" }.Row() with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.VisualAssert, Id = "va16_saved", AssertMode = "saved", Condition = new ConditionExpr("and", [new ConditionClause("为真", "ctRes.found")]), Message = "未命中确定" }.Row() with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.VisualAssert, Id = "va16_text", AssertMode = "text", TextQuery = "完成", MatchMode = "exact", AssertExpect = "found", Message = "缺少完成" }.Row() with { Prefix = "\n", Depth = 0 },
                new ScriptStep(null, [], $"click_anchor({anchorPt}, \"left\", 1)") { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.ReturnValue, Id = "ret16", ReturnMode = "var", ReturnValue = "subOut" }.Row() with { Prefix = "\n", Depth = 0 },
            ]);
            FlowValidator.Reconcile(steps);
            FlowValidator.ValidateAll(steps, scriptsList);
            string gen1 = ScriptAssembly.Write(steps, "");
            // Simulate "switch to Lua -> manually edit unrelated statement & CRLF -> switch back to Assembly -> edit -> save/reopen"
            string manualHeader = "-- unrelated manual header\r\nlocal userNote = \"keep_me\"; wait(0.01)\r\n";
            string manualTrailer = "\r\n-- unrelated trailer\r\n";
            string luaEdited = manualHeader + gen1.Replace("\n", "\r\n") + manualTrailer;
            var reloaded = ScriptAssembly.Read(luaEdited, out string tailEdited);
            Require(reloaded.Count >= steps.Count + 2, "all-16-cards missing manual steps on Read");
            int ftIdx = reloaded.FindIndex(s => s.Flow?.Id == "ft16");
            int ctIdx = reloaded.FindIndex(s => s.Flow?.Id == "ct16");
            int swCaseIdx = reloaded.FindIndex(s => s.Flow?.Id == "sw16_c2");
            reloaded[ftIdx] = (reloaded[ftIdx].Flow! with { TextQuery = "确认修改" }).Row(reloaded[ftIdx]);
            reloaded[ctIdx] = (reloaded[ctIdx].Flow! with { OffsetX = 4 }).Row(reloaded[ctIdx]);
            reloaded[swCaseIdx] = (reloaded[swCaseIdx].Flow! with { CaseValue = "done_v2" }).Row(reloaded[swCaseIdx]);
            FlowValidator.Reconcile(reloaded);
            FlowValidator.ValidateAll(reloaded, scriptsList);
            string gen2 = ScriptAssembly.Write(reloaded, tailEdited);
            Require(gen2.StartsWith(manualHeader, StringComparison.Ordinal) && gen2.EndsWith(manualTrailer, StringComparison.Ordinal),
                "all-16-cards lost manual header/trailer or CRLF after Assembly re-edit");
            Require(gen2.Contains("确认修改", StringComparison.Ordinal) && gen2.Contains("done_v2", StringComparison.Ordinal) && gen2.Contains("click_anchor(", StringComparison.Ordinal),
                "all-16-cards did not persist edits or legacy click_anchor");
            var reopened = ScriptAssembly.Read(gen2, out string tailReopened);
            Require(tailReopened == manualTrailer && reopened[ftIdx].Flow?.TextQuery == "确认修改" && reopened[ctIdx].Flow?.OffsetX == 4,
                "all-16-cards reopen drift");

            // Real Assembly-generated Stage2 executable chain ("加载中 -> 确定 -> 完成" + Switch + Hotkey + ReturnValue)
            var stageScripts = new[]
            {
                MakeScriptRow("child-stage2", "Stage2Child", new { name = "target", type = "string", required = true, @default = (object?)null })
            };
            var childClickStep = new FlowStep { Kind = FlowKind.ClickText, Id = "ct_s2", TextQuery = "确定", MatchMode = "exact", ResultVar = "clickRes" }.Row() with { Depth = 0 };
            var childFinStep = new FlowStep { Kind = FlowKind.FindText, Id = "ft_s2", TextQuery = "完成", MatchMode = "exact", ResultVar = "finRes" }.Row() with { Prefix = "\n", Depth = 0 };
            var childChainSteps = new List<ScriptStep>
            {
                childClickStep,
                childFinStep,
                new FlowStep { Kind = FlowKind.If, Id = "if_s2c", Condition = new ConditionExpr("and", [
                    new ConditionClause("为真", "clickRes.found"),
                    new ConditionClause("为真", "clickRes.dispatch.dispatched", RightAllowCustom: false, LeftAllowCustom: true),
                    new ConditionClause("为真", "finRes.found")
                ]) }.Row() with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.ReturnValue, Id = "ret_s2c_ok", ReturnMode = "文本", ReturnValue = "done" }.Row() with { Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.Else, Id = "el_s2c" }.Row() with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.ReturnValue, Id = "ret_s2c_miss", ReturnMode = "文本", ReturnValue = "missed" }.Row() with { Prefix = "\n  ", Depth = 1 },
                new(null, [], "end") { Boundary = true, Prefix = "\n", Depth = 0 }
            };
            FlowValidator.Reconcile(childChainSteps);
            FlowValidator.ValidateAll(childChainSteps, stageScripts);
            string childGenLua = ScriptAssembly.Write(childChainSteps, "");
            Require(ScriptAssembly.Read(childGenLua).Count == childChainSteps.Count && childGenLua.Contains("click_text_v2(", StringComparison.Ordinal),
                "Stage2 generated child flow roundtrip failed");

            var waitGoneCond = new ConditionExpr("and", [new ConditionClause("为假", "probeLoad.found", LeftAllowCustom: true)]);
            var wuS2 = new FlowStep { Kind = FlowKind.WaitUntil, Id = "wu_s2", PairId = "wu_s2", LoopId = "wu_s2", Condition = waitGoneCond, IntervalMs = 150, TimeoutMs = 10000, OnTimeout = "continue", ResultVar = "waitRes" };
            var wuInner = new List<ScriptStep>
            {
                new FlowStep { Kind = FlowKind.FindText, Id = "ft_load_s2", TextQuery = "加载中", MatchMode = "exact", ResultVar = "probeLoad", ResultAssign = true }.Row() with { Prefix = "\n    ", Depth = 2 },
            };
            var parentStage2 = new List<ScriptStep>
            {
                new VariableStep("probeLoad", "等待加载", "文字定位", "加载中").Row() with { Depth = 0 },
                new FlowStep { Kind = FlowKind.WaitInit, Id = "wi_s2", PairId = "wu_s2", ResultVar = "waitRes" }.Row() with { Prefix = "\n", Depth = 0 },
                wuS2.Row() with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.WaitClock, Id = "wc_s2", PairId = "wu_s2" }.Row() with { Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.WaitWhile, Id = "ww_s2", PairId = "wu_s2", LoopId = "wu_s2", Condition = waitGoneCond, TimeoutMs = 10000 }.Row() with { Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.WaitAttempt, Id = "wa_s2", PairId = "wu_s2" }.Row() with { Prefix = "\n    ", Depth = 2 },
                wuInner[0],
                new FlowStep { Kind = FlowKind.WaitPacing, Id = "wp_s2", PairId = "wu_s2", Condition = waitGoneCond, IntervalMs = 150 }.Row() with { Prefix = "\n    ", Depth = 2 },
                new FlowStep { Kind = FlowKind.WaitWhileEnd, Id = "wwe_s2", PairId = "wu_s2" }.Row() with { Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.WaitResultSet, Id = "wrs_s2", PairId = "wu_s2", ResultVar = "waitRes", Condition = waitGoneCond }.Row() with { Prefix = "\n  ", Depth = 1 },
                new(null, [], "end") { Boundary = true, Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.FindText, Id = "ft_ok_s2", TextQuery = "确定", MatchMode = "exact", ResultVar = "okBtn" }.Row() with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.CallScript, Id = "cs_s2", ScriptId = "child-stage2", ResultVar = "childState",
                    CallArgs = new Dictionary<string, CallArgSpec> { ["target"] = new("string", "literal", "确定") } }.Row() with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.Switch, Id = "sw_s2", PairId = "sw_s2", SwitchSourceMode = "var", SwitchVar = "childState" }.Row() with { Prefix = "\n", Depth = 0 },
                new FlowStep { Kind = FlowKind.SwitchEval, Id = "swe_s2", PairId = "sw_s2", SwitchSourceMode = "var", SwitchVar = "childState" }.Row() with { Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.SwitchCase, Id = "swc1_s2", PairId = "sw_s2", CaseType = "文本", CaseValue = "done", IsFirstBranch = true }.Row() with { Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.Hotkey, Id = "hk_s2", Keys = ["ctrl", "shift", "s"] }.Row() with { Prefix = "\n    ", Depth = 2 },
                new FlowStep { Kind = FlowKind.ReturnValue, Id = "ret_s2_ok", ReturnMode = "布尔", ReturnValue = "true" }.Row() with { Prefix = "\n    ", Depth = 2 },
                new FlowStep { Kind = FlowKind.SwitchCase, Id = "swc2_s2", PairId = "sw_s2", CaseType = "文本", CaseValue = "missed", IsFirstBranch = false }.Row() with { Prefix = "\n  ", Depth = 1 },
                new FlowStep { Kind = FlowKind.ReturnValue, Id = "ret_s2_miss", ReturnMode = "布尔", ReturnValue = "false" }.Row() with { Prefix = "\n    ", Depth = 2 },
                new FlowStep { Kind = FlowKind.SwitchIfEnd, Id = "swie_s2", PairId = "sw_s2" }.Row() with { Prefix = "\n  ", Depth = 1 },
                new(null, [], "end") { Boundary = true, Prefix = "\n", Depth = 0 }
            };
            FlowValidator.Reconcile(parentStage2);
            FlowValidator.ValidateAll(parentStage2, stageScripts);
            string parentGenLua = ScriptAssembly.Write(parentStage2, "");
            var parentReloaded = ScriptAssembly.Read(parentGenLua, out _);
            var parentLineMap = FlowValidator.BuildLineMap(parentReloaded);
            int swCase1Idx = parentReloaded.FindIndex(s => s.Flow?.Id == "swc1_s2");
            Require(parentReloaded.Count == parentStage2.Count && parentGenLua.Contains("hotkey(\"ctrl\", \"shift\", \"s\")", StringComparison.Ordinal)
                    && parentGenLua.Contains("__st_sw_sw_s2", StringComparison.Ordinal) && parentGenLua.Contains("call_script(\"child-stage2\"", StringComparison.Ordinal)
                    && parentLineMap.Count == parentReloaded.Count && parentLineMap[swCase1Idx].StartLine > parentLineMap[0].StartLine,
                "Stage2 generated parent flow roundtrip failed");
            return Task.FromResult<object?>(new { cards_roundtripped = reopened.Count, stage2_parent_lines = parentGenLua.Split('\n').Length });
        });
    }

    private sealed class ReleaseFeed(string[] tags, System.Net.HttpStatusCode status, string? atom = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (atom != null && request.RequestUri?.AbsoluteUri == "https://github.com/menghuanan/ScreenTrigger/releases.atom")
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(atom) });
            Require(request.RequestUri!.Host == "api.github.com" && request.RequestUri.AbsolutePath == "/repos/menghuanan/ScreenTrigger/releases", "Unexpected release endpoint");
            var releases = tags.Select(tag => new { draft = tag == "v99.0.0", tag_name = tag });
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(JsonSerializer.Serialize(releases)) });
        }
    }

    private static async Task ReleaseCases()
    {
        foreach (var (name, tags, expected) in new (string, string[], string)[] {
            ("newer", ["v0.1.0-beta.10", "v0.1.0-beta.2"], "有新版本更新　v0.1.0-beta.10"),
            ("same", ["v0.1.0-beta.1+build", "v99.0.0"], "当前是最新版本。"),
            ("older", ["v0.0.9"], "当前是最新版本。"),
            ("stable", ["v0.1.0"], "有新版本更新　v0.1.0"),
            ("empty", [], "当前是最新版本。项目暂无公开发布的版本。") })
            await Check("release/" + name, async () => {
                using var client = new HttpClient(new ReleaseFeed(tags, System.Net.HttpStatusCode.OK));
                var message = await ScreenTrigger.User.ReleaseChecker.CheckAsync("0.1.0-beta.1", default, client);
                Require(message == expected, message);
                return message;
            });
        await Check("release/rate-limited-public-feed", async () => {
            const string feed = "<feed xmlns='http://www.w3.org/2005/Atom'><entry><link href='https://github.com/menghuanan/ScreenTrigger/releases/tag/v0.10.0'/></entry></feed>";
            using var client = new HttpClient(new ReleaseFeed([], System.Net.HttpStatusCode.Forbidden, feed));
            var message = await ScreenTrigger.User.ReleaseChecker.CheckAsync("0.9.9", default, client);
            Require(message == "有新版本更新　v0.10.0", message);
            return message;
        });
        await Check("release/unavailable", async () => {
            using var client = new HttpClient(new ReleaseFeed([], System.Net.HttpStatusCode.ServiceUnavailable));
            try { await ScreenTrigger.User.ReleaseChecker.CheckAsync("0.1.0-beta.1", default, client); }
            catch (HttpRequestException e) when (e.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable) { return "503"; }
            throw new Exception("Unavailable repository reported success");
        });
    }

    private static async Task Check(string name, Func<Task<object?>> test)
    {
        var start = DateTimeOffset.UtcNow;
        try
        {
            var actual = await test();
            results.Add(new { name, start, finish = DateTimeOffset.UtcNow, status = "PASS", actual });
            Console.WriteLine($"PASS {name}");
        }
        catch (Exception ex)
        {
            failures++;
            results.Add(new { name, start, finish = DateTimeOffset.UtcNow, status = "FAIL", error = ex.ToString() });
            Console.WriteLine($"FAIL {name} {ex.Message}");
        }
    }

    private static void Require(bool condition, string requirement)
    { if (!condition) throw new InvalidOperationException(requirement); }

    private static JsonElement Data(object? value) => JsonSerializer.SerializeToElement(value);
    private static async Task Until(Func<bool> condition, int ms = 5000)
    {
        var timer = Stopwatch.StartNew();
        while (!condition() && timer.ElapsedMilliseconds < ms) await Task.Delay(15);
        Require(condition(),"Timed out waiting for observable state");
    }
    private static IEnumerable<JsonElement> Shared(string kind) => cases.EnumerateArray().Where(c =>
        c.GetProperty("kind").GetString() == kind && c.GetProperty("applies_to").EnumerateArray().Any(t => t.GetString() == "csharp"));

    private static async Task TypeCases()
    {
        using var anchors = JsonDocument.Parse(File.ReadAllBytes("schema/anchor-cases.json"));
        foreach (var c in anchors.RootElement.EnumerateArray())
        {
            await Check("anchor/" + c.GetProperty("id").GetString(), () =>
            {
                JsonElement actual;
                try
                {
                    var anchor = WireContracts.Read<AnchoredPoint>(c.GetProperty("anchor"), "anchoredPoint");
                    var p = anchor.Project(WireContracts.Read<PixelRect>(c.GetProperty("rect"), "rect"));
                    actual = Data(new[] { p.X, p.Y });
                }
                catch (ContractException e) { actual = Data(e.Code); }
                Require(JsonElement.DeepEquals(actual, c.GetProperty("expected")), actual.GetRawText());
                return Task.FromResult<object?>(actual);
            });
        }
        foreach (var c in Shared("type_validation"))
        {
            await Check(c.GetProperty("id").GetString()!, () =>
            {
                string type = c.GetProperty("typeName").GetString()!;
                var value = c.GetProperty("value");
                if (c.TryGetProperty("nameOverrideLength",out var length))
                {
                    var copy = JsonNode.Parse(value.GetRawText())!;
                    copy["name"] = new string('名',length.GetInt32());
                    value = JsonSerializer.SerializeToElement(copy);
                }
                var expected = c.GetProperty("expect");
                try
                {
                    WireContracts.Validate(type,value);
                    Require(expected.GetProperty("valid").GetBoolean(),"Accepted invalid sample");
                    Type? model = type switch { "region" => typeof(Region), "target" => typeof(Target), "point" => typeof(PixelPoint),
                        "group" => typeof(Group), "script" => typeof(Script),
                        "local_rect" => typeof(PixelRect), "run_config" => typeof(RunConfig), "monitor_config" => typeof(MonitorConfig), _ => null };
                    if (model != null)
                    {
                        var decoded = value.Deserialize(model, WireContracts.Json);
                        var encoded = JsonSerializer.SerializeToElement(decoded,model,WireContracts.Json);
                        Require(JsonElement.DeepEquals(encoded,value),"Round trip changed fields");
                    }
                    return Task.FromResult<object?>(new { valid = true, type });
                }
                catch (ContractException e)
                {
                    Require(!expected.GetProperty("valid").GetBoolean() && e.Code == expected.GetProperty("code").GetString()
                        && e.Field == expected.GetProperty("field").GetString(),$"Unexpected validation {e.Code}/{e.Field}");
                    return Task.FromResult<object?>(new { valid = false, e.Code, e.Field });
                }
            });
        }
        await Check("frame-match-nested-validation",() =>
        {
            var frame = Data(new { frame_id="f1", image_ref=new { image_id="i1",width=10,height=10,format="png",sha256=new string('a',64) },
                space="screen_physical", origin=new { x=-20,y=4 },captured_at="2026-11-25T00:00:00Z",geometry_revision=0,binding_id=(string?)null });
            var match = Data(new { target_id=(string?)null,sample_no=(long?)null,space="screen_physical",bbox=new { x=-19,y=0,width=10,height=10 },
                center=new { x=-14,y=5 }, confidence=.9,geometry_revision=0,evidence=new[]{new {condition_id="c1",matched=true,confidence=.9}} });
            var f=WireContracts.Read<Frame>(frame,"frame");
            var m=WireContracts.Read<Match>(match,"match");
            Require(JsonElement.DeepEquals(frame,JsonSerializer.SerializeToElement(f,WireContracts.Json)) &&
                JsonElement.DeepEquals(match,JsonSerializer.SerializeToElement(m,WireContracts.Json)),"Frame/Match wire roundtrip");
            return Task.FromResult<object?>(new { f.FrameId,m.Center });
        });
        await Check("strict-shape-and-finite-numbers",() =>
        {
            foreach (var raw in new[]{"""{"a":null,"a":1}""","""{"nested":[1e999]}"""})
            {
                using var d=JsonDocument.Parse(raw);
                try {WireContracts.CheckJson(d.RootElement); throw new Exception("Accepted malformed value");}
                catch(ContractException) { }
            }
            foreach (var raw in new[]{"""{"x":0,"y":1,"extra":null}""","""{"x":null,"y":0}""","""{"y":0}"""})
            {
                using var d=JsonDocument.Parse(raw);
                try {WireContracts.Read<PixelPoint>(d.RootElement,"point");throw new Exception("Accepted invalid point");}
                catch(ContractException) { }
            }
            return Task.FromResult<object?>(new { rejected=5 });
        });
    }

    private static async Task Start(HostClient host)
    {
        host.Events.BeginStart();
        var state=await host.CallAsync(new {op="start"});
        Require(state.GetProperty("state").GetString()=="ready","Engine startup");
        await Until(()=>host.Events.Session!=null);
    }
    private static HostClient NewHost(string name)
    {
        Environment.SetEnvironmentVariable("SIDECAR_DATA_DIR",Path.Combine(output,name));
        return new HostClient(a=>{a();return true;});
    }

    private static async Task ConfigCases()
    {
        foreach (var c in Shared("config_patch"))
        {
            string name=c.GetProperty("id").GetString()!;
            await Check(name,async () =>
            {
                await using var host=NewHost(name);
                await Start(host);
                var before=await host.GetConfigAsync();
                Require(before.Revision==1 && before.SchemaVersion==2,"Pristine revision");
                var expected=c.GetProperty("expect");
                long rev=c.GetProperty("expectedRevision").GetInt64();
                try
                {
                    var after=c.TryGetProperty("reset",out var reset) && reset.GetBoolean()
                        ? await host.ResetConfigAsync(rev) : await host.UpdateConfigAsync(rev,c.GetProperty("patch"));
                    Require(expected.GetProperty("success").GetBoolean() && after.Revision==expected.GetProperty("revision").GetInt64(),"Unexpected config result");
                    var field=JsonSerializer.SerializeToElement(after,WireContracts.Json);
                    foreach(var part in expected.GetProperty("field").GetString()!.Split('.')) field=field.GetProperty(part);
                    Require(JsonElement.DeepEquals(field,expected.GetProperty("value")),"Patch result value");
                    return new {revision=after.Revision,field};
                }
                catch(HostException ex)
                {
                    var after=await host.GetConfigAsync();
                    Require(!expected.GetProperty("success").GetBoolean() && ex.Error.Code==expected.GetProperty("errorCode").GetString(),"Error code "+ex.Error.Code);
                    if(expected.TryGetProperty("field",out var field))
                        Require(ex.Error.Details.GetProperty("field").GetString()==field.GetString(),"Wrong config field");
                    Require(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(before),JsonSerializer.SerializeToElement(after)),"Failed patch changed config");
                    return new {ex.Error.Code,ex.Error.Details,revision=after.Revision};
                }
            });
        }
        await Check("config-restart-reset-conflict",async () =>
        {
            await using var host=NewHost("persistence");
            await Start(host);
            var patch=Data(new {recognition=new {default_frequency_hz=2.5}});
            var saved=await host.UpdateConfigAsync(1,patch);
            await host.CallAsync(new {op="stop"});
            await Start(host);
            var loaded=await host.GetConfigAsync();
            Require(saved.Revision==2 && loaded.Recognition.DefaultFrequencyHz==2.5 && loaded.Revision==2,"Saved config after restart");
            var reset=await host.ResetConfigAsync(2);
            Require(reset.Revision==3 && reset.Recognition.DefaultFrequencyHz==1,"Defaults after reset");
            return new {saved=saved.Revision,reloaded=loaded.Revision,reset=reset.Revision};
        });
        await Check("corrupt-backup-future-schema-and-racing-writes",async () =>
        {
            const string name="config-recovery";
            await using var host=NewHost(name);
            await Start(host);
            async Task<string> Write(string theme)
            {
                try { await host.UpdateConfigAsync(1,Data(new {general=new {theme}})); return "saved"; }
                catch(HostException e){return e.Error.Code;}
            }
            var attempts=await Task.WhenAll(Write("dark"),Write("light"));
            Require(attempts.Order().SequenceEqual(new[]{"CONFLICT","saved"}),"Concurrent revisions");
            await host.CallAsync(new {op="stop"});
            string path=Path.Combine(output,name,"config.json");
            await File.WriteAllTextAsync(path,"{\"revision\":1,\"revision\":2}");
            await Start(host);
            var restored=await host.GetConfigAsync();
            Require(restored.Revision==1 && restored.General.Theme=="system","Recovery did not use the last good backup");
            await host.CallAsync(new {op="stop"});
            var future=JsonNode.Parse(await File.ReadAllTextAsync(path))!;
            future["schema_version"]=99;
            future["future_only"]="keep me";
            string original=future.ToJsonString();
            await File.WriteAllTextAsync(path,original);
            await Start(host);
            foreach(var readOrWrite in new Func<Task<ConfigDocument>>[]{host.GetConfigAsync,()=>host.ResetConfigAsync(1)})
                try {await readOrWrite();throw new Exception("Future config accepted");}
                catch(HostException e) when(e.Error.Code=="SCHEMA_UNSUPPORTED"){}
            Require(await File.ReadAllTextAsync(path)==original,"Future file was changed");
            return new {attempts,recovered_revision=restored.Revision,future_schema=99,original_bytes_preserved=true};
        });
    }

    [DllImport("ntdll")] private static extern int NtSuspendProcess(nint handle);
    [DllImport("ntdll")] private static extern int NtResumeProcess(nint handle);

    private static async Task ProtocolCases()
    {
        await using var host=NewHost("engine");
        await Start(host);
        await Check("opaque-ids-query-cache-conflict",async () =>
        {
            var hello=await host.HelloAsync();
            var first=host.BeginRequest("get_config",new {});
            var second=host.BeginRequest("ping",new {});
            await Task.WhenAll(first.Completion,second.Completion);
            Require(first.Id!=second.Id && first.Session==second.Session,"Cross-window request IDs");
            var query=await host.QueryAsync(first);
            Require(query.GetProperty("status").GetString()=="completed","Query after reply");
            var opts=new { expected_revision=1,patch=new { general=new { theme="dark" } } };
            var write=host.BeginRequest("update_config",opts);
            var a=await write.Completion;
            var replay=await host.CallAsync(new {op="request",session_id=write.Session,id=write.Id,command="update_config",@params=opts});
            Require(JsonElement.DeepEquals(a,replay) && (await host.GetConfigAsync()).Revision==2,"Replayed write side effects");
            try {await host.CallAsync(new {op="request",session_id=write.Session,id=write.Id,command="ping",@params=new {}});throw new Exception("ID conflict accepted");}
            catch(HostException e) when(e.Error.Code=="CONFLICT") {}
            return new {first.Id,second_id=second.Id,write_id=write.Id,hello.ProtocolVersion,revision=2,query};
        });
        await Check("busy-32-stop-cancel-reserved",async () =>
        {
            var st=await host.CallAsync(new {op="status"});
            using var child=Process.GetProcessById(st.GetProperty("pid").GetInt32());
            Require(NtSuspendProcess(child.Handle)==0,"Suspend owned test engine");
            var pending=new List<HostRequest>();
            Task<JsonElement>? stop=null, cancel=null;
            string busy="";
            try
            {
                for(int n=0;n<32;n++) pending.Add(host.BeginRequest("get_config",new {}));
                var query=await host.QueryAsync(pending[^1]);
                for(int i=0; i<25 && query.GetProperty("status").GetString()!="pending"; i++)
                { await Task.Delay(10); query=await host.QueryAsync(pending[^1]); }
                Require(query.GetProperty("status").GetString()=="pending","Actual router pending");
                try {await host.RequestAsync("get_config",new {});throw new Exception("33rd request admitted");}
                catch(HostException e) when(e.Error.Code=="BUSY"){busy=e.Error.Code;}
                stop=host.RequestAsync("stop_script",new {execution_id="no-physical-input"});
                cancel=host.CancelAsync(pending[0]);
            }
            finally { Require(NtResumeProcess(child.Handle)==0,"Resume owned test engine"); }
            string stopResult="ok";
            try { await stop!; } catch(HostException e){stopResult=e.Error.Code;}
            Require(stopResult!="BUSY","Reserved stop capacity");
            var cancelled=await cancel!;
            var outcomes=await Task.WhenAll(pending.Select(async p=>
            {try {await p.Completion;return "ok";}catch(HostException e){return e.Error.Code;}}));
            Require(outcomes.All(s=>s is "ok" or "CANCELLED"),string.Join(",",outcomes));
            return new {count=pending.Count,busy,stopResult,cancelled,outcomes};
        });
        await Check("independent-monitor-stats-and-terminal-state",() =>
        {
            var pending = new Queue<Action>();
            var seen = new List<EngineEvent>();
            var bus = new SessionEvents(action => { pending.Enqueue(action); return true; }, () => throw new Exception("overflow"));
            using var listener = bus.Subscribe(seen.Add);
            void Send(int seq, string name, object payload) => bus.Accept(Data(new {protocol_version=1, type="event", session_id="stats", seq, name, payload}));
            Send(1, "system_ready", new {});
            Send(2, "recognition_stats", new {execution_id="a", effective_hz=1});
            Send(3, "recognition_stats", new {execution_id="b", effective_hz=5});
            Send(4, "recognition_stats", new {execution_id="a", effective_hz=10});
            while (pending.TryDequeue(out var drain)) drain();
            Send(5, "script_state_changed", new {execution_id="a", status="completed"});
            Send(6, "recognition_stats", new {execution_id="a", effective_hz=30});
            while (pending.TryDequeue(out var finish)) finish();
            var stats = seen.Where(e => e.Name == "recognition_stats").Select(e => e.Payload.GetProperty("effective_hz").GetInt32()).ToArray();
            Require(stats.SequenceEqual(new[]{5, 10}) && seen.Last().Sequence == 5, "Stats crossed roots or survived terminal state");
            return Task.FromResult<object?>(new {stats, terminal=seen.Last().Sequence});
        });
        await Check("gap-read-recovery-and-detached-window",async () =>
        {
            string session=host.Events.Session!;
            long anchor=host.Events.Sequence;
            int called=0;
            using(var stopped=host.Events.Subscribe(e=>called++)) { }
            JsonElement Frame(string sid,long seq)=>Data(new {protocol_version=1,type="event",session_id=sid,seq,name="recognition_stats",payload=new {}});
            // Inject only an event discontinuity. Recovery requests still cross the real Rust/Python transport.
            host.Events.Accept(Frame(session,anchor+3));
            host.Events.Accept(Frame("old-session",anchor+100));
            host.Events.Accept(Frame(session,anchor+2));
            await Until(()=>host.Recovered?.Sequence==anchor+3);
            Require(called==0 && host.Events.Sequence==anchor+3 && host.Recovered!.Config.Revision==2,"Recovery or detached observer");
            int changes=0;
            using var states=host.Events.Subscribe(e=>{if(e.Name=="script_state_changed") changes++;});
            JsonElement Execution(long seq,string status)=>Data(new {protocol_version=1,type="event",session_id=session,seq,name="script_state_changed",payload=new {execution_id="script-terminal",status}});
            host.Events.Accept(Execution(anchor+4,"completed"));
            host.Events.Accept(Execution(anchor+6,"running"));
            await Until(()=>host.Recovered?.Sequence==anchor+6);
            Require(changes==1 && !host.Recovered!.Executions.ContainsKey("script-terminal"),"A late state revived a completed execution or hid a sequence gap");
            return new {anchor,seen=host.Events.Sequence,changes,target_count=host.Recovered!.Targets.Count,requested_revision=host.Recovered.Config.Revision};
        });
        await Check("stale-ticket-after-restart",async () =>
        {
            var old=host.BeginRequest("get_config",new {});
            await old.Completion;
            await host.CallAsync(new {op="stop"});
            await Start(host);
            Require(host.Events.Session!=old.Session,"Session changed");
            foreach(var call in new Func<Task<JsonElement>>[]{()=>host.CancelAsync(old),()=>host.QueryAsync(old)})
                try {await call();throw new Exception("Stale action accepted");} catch(HostException e) when(e.Error.Code=="ENGINE_UNAVAILABLE"){}
            var unknown=await host.RequestAsync("query_request",new {request_id="never-issued"});
            Require(unknown.GetProperty("status").GetString()=="unknown","Unknown is distinct from completed");
            return new {old=old.Session,current=host.Events.Session,unknown};
        });
    }

    private static async Task FaultCases()
    {
        Environment.SetEnvironmentVariable("SIDECAR_PYTHON",Path.ChangeExtension(typeof(Program).Assembly.Location,".exe"));
        await using var host=NewHost("fault-engine");
        await Start(host);
        await Check("interleaved-events-old-session-and-reverse-replies",async () =>
        {
            int events=0;
            using var subscription=host.Events.Subscribe(e=>{if(e.Name=="recognition_stats")Interlocked.Increment(ref events);});
            var work=Enumerable.Range(0,4).Select(i=>host.BeginRequest("ping",new {fixture="reverse",index=i})).ToArray();
            var replies=await Task.WhenAll(work.Select(x=>x.Completion));
            int[] indices=replies.Select(v=>v.GetProperty("index").GetInt32()).ToArray();
            Require(indices.SequenceEqual(Enumerable.Range(0,4)) && events>0,"Mismatch for reverse replies or interleaved event");
            return new {indices,ids=work.Select(x=>x.Id),events};
        });
        await Check("host-request-during-pending-response",async () =>
        {
            var response=await host.RequestAsync("ping",new {fixture="duplex"});
            var frame=response.GetProperty("host_response");
            Require(frame.GetProperty("id").GetString()==response.GetProperty("host_id").GetString() &&
                frame.GetProperty("type").GetString()=="host_response" && !frame.GetProperty("success").GetBoolean(),"Unbound host request did not return matching error");
            return response;
        });
        await Check("oversize-rejected-session-survives",async () =>
        {
            try {await host.RequestAsync("ping",new {padding=new string('x',2097152)});throw new Exception("Oversize write accepted");}
            catch(HostException e) when(e.Error.Code=="PROTOCOL_ERROR") {}
            var response=await host.RequestAsync("ping",new {fixture="oversize"});
            var diag=await host.CallAsync(new {op="diagnostics"});
            Require(response.GetProperty("alive").GetBoolean() && diag.GetProperty("malformed_line_count").GetInt64()==1,"Inbound oversize was not discarded");
            return new {send="PROTOCOL_ERROR",received_errors=1,state=diag.GetProperty("state")};
        });
        await Check("ten-malformed-frames-terminate-session",async () =>
        {
            string code="";
            try {await host.RequestAsync("ping",new {fixture="malformed"});}
            catch(HostException e){code=e.Error.Code;}
            var state=await host.CallAsync(new {op="status"});
            Require(code=="ENGINE_UNAVAILABLE" && state.GetProperty("state").GetString()=="exited" &&
                state.GetProperty("last_error").GetString()!.Contains("protocol_error"),"Fault did not close the engine: "+state);
            return new {code,lifecycle=state.GetProperty("state"),reason=state.GetProperty("last_error")};
        });
    }
}
