using System.Globalization;

namespace ScreenTrigger.User;

internal sealed record LineSpan(int StartLine, int EndLine);

internal sealed record ValidationSummary(
    Dictionary<string, VariableStep> Variables,
    IReadOnlyList<LineSpan> LineMap);

internal static class FlowValidator
{
    private enum BlockKind { Root, Function, BranchContainer, BranchBody, Loop, Do }

    private sealed class BlockFrame
    {
        public required BlockKind Kind { get; init; }
        public int HeaderIndex { get; init; }
        public int EndIndex { get; set; } = -1;
        public int UntilIndex { get; set; } = -1;
        public int FunctionId { get; init; }
        public bool IsRepeat { get; init; }
        public string? LoopId { get; set; }
        public string? PairId { get; init; }
        public BlockFrame? Parent { get; init; }
        public List<int> DirectSteps { get; } = [];
        public Dictionary<string, string> Vars { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, VariableStep> VarSteps { get; } = new(StringComparer.Ordinal);
    }

    internal static IReadOnlyList<LineSpan> BuildLineMap(IReadOnlyList<ScriptStep> steps, string trailing = "")
    {
        var result = new LineSpan[steps.Count];
        int line = 1;
        for (int i = 0; i < steps.Count; i++)
        {
            AdvanceLines(steps[i].Prefix, ref line);
            int start = line;
            AdvanceLines(steps[i].Source, ref line);
            result[i] = new(start, line);
        }
        return result;
    }

    internal static int StepIndexForLine(IReadOnlyList<ScriptStep> steps, string trailing, int targetLine)
    {
        var map = BuildLineMap(steps, trailing);
        for (int i = 0; i < map.Count; i++)
        {
            if (targetLine < map[i].StartLine || targetLine > map[i].EndLine) continue;
            if (steps[i].Flow is not { IsScaffold: true }) return i;
            if ((steps[i].Flow?.PairId ?? steps[i].Flow?.LoopId) is string pid)
            {
                int owner = FindPairHeader(steps, pid);
                if (owner >= 0) return owner;
            }
            return i;
        }
        return -1;
    }

