using System.Text.Json;

namespace ScreenTrigger.User.Status;

internal static class RunFeedback
{
    internal static string Name(string? status) => status switch {
        "starting" => "正在启动", "running" => "运行中", "paused" => "已暂停", "debug_paused" => "调试暂停",
        "stopping" => "正在停止", "completed" => "已完成", "cancelled" => "已取消", "failed" => "失败", _ => status ?? ""
    };

    // Inspect only values already present in the paused snapshot, never re-sample.
    private static JsonElement Read(JsonElement rows, string key)
    {
        if (rows.ValueKind == JsonValueKind.Array)
            foreach (var row in rows.EnumerateArray())
                if (row.GetProperty("name").GetString() == key &&
                    (row.GetProperty("value").ValueKind == JsonValueKind.Array ||
                     !row.TryGetProperty("truncated", out var cut) || cut.ValueKind != JsonValueKind.True))
                    return row.GetProperty("value");
        return default;
    }

    internal static IEnumerable<(string Title, string Detail)> DebugTargets(JsonElement fields)
    {
        var rows = Read(fields, "results");
        if (rows.ValueKind != JsonValueKind.Array) yield break;
        foreach (var row in rows.EnumerateArray())
        {
            var child = row.GetProperty("value");
            if (Read(child, "target_id") is not { ValueKind: JsonValueKind.String } id ||
                Read(child, "found") is not { ValueKind: JsonValueKind.True or JsonValueKind.False } found) continue;
            var frame = Read(child, "frame_id");
            string detail = frame.ValueKind == JsonValueKind.String ? $"帧 {frame}\n" : "";
            if (row.TryGetProperty("truncated", out var cut) && cut.ValueKind == JsonValueKind.True)
                detail += "调试快照仅保留部分明细\n";
            yield return ($"#{row.GetProperty("name")} · {id} · {(found.GetBoolean() ? "命中" : "未命中")}",
                detail + DebugMetrics(child));
        }
    }

