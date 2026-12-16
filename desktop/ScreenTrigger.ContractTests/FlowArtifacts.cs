using System.Text;
using System.Text.Json;
using ScreenTrigger.User;

// Called only by the human-started phase 2 delivery. Use the same reader and emitters as WinUI.
internal static class FlowArtifacts
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }

    private static List<ScriptStep> Parse(string text)
    {
        var rows = ScriptAssembly.Read(text, out var tail);
        Check(ScriptAssembly.Write(rows, tail) == text, "装配台复读后字节变化");
        FlowValidator.ValidateAll(rows);
        return rows;
    }

    private static void Emit(string file, params ScriptStep[] rows)
    {
        var source = string.Join("\n", rows.Select(r => r.Source)) + "\n";
        var parsed = Parse(source);
        Check(rows.Where(r => r.Flow != null).Select(r => r.Flow!.Id)
            .SequenceEqual(parsed.Where(r => r.Flow != null).Select(r => r.Flow!.Id)), "生成节点丢失");
        File.WriteAllText(file, source, Utf8);
    }

    // Keep the execution oracle separate from the draft imported into the editor.
    private static void EmitWindowDraft(string file, params ScriptStep[] rows)
    {
        Emit(file, rows);
        int index = Enumerable.Range(0, rows.Length).Single(i => rows[i].Flow?.Kind == FlowKind.FindText);
        rows[index] = (rows[index].Flow! with { TextQuery = "待编辑定位" }).Row();
        Emit(Path.ChangeExtension(file, "draft.lua"), rows);
    }

    private static FlowStep Step(FlowKind kind) => new() { Id = FlowStep.NewId(), Kind = kind };
    private static ScriptStep Raw(string text) => new(null, [], text);
    private static ConditionExpr Test(string path, bool negated = false) => new("and", [new("为真", path, Negated: negated)]);

    // Supplemental execution vectors. Keep the script saved by the UI byte-for-byte intact.
    private static void EmitControl(string file)
    {
        var rows = new List<ScriptStep> { Raw("local trace = {}"), Raw("local iterations = 0") };
        FlowStep Loop(string index, string count)
        {
            var loop = Step(FlowKind.For);
            return loop with { LoopId = loop.Id, IndexVar = index, CountMode = "literal", CountLiteral = count };
        }
        var inner = Loop("innerIdx", "3");
        rows.AddRange([
            Loop("outerIdx", "2").Row(), inner.Row(), Raw("iterations = iterations + 1"),
            (Step(FlowKind.If) with {
                Condition = new ConditionExpr("and", [new("等于", "innerIdx", "数值", "2")]) }).Row(),
            (Step(FlowKind.Continue) with { LoopId = inner.Id }).Row(), Raw("end"),
            Raw("table.insert(trace, outerIdx * 10 + innerIdx)"),
            (Step(FlowKind.ContinueAnchor) with { LoopId = inner.Id }).Row(), Raw("end"),
            Raw("table.insert(trace, outerIdx)"), Raw("end")
        ]);
        rows.Add(new VariableStep("ready", "就绪", "布尔", "false").Row());
        rows.Add(Raw("local rounds = 0"));
        var wait = Step(FlowKind.WaitUntil);
        wait = wait with { PairId = wait.Id, LoopId = wait.Id, Condition = Test("ready"), ResultVar = "waited",
                           IntervalMs = 10, TimeoutMs = 2000, OnTimeout = "continue" };
        rows.AddRange(ScriptAssembly.BuildWaitUntilSequence(wait, 0,
            [Raw("rounds = rounds + 1"), Raw("ready = rounds == 3")]));
        rows.Add(Raw("table.insert(trace, 'after_wait')"));
        rows.Add(Raw("ready = false"));
        string timeoutId = FlowStep.NewId();
        rows.AddRange(ScriptAssembly.BuildWaitUntilSequence(wait with {
            Id = timeoutId, PairId = timeoutId, LoopId = timeoutId, ResultVar = "timed", TimeoutMs = 80
        }, 0, []));
        rows.Add(Raw("table.insert(trace, 'after_timeout')"));

        void Branch(FlowStep sw, string type, string[] values, bool hasDefault)
        {
            rows.Add((sw with { PairId = sw.Id }).Row());
            rows.Add((sw with { Kind = FlowKind.SwitchEval, PairId = sw.Id, Id = FlowStep.NewId() }).Row());
            for (int i = 0; i < values.Length; i++)
            {
                rows.Add((Step(FlowKind.SwitchCase) with { PairId = sw.Id, CaseType = type,
                    CaseValue = values[i], IsFirstBranch = i == 0 }).Row());
                rows.Add(Raw($"table.insert(trace, '{values[i]}')"));
            }
            if (hasDefault)
            {
                rows.Add((Step(FlowKind.SwitchDefault) with { PairId = sw.Id }).Row());
                rows.Add(Raw("table.insert(trace, 'default')"));
            }
            rows.Add((Step(FlowKind.SwitchIfEnd) with { PairId = sw.Id }).Row());
            rows.Add(Raw("end"));
        }
        foreach (string state in new[] { "A", "B", "C", "unknown", "unmatched" })
        {
            string variable = "state_" + state;
            rows.Add(new VariableStep(variable, variable, "文本", state).Row());
            Branch(Step(FlowKind.Switch) with { SwitchSourceMode = "var", SwitchVar = variable },
                "文本", ["A", "B", "C"], state != "unmatched");
        }
        rows.Add(Raw("table.insert(trace, 'after_unmatched')"));
        Branch(Step(FlowKind.Switch) with { SwitchSourceMode = "text", SwitchQueryInput = "确定",
            SwitchMatchMode = "exact" }, "布尔", ["true"], true);
        rows.Add(Raw("return {trace=json_array(trace),iterations=iterations,rounds=rounds,waited=waited,timed=timed}"));
        Emit(file, rows.ToArray());
    }

    public static int Run(string[] args)
    {
        string FileAt(string name) => Path.Combine(args[1], name);
        switch (args[0])
        {
            case "flow-read":
                Inspect(args[1]);
                EmitControl(FileAt("control.lua"));
                var roi = new FlowRegion(-250, -100, 400, 200);
                var query = Step(FlowKind.FindText) with { TextQuery = "确定", Region = roi, MatchMode = "exact",
                    MinConfidence = 0.8, MatchIndex = 1, Granularity = "block" };
                ScriptStep Query(FlowKind kind, string? result = null, string? expect = null, string mode = "appear") =>
                    (query with { Id = FlowStep.NewId(), Kind = kind, ResultVar = result, AssertMode = "text",
                        AssertExpect = expect, Message = "ROI " + expect, WaitMode = mode, TimeoutSec = 1 }).Row();
                Emit(FileAt("region.lua"), Query(FlowKind.FindText, "hit"), Query(FlowKind.WaitText, "seen"),
                    Query(FlowKind.WaitText, "gone", mode: "disappear"), Query(FlowKind.VisualAssert, expect:"found"),
                    Query(FlowKind.VisualAssert, expect:"missing"), Query(FlowKind.VisualAssert, expect:"min_confidence"),
                    Query(FlowKind.ClickText, "clicked"),
                    Raw("return {hit=hit,seen=seen,gone=gone,clicked=clicked}"));
                break;
            case "flow-child":
                EmitWindowDraft(FileAt("child.lua"),
                    (Step(FlowKind.ClickText) with { TextQuery = "确定", MatchMode = "exact", ResultVar = "cr" }).Row(),
                    (Step(FlowKind.If) with { Condition = Test("cr.found", true) }).Row(),
                    Raw("return {state='missed'}"), Raw("end"),
                    (Step(FlowKind.VisualAssert) with { AssertMode = "saved", Condition = Test("cr.dispatch.dispatched"), Message = "未确认派发" }).Row(),
                    Raw("wait(0.15)"),
                    (Step(FlowKind.FindText) with { TextQuery = "完成", MatchMode = "exact", MatchIndex = 1,
                        Granularity = "block", ResultVar = "fin" }).Row(),
                    Raw("return {state=fin.found and 'done' or 'not_done',action_id=cr.dispatch.action_id}"));
                break;
            case "flow-parent":
                string id = FlowStep.NewId();
                var sw = new FlowStep { Id = id, PairId = id, Kind = FlowKind.Switch, SwitchSourceMode = "var",
                    SwitchVar = "res.state", SwitchVarAllowCustom = true };
                EmitWindowDraft(FileAt("parent.lua"),
                    (Step(FlowKind.WaitText) with { TextQuery = "加载中", MatchMode = "exact", WaitMode = "disappear",
                        TimeoutSec = 10, IntervalSec = 0.15, ResultVar = "w" }).Row(),
                    (Step(FlowKind.If) with { Condition = Test("w.condition_met", true) }).Row(),
                    Raw("return {ok=false,stage='timeout'}"), Raw("end"),
                    (Step(FlowKind.FindText) with { TextQuery = "确定", MatchMode = "exact", MatchIndex = 1,
                        Granularity = "block", ResultVar = "btn" }).Row(),
                    (Step(FlowKind.If) with { Condition = Test("btn.found") }).Row(),
                    (Step(FlowKind.CallScript) with { ScriptId = args[2], ResultVar = "res" }).Row(),
                    sw.Row(), (sw with { Id = FlowStep.NewId(), Kind = FlowKind.SwitchEval }).Row(),
                    (Step(FlowKind.SwitchCase) with { PairId = id, CaseType = "文本", CaseValue = "done", IsFirstBranch = true }).Row(),
                    (Step(FlowKind.Hotkey) with { Keys = ["ctrl", "shift", "s"] }).Row(),
                    Raw("return {ok=true,stage=res.state,action_id=res.action_id,attempts=w.attempts}"),
                    (Step(FlowKind.SwitchCase) with { PairId = id, CaseType = "文本", CaseValue = "missed" }).Row(),
                    Raw("return {ok=false,stage='missed'}"),
                    (Step(FlowKind.SwitchIfEnd) with { PairId = id }).Row(), Raw("end"), Raw("end"),
                    Raw("return {ok=false,stage='no_confirm'}"));
                break;
            case "flow-legacy":
                string original = File.ReadAllText(FileAt("recording.lua"), Utf8);
                string edited = "-- 手改无关行\r\n" + ScriptAssembly.Write(ScriptAssembly.Read(original, out var end), end);
                var legacy = ScriptAssembly.Read(edited, out string trailing);
                Check(legacy.Count == 2 && legacy[0].Action?.First == "wait" && legacy[1].Action?.First == "click_anchor", "录制动作未识别");
                legacy[0] = legacy[0].Action!.Create(["60"], legacy[0]);
                string final = ScriptAssembly.Write(legacy, trailing);
                Check(final == edited.Replace("wait(0.05)", "wait(0.06)", StringComparison.Ordinal), "未编辑录制字节变动");
                Check(Parse(final)[1].Action?.First == "click_anchor", "录制重开");
                File.WriteAllText(FileAt("legacy.lua"), final, Utf8);
                break;
            default: return 2;
        }
        return 0;
    }

    private static void Inspect(string folder)
    {
        string Load(string name) => Utf8.GetString(File.ReadAllBytes(Path.Combine(folder, name + ".lua")));
        string original = Load("generated"), manual = Load("manual"), final = Load("saved");
        const string prefix = "-- manual-keep-line\nlocal manualMarker = 'stay'; wait(0.01)\nif false then\n  click_anchor({version=1,scope=\"window\",strategy=\"relative\",reference_width=520,reference_height=260,x=260,y=130},\"left\",1,20); -- old recording\n  action_with_policy({version=1,delay_ms={10,40},offset=false},\"click_anchor\",{version=1,scope=\"window\",strategy=\"relative\",reference_width=520,reference_height=260,x=260,y=130},\"left\",1,0)\nend\n";
        Check(manual == prefix + original && final.StartsWith(prefix, StringComparison.Ordinal), "手改行变化");
        var initial = Parse(original);
        var before = Parse(manual);
        var after = Parse(final);
        string[] groups = ["For If", "If ElseIf Else", "For", "While Repeat WaitUntil", "Break", "Continue",
            "StopScript ReturnValue", "Label Goto", "CallScript", "Switch SwitchEval SwitchCase SwitchDefault",
            "Hotkey", "FindText", "ClickText", "WaitTarget", "WaitText", "VisualAssert"];
        var cards = new Dictionary<string, object>();
        for (int i = 0; i < groups.Length; i++)
        {
            string task = $"TASK-{68+i:000}";
            var kinds = groups[i].Split(' ').Select(Enum.Parse<FlowKind>).ToArray();
            object[] Snapshot(List<ScriptStep> rows)
            {
                foreach (var kind in kinds) Check(rows.Any(r => r.Flow?.Kind == kind), $"{task} 缺 {kind}");
                var map = FlowValidator.BuildLineMap(rows);
                int index = 0;
                var result = new List<object>();
                foreach (var r in rows)
                {
                    int line = map[index++].StartLine;
                    if (r.Flow is {} f && kinds.Contains(f.Kind))
                        result.Add(new { f.Id, kind = f.Kind.ToString(), r.Depth, line, r.Source });
                }
                return result.ToArray();
            }
            var generated = Snapshot(initial);
            var returned = Snapshot(before);
            var reopened = Snapshot(after);
            // Prefixing Lua or inserting a block shifts lines even when no field changed.
            IEnumerable<(string Id, string Source)> Content(List<ScriptStep> rows) =>
                rows.Where(r => r.Flow is {} f && kinds.Contains(f.Kind)).Select(r => (r.Flow!.Id, r.Source));
            Check(Content(initial).SequenceEqual(Content(before)), task + " 手改前缀改变了已有步骤");
            Check(!Content(before).SequenceEqual(Content(after)), task + " 仅行号变化或未编辑");
            cards[task] = new { generated, returned, reopened };
        }
        // Compare all pre-existing bytes, including raw rows, prefixes, closing lines and trailing text.
        var originalFor = before.Single(r => r.Flow?.Kind == FlowKind.For).Flow!;
        var copyAt = after.FindIndex(r => r.Flow is { Kind: FlowKind.For } f && f.Id != originalFor.Id);
        Check(copyAt >= 0 && after.Count(r => r.Flow?.Kind == FlowKind.For) == 2, "复制循环失败");
        var (start, stop) = ScriptAssembly.BlockSpan(after, copyAt);
        var reduced = after.ToList();
        reduced.RemoveRange(start, stop - start + 1);
        Check(before.Count == reduced.Count, "无关步骤增减");
        for (int j = 0; j < before.Count; j++)
        {
            var a = before[j]; var b = reduced[j];
            Check(a.Prefix == b.Prefix && a.Flow?.Id == b.Flow?.Id, $"步骤 {j} 前缀或 ID 漂移");
            if (a.Flow is not {} f)
            {
                Check(a.Source == b.Source, $"手写或旧动作 {j} 被改写");
                continue;
            }
            var expected = f.Kind switch
            {
                FlowKind.FindText => f with { TextQuery = "确认修改" },
                FlowKind.If when f.Condition!.Clauses[0].LeftPath.Contains("confidence") =>
                    f with { Condition = f.Condition with { Clauses = [f.Condition.Clauses[0] with { Right = "0.88" }] } },
                FlowKind.StopScript => f with { StopReason = "high" },
                FlowKind.For => f with { CountLiteral = "4" },
                FlowKind.WaitUntil or FlowKind.WaitPacing => f with { IntervalMs = 40 },
                FlowKind.Label or FlowKind.Goto => f with { LabelName = "forward_lbl" },
                FlowKind.CallScript => f with { CallArgs = new() { ["label"] = new("string", "literal", "btn_edited") } },
                FlowKind.SwitchCase when f.CaseValue == "third" => f with { CaseValue = "edited" },
                FlowKind.Hotkey => f with { Keys = ["ctrl", "b", "a"] },
                FlowKind.ClickText => f with { TextQuery = "确认点击" },
                FlowKind.WaitTarget => f with { ResultVar = "targetEdited" },
                FlowKind.WaitText => f with { TextQuery = "完成修改" },
                FlowKind.VisualAssert => f with { Message = "edited_assert" },
                _ => null
            };
            if (expected != null) Check(a.Source != b.Source, $"目标编辑未生效 {j} {f.Kind}");
            Check((expected?.Row(a).Source ?? a.Source) == b.Source, $"非目标字段变化 {j} {f.Kind}");
        }
        ScriptAssembly.Read(manual, out var tailBefore);
        ScriptAssembly.Read(final, out var tailAfter);
        Check(tailBefore == tailAfter, "尾部字节变化");
        Check(after.Any(r => r.Flow is { Kind: FlowKind.WaitUntil, IntervalMs: 40 }) &&
              after.Any(r => r.Flow is { Kind: FlowKind.SwitchCase, CaseValue: "edited" }) &&
              after.Any(r => r.Flow is { Kind: FlowKind.WaitTarget, ResultVar: "targetEdited" }) &&
              after.Any(r => r.Flow is { Kind: FlowKind.VisualAssert, Message: "edited_assert" }) &&
              after.Any(r => r.Flow is { Kind: FlowKind.Label, LabelName: "forward_lbl" }), "表单编辑未保存");
        Check(after.Count(r => r.Flow?.Region == new FlowRegion(-250, -100, 400, 200)) == 3, "表单识别区域未保存");
        Check(after.Count(r => r.Flow?.Kind == FlowKind.Break) == 2 &&
              after.Count(r => r.Flow?.Kind == FlowKind.Continue) == 2 &&
              after.Count(r => r.Flow?.Kind == FlowKind.SwitchDefault) == 1 &&
              after.All(r => r.Flow?.Kind != FlowKind.For || r.Flow.CountLiteral == "4"), "复制或取消失败");
        int jump = final.IndexOf("goto forward_lbl", StringComparison.Ordinal);
        Check(jump >= 0 && jump < final.IndexOf("::forward_lbl::", StringComparison.Ordinal), "跳转丢失或意外回跳");
        File.WriteAllText(Path.Combine(folder, "flow-structure.json"), JsonSerializer.Serialize(cards), Utf8);
    }
}