    private static int FindPairHeader(IReadOnlyList<ScriptStep> steps, string pairId)
    {
        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i].Flow is { IsScaffold: false } f && (f.Id == pairId || f.PairId == pairId))
                return i;
        }
        return -1;
    }

    private static void AdvanceLines(string text, ref int line)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r')
            {
                line++;
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
            }
            else if (c == '\n')
            {
                line++;
            }
        }
    }

    private static (string Op, string[] Locals) ClassifyBoundary(ScriptStep row)
    {
        if (!row.Boundary)
        {
            if (row.Variable is { Assign: false } vs) return ("stmt", [vs.Name]);
            if (row.Flow?.DeclaredResultVar() is { Assign: false } fr && row.Flow.Kind != FlowKind.For)
                return ("stmt", [fr.Name]);
            if (row.Flow?.Kind is FlowKind.SwitchEval or FlowKind.TimedLoopClock or FlowKind.WaitClock)
                return ("stmt", ["__st_internal"]);
            var toks = LuaSyntax.Lex(row.Source);
            if (toks.Count >= 2 && toks[0].Text == "local")
            {
                if (toks[1].Text == "function" && toks.Count >= 3)
                    return ("stmt", [toks[2].Text]);
                var names = new List<string>();
                for (int k = 1; k < toks.Count; k++)
                {
                    if (toks[k].Text is "=" or ";") break;
                    if (toks[k].Text == "<") { k += 2; continue; }
                    if (toks[k].Text != "," && (char.IsLetter(toks[k].Text[0]) || toks[k].Text[0] == '_'))
                        names.Add(toks[k].Text);
                }
                return ("stmt", [.. names]);
            }
            return ("stmt", []);
        }

        var tokens = LuaSyntax.Lex(row.Source);
        if (tokens.Count == 0) return ("unknown", []);
        return tokens[0].Text switch
        {
            "if" => ("if", []),
            "elseif" => ("elseif", []),
            "else" => ("else", []),
            "for" => ("for", []),
            "while" => ("while", []),
            "repeat" => ("repeat", []),
            "until" => ("until", []),
            "do" => ("do", []),
            "function" => ("function", []),
            "local" when tokens.Count > 1 && tokens[1].Text == "function" => ("local_function", []),
            "end" => ("end", []),
            _ => ("unknown", [])
        };
    }

    private static bool IsLocalStatement(ScriptStep row) => ClassifyBoundary(row).Locals.Length > 0;

    internal static int FindEnclosingIfHeader(IReadOnlyList<ScriptStep> steps, int index)
    {
        if (index < 0 || index >= steps.Count) return -1;
        var cur = ClassifyBoundary(steps[index]).Op;
        if (cur == "if") return index;
        int depth = 0;
        for (int i = index - 1; i >= 0; i--)
        {
            var (op, _) = ClassifyBoundary(steps[i]);
            if (op is "end" or "until") depth++;
            else if (op == "if" && depth == 0) return i;
            else if (op is "if" or "for" or "while" or "repeat" or "do" or "function" or "local_function")
            {
                if (depth > 0) depth--;
            }
        }
        return -1;
    }

    internal static Dictionary<string, string> CollectVisibleVariables(IEnumerable<ScriptStep> steps, int beforeIndex = -1, bool branchCondition = false)
    {
        var list = steps as IReadOnlyList<ScriptStep> ?? steps.ToList();
        int limit = beforeIndex < 0 ? list.Count : Math.Min(beforeIndex, list.Count);
        if (branchCondition && FindEnclosingIfHeader(list, limit) is int header && header >= 0)
            limit = header;
        try
        {
            var analysis = AnalyzeBlocks(list);
            return analysis.VisibleVarsAt(limit);
        }
        catch (FormatException)
        {
            var scope = new Stack<(bool IsBranch, Dictionary<string, string> Vars)>();
            scope.Push((false, new Dictionary<string, string>(StringComparer.Ordinal)));
            for (int i = 0; i < limit; i++)
            {
                var row = list[i];
                var (op, locals) = ClassifyBoundary(row);
                switch (op)
                {
                    case "if":
                        scope.Push((false, new(StringComparer.Ordinal)));
                        scope.Push((true, new(StringComparer.Ordinal)));
                        break;
                    case "elseif" or "else":
                        if (scope.Count > 1 && scope.Peek().IsBranch) scope.Pop();
                        scope.Push((true, new(StringComparer.Ordinal)));
                        break;
                    case "for":
                    {
                        var frame = new Dictionary<string, string>(StringComparer.Ordinal);
                        if (row.Flow?.Kind == FlowKind.For && FlowStep.IsValidLuaVarName(row.Flow.IndexVar))
                            frame[row.Flow.IndexVar!] = "数值";
                        if (row.Flow is { CountMode: "list", ResultVar: { } item }) frame[item] = "任意";
                        scope.Push((false, frame));
                        break;
                    }
                    case "while" or "repeat" or "do" or "function" or "local_function":
                        scope.Push((false, new(StringComparer.Ordinal)));
                        break;
                    case "until" or "end":
                        if (scope.Count > 1 && scope.Peek().IsBranch) scope.Pop();
                        if (scope.Count > 1) scope.Pop();
                        break;
                    default:
                        if (row.Variable is { Assign: false } vs)
                            scope.Peek().Vars[vs.Name] = InferVarStepType(vs, path =>
                            {
                                string root = VariableStep.Root(path);
                                foreach (var f in scope)
                                    if (f.Vars.TryGetValue(root, out var t)) return VariableStep.FieldType(t, path[root.Length..]);
                                return "任意";
                            });
                        else if (row.Flow?.DeclaredResultVar() is { Assign: false } dv)
                            scope.Peek().Vars[dv.Name] = dv.Type;
                        else
                            foreach (var n in locals)
                                if (!n.StartsWith("__st_", StringComparison.Ordinal))
                                    scope.Peek().Vars.TryAdd(n, "任意");
                        break;
                }
            }
            var merged = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var f in scope.Reverse())
                foreach (var kv in f.Vars) merged[kv.Key] = kv.Value;
            return merged;
        }
    }

    internal static IReadOnlyList<(string Id, string LabelName, int Index)> CollectReachableLabels(
        IReadOnlyList<ScriptStep> steps, int atIndex)
    {
        try
        {
            var tree = AnalyzeBlocks(steps);
            return tree.ReachableLabelsAt(atIndex);
        }
        catch (FormatException)
        {
            return [];
        }
    }

    internal static ValidationSummary ValidateAll(IEnumerable<ScriptStep> steps, IReadOnlyList<ScriptRow>? scripts = null)
    {
        var list = steps as IReadOnlyList<ScriptStep> ?? steps.ToList();
        CheckIds(list);
        var tree = AnalyzeBlocks(list);
        tree.ValidateSteps(scripts);
        var lineMap = BuildLineMap(list);
        return new(tree.AllDeclaredVariables, lineMap);
    }

    private static void CheckIds(IReadOnlyList<ScriptStep> steps)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        for (int i = 0; i < steps.Count; i++)
            if (steps[i].Flow is { PlainSource: false } flow && !ids.Add(flow.Id))
                throw new FormatException($"第 {i+1} 步 · 流程标识重复，请用装配台复制步骤。");
    }

    internal static void Reconcile(List<ScriptStep> steps)
    {
        CheckIds(steps);
        // Reconcile Switch branch headers, Label->Goto names, and Continue->ContinueAnchor.
        // Preserves unmodified prefixes when nothing changes.
        ReconcileGotos(steps);
        ReconcileSwitches(steps);
        ReconcileContinues(steps);
        RecomputeDepths(steps);
    }

    private static void ReconcileGotos(List<ScriptStep> steps)
    {
        var labelsById = steps
            .Where(s => s.Flow?.Kind == FlowKind.Label && !string.IsNullOrEmpty(s.Flow.Id))
            .ToDictionary(s => s.Flow!.Id, s => s.Flow!);

        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i].Flow is not { Kind: FlowKind.Goto } g) continue;
            if (string.IsNullOrEmpty(g.TargetId) || !labelsById.TryGetValue(g.TargetId, out var lbl)) continue;
            if (g.LabelName != lbl.LabelName)
            {
                var updated = g with { LabelName = lbl.LabelName };
                steps[i] = updated.Row(steps[i]);
            }
        }
    }

    private static void ReconcileSwitches(List<ScriptStep> steps)
    {
        var seenSwitchFirst = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i].Flow is not { } f) continue;
            if (f.Kind is FlowKind.SwitchCase or FlowKind.SwitchDefault && f.PairId is string pid)
            {
                bool isFirst = seenSwitchFirst.Add(pid);
                if (f.IsFirstBranch != isFirst)
                {
                    var updated = f with { IsFirstBranch = isFirst };
                    steps[i] = updated.Row(steps[i]);
                }
            }
        }
    }

    private static void ReconcileContinues(List<ScriptStep> steps)
    {
        // 1. Strip orphaned ContinueAnchors; keep active ones matching loop spans.
        List<int> loopStack = [];
        Dictionary<string, int> loopStepIndex = new(StringComparer.Ordinal);
        for (int i = 0; i < steps.Count; i++)
        {
            var f = steps[i].Flow;
            if (f != null && f.Kind is FlowKind.For or FlowKind.While or FlowKind.Repeat or FlowKind.WaitWhile)
            {
                string lid = string.IsNullOrEmpty(f.LoopId) ? f.Id : f.LoopId!;
                loopStepIndex[lid] = i;
            }
        }

        // First map each Continue step to its enclosing loop without crossing functions
        var neededAnchors = new HashSet<string>(StringComparer.Ordinal);
        var fnDepthStack = new Stack<(bool IsFn, string? LoopId)>();
        for (int i = 0; i < steps.Count; i++)
        {
            var row = steps[i];
            var (op, _) = ClassifyBoundary(row);
            switch (op)
            {
                case "function" or "local_function":
                    fnDepthStack.Push((true, null));
                    break;
                case "for" or "while" or "repeat":
                {
                    string? lid = row.Flow != null
                        ? (string.IsNullOrEmpty(row.Flow.LoopId) ? row.Flow.Id : row.Flow.LoopId)
                        : null;
                    fnDepthStack.Push((false, lid));
                    break;
                }
                case "if" or "do":
                    fnDepthStack.Push((false, null));
                    break;
                case "until" or "end":
                    if (fnDepthStack.Count > 0) fnDepthStack.Pop();
                    break;
                default:
                    if (row.Flow?.Kind == FlowKind.Continue)
                    {
                        string? ownerLoop = null;
                        foreach (var item in fnDepthStack)
                        {
                            if (item.IsFn) break;
                            if (item.LoopId != null) { ownerLoop = item.LoopId; break; }
                        }
                        if (ownerLoop != null)
                        {
                            neededAnchors.Add(ownerLoop);
                            if (row.Flow.LoopId != ownerLoop)
                            {
                                var updated = row.Flow with { LoopId = ownerLoop };
                                steps[i] = updated.Row(row);
                            }
                        }
                    }
                    break;
            }
        }

        // Remove stale anchors
        for (int i = steps.Count - 1; i >= 0; i--)
        {
            if (steps[i].Flow is { Kind: FlowKind.ContinueAnchor } ca &&
                (string.IsNullOrEmpty(ca.LoopId) || !neededAnchors.Contains(ca.LoopId!)))
            {
                if (!string.IsNullOrWhiteSpace(steps[i].Prefix))
                    throw new FormatException("循环尾标签带有注释或分隔符，请先在 Lua 中调整。");
                steps.RemoveAt(i);
            }
        }

        // Ensure every needed anchor exists in its owning loop right before tail wait / end / until.
        var existingAnchors = steps
            .Where(s => s.Flow?.Kind == FlowKind.ContinueAnchor && !string.IsNullOrEmpty(s.Flow.LoopId))
            .Select(s => s.Flow!.LoopId!)
            .ToHashSet(StringComparer.Ordinal);

        foreach (string lid in neededAnchors)
        {
            if (existingAnchors.Contains(lid)) continue;
            // Find owning loop header and its matching end/until
            int start = steps.FindIndex(s => s.Flow != null
                && s.Flow.Kind is FlowKind.For or FlowKind.While or FlowKind.Repeat or FlowKind.WaitWhile
                && (string.IsNullOrEmpty(s.Flow.LoopId) ? s.Flow.Id : s.Flow.LoopId) == lid);
            if (start < 0) continue;
            int close = FindMatchingClose(steps, start);
            if (close <= start) continue;

            // Insert anchor before TimedLoopWait or WaitPacing if immediately preceding close
            int insertAt = close;
            if (insertAt - 1 > start && steps[insertAt - 1].Flow?.Kind is FlowKind.TimedLoopWait or FlowKind.WaitPacing)
                insertAt--;

            var indent = LeadingIndent(steps[close].Prefix);
            var anchor = new FlowStep { Kind = FlowKind.ContinueAnchor, Id = FlowStep.NewId(), LoopId = lid }
                .Row() with { Prefix = ScriptAssembly.DetectNewline(steps, "") + indent + "  " };
            steps.Insert(insertAt, anchor);
        }
    }

    internal static int FindMatchingClose(IReadOnlyList<ScriptStep> steps, int openIndex)
    {
        int depth = 0;
        for (int i = openIndex; i < steps.Count; i++)
        {
            var (op, _) = ClassifyBoundary(steps[i]);
            if (op is "if" or "for" or "while" or "repeat" or "do" or "function" or "local_function") depth++;
            else if (op is "end" or "until")
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static string LeadingIndent(string prefix)
    {
        int nl = Math.Max(prefix.LastIndexOf('\n'), prefix.LastIndexOf('\r'));
        string line = nl >= 0 ? prefix[(nl + 1)..] : prefix;
        int len = 0;
        while (len < line.Length && line[len] is ' ' or '\t') len++;
        return line[..len];
    }

    private static void RecomputeDepths(List<ScriptStep> steps)
    {
        var kindStack = new Stack<string>();
        for (int i = 0; i < steps.Count; i++)
        {
            var (op, _) = ClassifyBoundary(steps[i]);
            switch (op)
            {
                case "if" or "for" or "while" or "repeat" or "do" or "function" or "local_function":
                    steps[i] = steps[i] with { Depth = kindStack.Count };
                    kindStack.Push(op);
                    break;
                case "elseif" or "else":
                    steps[i] = steps[i] with { Depth = Math.Max(0, kindStack.Count - 1) };
                    break;
                case "until" or "end":
                    if (kindStack.Count > 0) kindStack.Pop();
                    steps[i] = steps[i] with { Depth = kindStack.Count };
                    break;
                default:
                    steps[i] = steps[i] with { Depth = kindStack.Count };
                    break;
            }
        }
    }

    private static string InferVarStepType(VariableStep vs, Func<string, string> resolve)
    {
        if (vs.Data != null) return vs.Data.ResultType(vs, resolve);
        if (vs.Query) return VariableStep.FieldType("result", vs.Field);
        if (!vs.Reference) return vs.Operation;
        string left = resolve(vs.Input);
        return vs.Operation switch
        {
            "引用字段" => left,
            "转数值" => "数值",
            "转文本" => "文本",
            "转布尔" => "布尔",
            _ when VariableStep.Tests.Contains(vs.Operation) => "布尔",
            _ => vs.Operation
        };
    }

    private static string? LookupType(Stack<Dictionary<string, string>> scope, string path)
    {
        string root = VariableStep.Root(path);
        foreach (var frame in scope)
        {
            if (frame.TryGetValue(root, out var type))
                return VariableStep.FieldType(type, path[root.Length..]);
        }
        return null;
    }

    private static BlockTree AnalyzeBlocks(IReadOnlyList<ScriptStep> steps)
    {
        var tree = new BlockTree(steps);
        tree.Build();
        return tree;
    }

    private sealed class BlockTree(IReadOnlyList<ScriptStep> steps)
    {
        private readonly BlockFrame root = new() { Kind = BlockKind.Root, HeaderIndex = -1, FunctionId = 0 };
        private readonly Stack<BlockFrame> stack = new();
        private readonly List<BlockFrame> blockAtStep = new(steps.Count);
        private readonly List<BlockFrame> ownedBlockByHeader = new();
        private readonly int[] fnIdAtStep = new int[steps.Count];
        private readonly Dictionary<(BlockFrame, string), bool> labelNames = new();
        private int nextFnId = 1;
        private readonly Dictionary<string, VariableStep> allVars = new(StringComparer.Ordinal);

        public Dictionary<string, VariableStep> AllDeclaredVariables => allVars;

        public void Build()
        {
            stack.Push(root);
            for (int i = 0; i < steps.Count; i++)
            {
                var row = steps[i];
                var (op, _) = ClassifyBoundary(row);
                BlockFrame active = stack.Peek();

                if (op is "elseif" or "else")
                {
                    if (active.Kind != BlockKind.BranchBody || active.Parent?.Kind != BlockKind.BranchContainer)
                        throw new FormatException($"第 {i + 1} 步 · 「{op}」没有匹配的 if/Switch 分支头。");
                    active.EndIndex = i - 1;
                    stack.Pop();
                    BlockFrame container = stack.Peek();
                    container.DirectSteps.Add(i);
                    var nextBranch = new BlockFrame
                    {
                        Kind = BlockKind.BranchBody, HeaderIndex = i, FunctionId = container.FunctionId, Parent = container
                    };
                    stack.Push(nextBranch);
                    blockAtStep.Add(container);
                    fnIdAtStep[i] = container.FunctionId;
                    ownedBlockByHeader.Add(nextBranch);
                    if (row.Depth != VisibleStackDepth() - 1)
                        throw new FormatException($"第 {i + 1} 步 · 语句深度与分支头不匹配。");
                    continue;
                }

                if (op is "until" or "end")
                {
                    if (active.Kind == BlockKind.BranchBody)
                    {
                        if (op == "until") throw new FormatException($"第 {i + 1} 步 · if 代码块不能用 until 结束。");
                        active.EndIndex = i - 1;
                        stack.Pop();
                        active = stack.Peek();
                    }
                    if (active.Kind == BlockKind.Root)
                        throw new FormatException($"第 {i + 1} 步 · 多余的闭合语句“{op}”。");
                    if (op == "until" != active.IsRepeat)
                        throw new FormatException($"第 {i + 1} 步 · repeat 只能由 until 结束，其他块需用 end 结束。");
                    if (op == "until") active.UntilIndex = i;
                    active.EndIndex = i;
                    stack.Pop();
                    blockAtStep.Add(active.Parent ?? root);
                    fnIdAtStep[i] = active.FunctionId;
                    if (row.Depth != VisibleStackDepth())
                        throw new FormatException($"第 {i + 1} 步 · 结束语句层级不正确。");
                    continue;
                }

                if (row.Depth != VisibleStackDepth())
                    throw new FormatException($"第 {i + 1} 步 · 语句深度与代码块结构不匹配。");

                active.DirectSteps.Add(i);
                blockAtStep.Add(active);
                fnIdAtStep[i] = active.FunctionId;

                switch (op)
                {
                    case "if":
                    {
                        var container = new BlockFrame
                        {
                            Kind = BlockKind.BranchContainer, HeaderIndex = i, FunctionId = active.FunctionId, Parent = active
                        };
                        var body = new BlockFrame
                        {
                            Kind = BlockKind.BranchBody, HeaderIndex = i, FunctionId = active.FunctionId, Parent = container
                        };
                        stack.Push(container);
                        stack.Push(body);
                        ownedBlockByHeader.Add(container);
                        ownedBlockByHeader.Add(body);
                        break;
                    }
                    case "for" or "while" or "repeat":
                    {
                        string? lid = row.Flow != null
                            ? (string.IsNullOrEmpty(row.Flow.LoopId) ? row.Flow.Id : row.Flow.LoopId)
                            : $"_lua_{i}";
                        var loop = new BlockFrame
                        {
                            Kind = BlockKind.Loop, HeaderIndex = i, FunctionId = active.FunctionId,
                            IsRepeat = op == "repeat", LoopId = lid, Parent = active
                        };
                        stack.Push(loop);
                        ownedBlockByHeader.Add(loop);
                        break;
                    }
                    case "do":
                    {
                        var doFrame = new BlockFrame
                        {
                            Kind = BlockKind.Do, HeaderIndex = i, FunctionId = active.FunctionId,
                            PairId = row.Flow?.PairId ?? row.Flow?.Id, Parent = active
                        };
                        stack.Push(doFrame);
                        ownedBlockByHeader.Add(doFrame);
                        break;
                    }
                    case "function" or "local_function":
                    {
                        int fnId = nextFnId++;
                        var fnFrame = new BlockFrame
                        {
                            Kind = BlockKind.Function, HeaderIndex = i, FunctionId = fnId, Parent = active
                        };
                        stack.Push(fnFrame);
                        ownedBlockByHeader.Add(fnFrame);
                        break;
                    }
                }
            }

            if (stack.Count != 1)
                throw new FormatException("代码块未正确闭合（缺少 end 或 until）。");
            root.EndIndex = steps.Count - 1;
        }

        private int VisibleStackDepth()
        {
            int count = 0;
            foreach (var f in stack)
                if (f.Kind is not (BlockKind.Root or BlockKind.BranchBody)) count++;
            return count;
        }

        public Dictionary<string, string> VisibleVarsAt(int limit)
        {
            var temp = new Stack<BlockFrame>();
            temp.Push(new BlockFrame { Kind = BlockKind.Root, HeaderIndex = -1, FunctionId = 0 });

            string ResolveTemp(string path)
            {
                string rootName = VariableStep.Root(path);
                foreach (var frame in temp)
                {
                    if (frame.Vars.TryGetValue(rootName, out var type))
                        return VariableStep.FieldType(type, path[rootName.Length..]);
                }
                return "任意";
            }

            for (int i = 0; i < limit && i < steps.Count; i++)
            {
                var row = steps[i];
                var (op, locals) = ClassifyBoundary(row);
                if (op is "elseif" or "else")
                {
                    if (temp.Count > 1) temp.Pop();
                    temp.Push(new BlockFrame { Kind = BlockKind.BranchBody, HeaderIndex = i, Parent = temp.Peek() });
                    continue;
                }
                if (op is "until" or "end")
                {
                    if (temp.Peek().Kind == BlockKind.BranchBody) temp.Pop();
                    if (temp.Count > 1) temp.Pop();
                    continue;
                }
                if (op == "if")
                {
                    temp.Push(new BlockFrame { Kind = BlockKind.BranchContainer, HeaderIndex = i, Parent = temp.Peek() });
                    temp.Push(new BlockFrame { Kind = BlockKind.BranchBody, HeaderIndex = i, Parent = temp.Peek() });
                    continue;
                }
                if (op is "for" or "while" or "repeat" or "do" or "function" or "local_function")
                {
                    var next = new BlockFrame { Kind = op == "for" || op == "while" || op == "repeat" ? BlockKind.Loop : BlockKind.Do, HeaderIndex = i, Parent = temp.Peek() };
                    if (op == "for" && row.Flow?.Kind == FlowKind.For && FlowStep.IsValidLuaVarName(row.Flow.IndexVar))
                        next.Vars[row.Flow.IndexVar!] = "数值";
                    else if (op == "for")
                    {
                        var toks = LuaSyntax.Lex(row.Source);
                        for (int k = 1; k < toks.Count && toks[k].Text is not ("=" or "in"); k++)
                            if (toks[k].Text != ",") next.Vars.TryAdd(toks[k].Text, "任意");
                    }
                    if (row.Flow is { CountMode: "list", ResultVar: { } item, CountVar: { } path })
                        next.Vars[item] = DataOptions.ItemType(ResolveTemp(path));
                    temp.Push(next);
                    continue;
                }

                var top = temp.Peek();
                if (row.Variable is { } vs)
                {
                    if (!vs.Assign)
                        top.Vars[vs.Name] = InferVarStepType(vs, ResolveTemp);
                }
                else if (row.Flow?.DeclaredResultVar() is { Assign: false } fr)
                {
                    top.Vars[fr.Name] = fr.Type;
                }
                else if (locals.Length > 0)
                {
                    foreach (var n in locals)
                        if (!n.StartsWith("__st_", StringComparison.Ordinal))
                            top.Vars.TryAdd(n, "任意");
                }
            }

            var merged = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var f in temp.Reverse())
                foreach (var kv in f.Vars) merged[kv.Key] = kv.Value;
            return merged;
        }

        public IReadOnlyList<(string Id, string LabelName, int Index)> ReachableLabelsAt(int atIndex)
        {
            if (steps.Count == 0) return [];
            int targetFn = atIndex >= 0 && atIndex < steps.Count ? fnIdAtStep[atIndex] : 0;
            var labels = new List<(string, string, int)>();
            for (int i = 0; i < steps.Count; i++)
            {
                if (steps[i].Flow is not { Kind: FlowKind.Label } lbl) continue;
                if (fnIdAtStep[i] != targetFn) continue;
                var lBlock = blockAtStep[i];
                if (lBlock.HeaderIndex < 0 || (atIndex > lBlock.HeaderIndex && atIndex <= lBlock.EndIndex))
                    labels.Add((lbl.Id, lbl.LabelName ?? "", i));
            }
            return labels;
        }

        public void ValidateSteps(IReadOnlyList<ScriptRow>? scripts)
        {
            var scope = new Stack<BlockFrame>();
            scope.Push(root);
            root.Vars.Clear();

            string ResolveStrict(int lineNo, string path)
            {
                string rootName = VariableStep.Root(path);
                foreach (var f in scope)
                {
                    if (f.Vars.TryGetValue(rootName, out var type))
                        return VariableStep.FieldType(type, path[rootName.Length..]);
                }
                throw new FormatException($"第 {lineNo} 步 · 变量 {rootName} 尚未赋值或不在当前范围。");
            }

            void ValidateCondition(int lineNo, ConditionExpr? cond)
            {
                if (cond == null) throw new FormatException($"第 {lineNo} 步 · 请配置条件表达式。");
                foreach (var c in cond.Clauses)
                {
                    string lt = ResolveStrict(lineNo, c.LeftPath);
                    string rt = c.Binary && c.RightType == "引用字段" ? ResolveStrict(lineNo, c.Right) : c.RightType;
                    try { VariableStep.CheckCompareTypes(c.Op, lt, rt); }
                    catch (FormatException ex) { throw new FormatException($"第 {lineNo} 步 · {ex.Message}", ex); }
                }
                cond.ToLua();
            }

            // Collect switches, labels, and loop anchors
            var names = labelNames;
            var labelsById = new Dictionary<string, (int Index, FlowStep Flow)>(StringComparer.Ordinal);
            void Register(int index, string name, bool managed)
            {
                var scopeKey = (blockAtStep[index], name);
                if (names.TryGetValue(scopeKey, out var previous))
                {
                    string reason = previous != managed ? "与手写 Lua 标签重复" : "在同一作用域重复";
                    throw new FormatException($"第 {index+1} 步 · 标签名“{name}”{reason}。");
                }
                names[scopeKey] = managed;
            }
            var switchCasesByPair = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var loopAnchors = new Dictionary<string, int>(StringComparer.Ordinal);

            for (int i = 0; i < steps.Count; i++)
            {
                int fn = fnIdAtStep[i];
                var flow = steps[i].Flow;
                if (flow?.Kind == FlowKind.Label)
                {
                    string name = flow.LabelName ?? "";
                    if (!FlowStep.IsValidLuaVarName(name))
                        throw new FormatException($"第 {i + 1} 步 · 标签名“{name}”不是合法的 Lua 标识符。");
                    Register(i, name, true);
                    labelsById[flow.Id] = (i, flow);
                }
                else if (flow?.Kind == FlowKind.ContinueAnchor && !string.IsNullOrEmpty(flow.LoopId))
                {
                    Register(i, "__st_cont_" + flow.LoopId, true);
                    loopAnchors[flow.LoopId!] = i;
                }
                else if (flow == null && !steps[i].Boundary)
                {
                    foreach (string rawName in ExtractRawLabels(steps[i].Source))
                        Register(i, rawName, false);
                }
            }

            for (int i = 0; i < steps.Count; i++)
            {
                int lineNo = i + 1;
                var row = steps[i];
                var (op, locals) = ClassifyBoundary(row);
                void Reject(string reason) => throw new FormatException($"第 {lineNo} 步 · {reason}");

                if (op is "elseif" or "else")
                {
                    scope.Pop(); // prev BranchBody goes out of scope BEFORE ElseIf condition evaluates
                    if (row.Flow?.Kind is FlowKind.ElseIf)
                        ValidateCondition(lineNo, row.Flow.Condition);
                    if (row.Flow is { Kind: FlowKind.SwitchCase } sc)
                        CheckDuplicateSwitchCase(lineNo, sc, switchCasesByPair);
                    var nextB = ownedBlockByHeader.First(b => b.Kind == BlockKind.BranchBody && b.HeaderIndex == i);
                    scope.Push(nextB);
                    continue;
                }
                if (op == "until")
                {
                    if (row.Flow?.Kind == FlowKind.RepeatUntil)
                        ValidateCondition(lineNo, row.Flow.Condition);
                    scope.Pop();
                    continue;
                }
                if (op == "end")
                {
                    if (scope.Peek().Kind == BlockKind.BranchBody) scope.Pop();
                    scope.Pop();
                    continue;
                }

                // Regular statements or opening headers
                if (row.Variable is { } vs)
                {
                    try
                    {
                        string left = vs.Reference ? ResolveStrict(lineNo, vs.Input) : "";
                        string right = vs.Binary && vs.RightType == "引用字段" ? ResolveStrict(lineNo, vs.Right) : vs.RightType;
                        VariableStep.CheckCompareTypes(vs.Operation, left, right);
                        string resultType = InferVarStepType(vs, path => ResolveStrict(lineNo, path));
                        var owner = FindScopeContaining(scope, vs.Name);
                        if (vs.Assign)
                        {
                            if (owner == null) Reject("变量尚未声明。");
                            if (owner!.Vars[vs.Name] != resultType && owner.Vars[vs.Name] != "任意" && resultType != "任意"
                                && !(owner.Vars[vs.Name] == "空数组" && resultType == "任意[]"))
                                Reject("赋值类型与变量声明不一致。");
                            owner.Vars[vs.Name] = resultType;
                            owner.VarSteps[vs.Name] = vs;
                        }
                        else
                        {
                            if (scope.Peek().Vars.ContainsKey(vs.Name)) Reject("变量名重复。");
                            scope.Peek().Vars[vs.Name] = resultType;
                            scope.Peek().VarSteps[vs.Name] = vs;
                        }
                        allVars[vs.Name] = vs;
                    }
                    catch (FormatException ex) when (!ex.Message.StartsWith("第", StringComparison.Ordinal))
                    {
                        throw new FormatException($"第 {lineNo} 步 · {ex.Message}", ex);
                    }
                }
                else if (row.Flow is { } f)
                {
                    if (f.Automation is { ImageParameter: false } a && AutomationOptions.NeedsVariable(a.Op))
                    {
                        if (a.Mode == "截图引用变量" && AutomationOptions.UsesImage(a.Op))
                        {
                            if (ResolveStrict(lineNo, a.Input) is not ("image" or "任意"))
                                Reject("请选择保存了 data.image 的截图引用变量。");
                        }
                        else ResolveStrict(lineNo, a.Input + (a.Op == "page" ? ".next_page" : a.Op == "restorePoint" ? ".data.point" : ".data.image"));
                    }
                    ValidateFlowStep(lineNo, i, f, scope, ResolveStrict, ValidateCondition, switchCasesByPair, labelsById, loopAnchors, scripts);
                    if (op == "for" && f.Kind == FlowKind.For)
                    {
                        // Validate CountVar BEFORE pushing for body scope; push body with IndexVar below!
                    }
                    else if (f.DeclaredResultVar() is { } dr && !string.IsNullOrEmpty(dr.Name))
                    {
                        if (!LuaSyntax.Identifier(dr.Name)) Reject($"结果变量名“{dr.Name}”不合法。");
                        if (dr.Assign)
                        {
                            var owner = FindScopeContaining(scope, dr.Name) ?? throw new FormatException($"第 {lineNo} 步 · 变量 {dr.Name} 尚未声明。");
                            if (owner.Vars[dr.Name] != dr.Type && owner.Vars[dr.Name] != "任意" && dr.Type != "任意")
                                Reject("赋值类型与变量声明不一致。");
                        }
                        else
                        {
                            if (scope.Peek().Vars.ContainsKey(dr.Name)) Reject($"变量名 {dr.Name} 重复。");
                            scope.Peek().Vars[dr.Name] = dr.Type;
                        }
                    }
                }
                else if (locals.Length > 0)
                {
                    foreach (var n in locals)
                        if (!n.StartsWith("__st_", StringComparison.Ordinal))
                            scope.Peek().Vars.TryAdd(n, "任意");
                }

                // Push newly opened blocks cleanly
                if (op == "if")
                {
                    var c = ownedBlockByHeader.First(b => b.Kind == BlockKind.BranchContainer && b.HeaderIndex == i);
                    var b = ownedBlockByHeader.First(f2 => f2.Kind == BlockKind.BranchBody && f2.HeaderIndex == i);
                    scope.Push(c);
                    scope.Push(b);
                }
                else if (op is "for" or "while" or "repeat")
                {
                    var l = ownedBlockByHeader.First(b => b.Kind == BlockKind.Loop && b.HeaderIndex == i);
                    l.Vars.Clear();
                    if (op == "for" && row.Flow?.Kind == FlowKind.For && FlowStep.IsValidLuaVarName(row.Flow.IndexVar))
                        l.Vars[row.Flow.IndexVar!] = "数值";
                    else if (op == "for")
                    {
                        var toks = LuaSyntax.Lex(row.Source);
                        for (int k = 1; k < toks.Count && toks[k].Text is not ("=" or "in"); k++)
                            if (toks[k].Text != ",") l.Vars.TryAdd(toks[k].Text, "任意");
                    }
                    if (row.Flow is { CountMode: "list", ResultVar: { } item, CountVar: { } path })
                        l.Vars[item] = DataOptions.ItemType(ResolveStrict(lineNo, path));
                    scope.Push(l);
                }
                else if (op is "do" or "function" or "local_function")
                {
                    var d = ownedBlockByHeader.First(b => b.HeaderIndex == i && b.Kind is BlockKind.Do or BlockKind.Function);
                    d.Vars.Clear();
                    scope.Push(d);
                }
            }
        }

        private void ValidateFlowStep(
            int lineNo,
            int index,
            FlowStep f,
            Stack<BlockFrame> scope,
            Func<int, string, string> resolveStrict,
            Action<int, ConditionExpr?> validateCondition,
            Dictionary<string, HashSet<string>> switchCasesByPair,
            Dictionary<string, (int Index, FlowStep Flow)> labelsById,
            Dictionary<string, int> loopAnchors,
            IReadOnlyList<ScriptRow>? scripts)
        {
            void Reject(string reason) => throw new FormatException($"第 {lineNo} 步 · {reason}");
            switch (f.Kind)
            {
                case FlowKind.If or FlowKind.While or FlowKind.WaitUntil or FlowKind.WaitWhile or FlowKind.WaitPacing or FlowKind.WaitTimeoutStop or FlowKind.TimedLoopWait or FlowKind.WaitResultSet:
                    validateCondition(lineNo, f.Condition);
                    if (f.Kind == FlowKind.WaitUntil && f.ResultAssign &&
                        (string.IsNullOrEmpty(f.ResultVar) || resolveStrict(lineNo, f.ResultVar) is not ("result" or "任意")))
                        Reject("等待结果须赋给已声明的结果变量。");
                    break;
                case FlowKind.For:
                    if (f.CountMode == "list" && !DataOptions.IsList(resolveStrict(lineNo, f.CountVar ?? "")))
                        Reject("遍历需要列表或识别结果的 matches 字段。");
                    if (f.CountMode == "variable")
                    {
                        string ct = resolveStrict(lineNo, f.CountVar ?? "");
                        if (ct is not ("数值" or "任意")) Reject("循环次数变量必须是数值类型。");
                    }
                    if (!string.IsNullOrWhiteSpace(f.IndexVar) && !LuaSyntax.Identifier(f.IndexVar))
                        Reject($"索引变量名“{f.IndexVar}”不合法。");
                    break;
                case FlowKind.SwitchEval:
                    if (f.SwitchSourceMode is not ("target" or "text"))
                    {
                        string st = resolveStrict(lineNo, f.SwitchVar ?? "");
                        if (st is not ("数值" or "文本" or "布尔" or "任意"))
                            Reject("Switch 变量只能是数值、文本或布尔类型。");
                    }
                    break;
                case FlowKind.SwitchCase:
                    CheckDuplicateSwitchCase(lineNo, f, switchCasesByPair);
                    break;
                case FlowKind.Break:
                {
                    bool foundLoop = false;
                    foreach (var frame in scope)
                    {
                        if (frame.Kind == BlockKind.Function) break;
                        if (frame.Kind == BlockKind.Loop) { foundLoop = true; break; }
                    }
                    if (!foundLoop) Reject("「跳出循环 (break)」只能在当前函数内的循环块中使用。");
                    break;
                }
                case FlowKind.Continue:
                {
                    BlockFrame? ownerLoop = null;
                    foreach (var frame in scope)
                    {
                        if (frame.Kind == BlockKind.Function) break;
                        if (frame.Kind == BlockKind.Loop) { ownerLoop = frame; break; }
                    }
                    if (ownerLoop == null) Reject("「跳过本次循环」必须位于循环内部。");
                    if (ownerLoop!.LoopId != f.LoopId) Reject("跳过步骤必须对应最内层循环。");
                    if (string.IsNullOrEmpty(f.LoopId) || !loopAnchors.TryGetValue(f.LoopId, out int anchorIdx))
                        Reject("缺少对应的循环尾跳过锚点，请重新校验或重排动作。");
                    else
                        CheckJumpLegal(lineNo, index, anchorIdx, "跳过本次循环");
                    break;
                }
                case FlowKind.Goto:
                {
                    if (string.IsNullOrEmpty(f.TargetId) || !labelsById.TryGetValue(f.TargetId, out var target))
                        Reject($"跳转目标标签“{f.LabelName}”不存在或已被删除，请先修复跳转目标。");
                    else
                    {
                        if (target.Flow.LabelName != f.LabelName) Reject("跳转名称与目标不一致。");
                        CheckJumpLegal(lineNo, index, target.Index, $"跳转到 ::{target.Flow.LabelName}::");
                        for (var b = blockAtStep[index]; b != null && b != blockAtStep[target.Index]; b = b.Parent)
                            if (labelNames.ContainsKey((b, f.LabelName!))) Reject("同名内层标签会改变跳转目标。");
                    }
                    break;
                }
                case FlowKind.ReturnValue:
                    if (f.ReturnMode == "var") resolveStrict(lineNo, f.ReturnValue ?? "");
                    break;
                case FlowKind.CallScript:
                    ValidateCallScript(lineNo, f, resolveStrict, scripts);
                    break;
                case FlowKind.Hotkey:
                    FlowStep.ValidateHotkeyKeys(f.Keys);
                    break;
                case FlowKind.VisualAssert:
                    if ((f.AssertMode ?? "saved") == "saved") validateCondition(lineNo, f.Condition);
                    break;
            }
            // Also verify full Lua generation throws no local format errors
            _ = f.RenderBody();
        }

        private static void CheckDuplicateSwitchCase(int lineNo, FlowStep sc, Dictionary<string, HashSet<string>> casesByPair)
        {
            string pid = sc.PairId ?? sc.Id;
            var seen = casesByPair.GetValueOrDefault(pid) ?? (casesByPair[pid] = new(StringComparer.Ordinal));
            string norm = sc.CaseType switch
            {
                "数值" when double.TryParse(sc.CaseValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                    => "N:" + (d == 0 ? "0" : d.ToString("R", CultureInfo.InvariantCulture)),
                "布尔" => "B:" + (sc.CaseValue ?? "").Trim().ToLowerInvariant(),
                _ => "S:" + sc.CaseValue
            };
            if (!seen.Add(norm))
                throw new FormatException($"第 {lineNo} 步 · Switch 中存在重复的同类型分支值“{sc.CaseValue}”。");
        }

        private void CheckJumpLegal(int lineNo, int gotoIdx, int labelIdx, string actionLabel)
        {
            if (fnIdAtStep[gotoIdx] != fnIdAtStep[labelIdx])
                throw new FormatException($"第 {lineNo} 步 · 「{actionLabel}」不能跨函数边界跳转。");

            var lBlock = blockAtStep[labelIdx];
            if (lBlock.HeaderIndex >= 0 && (gotoIdx <= lBlock.HeaderIndex || gotoIdx > lBlock.EndIndex))
                throw new FormatException($"第 {lineNo} 步 · 「{actionLabel}」不能跳入更内层的条件、循环或分支代码块。");

            int dLabel = lBlock.DirectSteps.IndexOf(labelIdx);
            int dGoto = -1;
            for (int d = 0; d < lBlock.DirectSteps.Count; d++)
            {
                int childIdx = lBlock.DirectSteps[d];
                if (childIdx == gotoIdx) { dGoto = d; break; }
                // If goto is nested inside container child d (before next direct step)
                int nextIdx = d + 1 < lBlock.DirectSteps.Count ? lBlock.DirectSteps[d + 1] : (lBlock.EndIndex >= 0 ? lBlock.EndIndex + 1 : steps.Count);
                if (gotoIdx > childIdx && gotoIdx < nextIdx) { dGoto = d; break; }
            }
            if (dGoto < 0 || dLabel < 0 || dGoto >= dLabel) return; // Backward jump (always valid inside enclosing block!)

            bool hasFollowingCode = lBlock.IsRepeat || HasExecutableAfter(lBlock, dLabel);
            if (!hasFollowingCode) return;

            for (int d = dGoto + 1; d < dLabel; d++)
            {
                int stmtIdx = lBlock.DirectSteps[d];
                if (IsLocalStatement(steps[stmtIdx]))
                    throw new FormatException($"第 {lineNo} 步 · 「{actionLabel}」不能向前跨过同一作用域后续的局部变量定义，请将 local 移到之前或外层。");
            }
        }

        private static readonly HashSet<string> LuaKeywords = new(StringComparer.Ordinal)
        {
            "and", "break", "do", "else", "elseif", "end", "false", "for", "function", "goto", "if",
            "in", "local", "nil", "not", "or", "repeat", "return", "then", "true", "until", "while",
        };

        private static bool IsRawLuaLabelName(string name)
            => !string.IsNullOrEmpty(name)
               && (char.IsLetter(name[0]) || name[0] == '_')
               && name.All(c => char.IsLetterOrDigit(c) || c == '_')
               && !LuaKeywords.Contains(name);

        private static bool IsLabel(IReadOnlyList<LuaToken> toks, int t) =>
            t + 2 < toks.Count && toks[t].Text == "::" && toks[t + 2].Text == "::" && IsRawLuaLabelName(toks[t + 1].Text);

        /// <summary>从手写 Lua 语句中提取真实的 ::label:: 定义，自动忽略注释、字符串与尾随分号。</summary>
        private static List<string> ExtractRawLabels(string source)
        {
            var result = new List<string>();
            var toks = LuaSyntax.Lex(source);
            for (int t = 0; t + 2 < toks.Count; t++)
            {
                if (IsLabel(toks, t))
                {
                    result.Add(toks[t + 1].Text);
                    t += 2;
                }
            }
            return result;
        }

        private static bool HasRawExecutableTokens(string source)
        {
            var toks = LuaSyntax.Lex(source);
            for (int t = 0; t < toks.Count; t++)
            {
                if (toks[t].Text == ";") continue;
                if (IsLabel(toks, t))
                {
                    t += 2;
                    continue;
                }
                return true;
            }
            return false;
        }

        private bool HasExecutableAfter(BlockFrame lBlock, int dLabel)
        {
            for (int d = dLabel + 1; d < lBlock.DirectSteps.Count; d++)
            {
                var row = steps[lBlock.DirectSteps[d]];
                if (row.Flow?.Kind is FlowKind.Label or FlowKind.ContinueAnchor) continue;
                if (row.Flow == null && !row.Boundary && !HasRawExecutableTokens(row.Source)) continue;
                return true;
            }
            return false;
        }

        private static BlockFrame? FindScopeContaining(Stack<BlockFrame> scope, string varName)
        {
            foreach (var f in scope)
                if (f.Vars.ContainsKey(varName)) return f;
            return null;
        }

        private static void ValidateCallScript(int lineNo, FlowStep f, Func<int, string, string> resolveStrict, IReadOnlyList<ScriptRow>? scripts)
        {
            void Reject(string reason) => throw new FormatException($"第 {lineNo} 步 · {reason}");
            if (string.IsNullOrWhiteSpace(f.ScriptId)) Reject("请选择目标子脚本。");
            if (scripts != null)
            {
                var target = scripts.FirstOrDefault(s => s.Id == f.ScriptId);
                if (target == null) Reject($"调用的子脚本（ID: {f.ScriptId}）不存在或已被删除。");

                if (target!.Document.TryGetProperty("parameters", out var parms) && parms.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    if (f.CallArgs != null && f.CallArgs.Keys.Any(key =>
                        !parms.EnumerateArray().Any(p => p.GetProperty("name").GetString() == key)))
                        Reject("子脚本参数声明已更改，请重新选择参数。");
                    foreach (var p in parms.EnumerateArray())
                    {
                        string pName = p.GetProperty("name").GetString() ?? "";
                        string pType = p.GetProperty("type").GetString() ?? "string";
                        bool req = p.TryGetProperty("required", out var rEl) && rEl.ValueKind == System.Text.Json.JsonValueKind.True;
                        bool hasDefault = p.TryGetProperty("default", out var dEl) && dEl.ValueKind != System.Text.Json.JsonValueKind.Null && dEl.ValueKind != System.Text.Json.JsonValueKind.Undefined;

                        CallArgSpec? spec = null;
                        f.CallArgs?.TryGetValue(pName, out spec);
                        if (spec == null || spec.Mode == "default")
                        {
                            if (req && !hasDefault) Reject($"调用子脚本“{target.Name}”缺少必需参数：{pName}。");
                            continue;
                        }
                        if (spec.ParamType != pType) Reject($"子脚本参数 {pName} 已变为 {pType}，请重新配置。");
                        if (spec.Mode == "var")
                        {
                            string varType = resolveStrict(lineNo, spec.Value);
                            bool compat = (pType, varType) switch
                            {
                                (_, "任意") => true,
                                ("string", "文本") => true,
                                ("number", var t) when DataOptions.Numeric(t) => true,
                                ("boolean", "布尔") => true,
                                ("object", "result" or "data" or "match" or "point" or "rect" or "rgb" or "image" or "dispatch") => true,
                                ("array", var t) when DataOptions.IsList(t) => true,
                                _ => false
                            };
                            if (!compat) Reject($"子脚本参数 {pName} 需要 {pType}，当前变量类型为 {varType}。");
                        }
                        else
                        {
                            _ = spec.ToLua();
                        }
                    }
                }
            }
            else if (f.CallArgs != null)
            {
                foreach (var kv in f.CallArgs)
                {
                    if (kv.Value.Mode == "var") resolveStrict(lineNo, kv.Value.Value);
                    else if (kv.Value.Mode != "default") _ = kv.Value.ToLua();
                }
            }
        }
    }
}