    internal static string VariableReceipt(JsonElement fields)
    {
        if (Read(fields, "revision") is not { ValueKind: JsonValueKind.Number } revision ||
            Read(fields, "type") is not { ValueKind: JsonValueKind.String } kind ||
            Read(fields, "present").ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return "";
        string label = kind.GetString() switch {
            "string" => "文本", "boolean" => "布尔", "number" => "数值", "object" => "对象",
            "array" => "列表", "null" => "空值", "missing" => "不存在", _ => "未知类型"
        };
        string request = Read(fields, "request_id") is { ValueKind: JsonValueKind.String } id ? $" · 请求 {id}" : "";
        return $"{label} · 修订 {revision}{request}\n";
    }

    internal static string DebugMetrics(JsonElement fields)
    {
        List<string> parts = [];
        var data = Read(fields, "data");
        void Add(JsonElement value, string label, string unit)
        {
            if (value.ValueKind == JsonValueKind.Number) parts.Add($"{label} {value}{unit}");
        }
        Add(Read(fields, "count"), "已返回", "");
        if (Read(data, "complete").ValueKind == JsonValueKind.True)
            Add(Read(data, "total"), "准确总数", "");
        if (Read(fields, "next_page").ValueKind == JsonValueKind.String) parts.Add("还有下一页");
        else if (Read(fields, "truncated").ValueKind == JsonValueKind.True) parts.Add("结果已截断");
        if (Read(data,"reason") is { ValueKind: JsonValueKind.String } reason)
            parts.Add("总数未知 · " + (reason.GetString() switch {
                "single_instance" => "仅最佳单例", "template_peak_limit" => "模板峰值达到上限", _ => "候选截断" }));
        if (Read(data,"algorithm") is { ValueKind: JsonValueKind.String } algorithm)
            parts.Add(algorithm.GetString() + (Read(data,"multi_orb").ValueKind == JsonValueKind.True ? " · 实验多实例" : ""));
        if (Read(data, "selected_id") is { ValueKind: JsonValueKind.String } selected)
            parts.Add($"优先命中 #{Read(data,"selected_index")} · {selected}");
        var matches = Read(fields, "matches");
        if (matches.ValueKind == JsonValueKind.Array)
            foreach (var r in matches.EnumerateArray())
            {
                string key = r.GetProperty("name").GetString()!;
                var hit = r.GetProperty("value");
                var box = Read(hit,"bbox");
                var xywh = new[] { "x","y","width","height" }.Select(k => Read(box,k)).ToArray();
                if (xywh.All(n => n.ValueKind == JsonValueKind.Number))
                {
                    var evidence = Read(hit,"evidence");
                    string detail = Read(hit,"confidence") is { ValueKind: JsonValueKind.Number } score ? $" · 分数 {score}" : "";
                    if (evidence.ValueKind == JsonValueKind.Array)
                        foreach (var entry in evidence.EnumerateArray())
                        {
                            var leaf = entry.GetProperty("value");
                            if (Read(leaf,"condition_id") is not { ValueKind: JsonValueKind.String } id) continue;
                            string state = Read(leaf,"skipped").ValueKind == JsonValueKind.True ? "跳过" :
                                Read(leaf,"matched").ValueKind switch {
                                    JsonValueKind.True => "命中", JsonValueKind.False => "未命中", _ => "未保留" };
                            detail += $" · {id} {state}";
                        }
                    int offset = Read(data,"offset") is { ValueKind: JsonValueKind.Number } off && off.TryGetInt32(out int n) ? n : 0;
                    parts.Add($"#{(int.TryParse(key,out int i) ? (offset+i).ToString() : key)} 框 ({string.Join(", ", xywh)}){detail}");
                }
            }
        Add(Read(data, "progress_percent"), "进度", "%");
        Add(Read(data, "change_percent"), "变化率", "%");
        Add(Read(data, "stable_ms"), "连续稳定", " ms");
        Add(Read(Read(Read(fields, "matches"), "1"), "confidence"), "首个候选分数", "");
        return parts.Count == 0 ? "" : string.Join(" · ", parts) + "\n";
    }

    internal static string Match(JsonElement result)
    {
        var matches = result.GetProperty("matches");
        if (matches.GetArrayLength() == 0) return "未命中";
        var rect = matches[0].GetProperty("bbox");
        return $"命中 #{result.GetProperty("sample_no")} · ({rect.GetProperty("x")}, {rect.GetProperty("y")}) · {rect.GetProperty("width")} × {rect.GetProperty("height")}";
    }

    internal static string FormatErrorTrace(string? scriptId, int? line, IReadOnlyList<string>? callStack, Func<string, string?>? scriptName = null)
    {
        List<string> parts = [];
        string Label(string id) => scriptName?.Invoke(id) ?? id;
        if (!string.IsNullOrEmpty(scriptId) || line.HasValue)
        {
            string loc = !string.IsNullOrEmpty(scriptId) ? $"脚本 {Label(scriptId)}" : "脚本";
            if (line.HasValue) loc += $" 第 {line.Value} 行";
            parts.Add(loc);
        }
        if (callStack is { Count: > 0 })
            parts.Add("调用链: " + string.Join(" → ", callStack.Select(Label)));
        return string.Join(" · ", parts);
    }

    internal static string State(JsonElement state, Func<string, string?>? scriptName = null)
    {
        string kind = state.GetProperty("kind").GetString() == "monitor" ? "监控" : "脚本";
        string text = kind + " · " + Name(state.GetProperty("status").GetString());
        if (state.TryGetProperty("execution_id", out var id) && id.GetString() is string key)
            text += " · " + key[..Math.Min(8, key.Length)];
        var reason = state.GetProperty("reason").GetString();
        if (reason != null) text += " · " + (reason switch {
            "target_detected" => "目标已命中", "timeout" => "已超时", "timeout_handled" => "已执行超时处理",
            "user_requested" => "用户操作", "window_unavailable" => "等待窗口恢复", _ => reason
        });
        if (state.GetProperty("effective_hz").ValueKind == JsonValueKind.Number)
            text += $" · 实际 {state.GetProperty("effective_hz").GetDouble():0.##} Hz" +
                (state.GetProperty("throttled").GetBoolean() ? " · 已节流" : "");
        var result = state.GetProperty("result");
        if (kind == "监控" && result.ValueKind == JsonValueKind.Object && result.GetProperty("last_match").ValueKind == JsonValueKind.Object)
            text += " · " + Match(result.GetProperty("last_match"));
        var error = state.GetProperty("error");
        if (error.ValueKind == JsonValueKind.Object)
        {
            text += $" · {error.GetProperty("code")} · {error.GetProperty("message")}";
            if (error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object)
            {
                string? sid = details.TryGetProperty("script_id", out var es) && es.ValueKind == JsonValueKind.String ? es.GetString() : null;
                int? lineNo = details.TryGetProperty("line", out var el) && el.ValueKind == JsonValueKind.Number ? el.GetInt32() : null;
                string[]? stack = details.TryGetProperty("call_stack", out var cs) && cs.ValueKind == JsonValueKind.Array
                    ? cs.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray()
                    : null;
                string trace = FormatErrorTrace(sid, lineNo, stack, scriptName);
                if (trace.Length > 0) text += $" · {trace}";
                else if (details.EnumerateObject().Any()) text += $" · {details}";
            }
            if (error.GetProperty("code").GetString() == "INPUT_FAILED") text += "。请检查目标窗口后决定是否重新运行。";
        }
        return text;
    }
}
