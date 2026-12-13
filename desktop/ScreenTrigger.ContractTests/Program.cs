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
        if (args.Length > 1 && Path.GetFileName(args[0]) == "main.py") return FaultPeer.Run(args);
        if (args.Length != 2 || args[0] is not ("types" or "config" or "protocol" or "faults" or "points" or "updates" or "assembly" or "execution")) return 2;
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

    private static async Task AssemblyCases()
    {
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
