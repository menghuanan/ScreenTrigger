using System.Text.Json;

namespace ScreenTrigger.User.Status;

internal static class RunFeedback
{
    internal static string Name(string? status) => status switch {
        "starting" => "正在启动", "running" => "运行中", "paused" => "已暂停", "debug_paused" => "调试暂停",
        "stopping" => "正在停止", "completed" => "已完成", "cancelled" => "已取消", "failed" => "失败", _ => status ?? ""
    };

    // Inspect only values already present in the paused snapshot, never re-sample.
    internal static string DebugMetrics(JsonElement fields)
    {
        static JsonElement Read(JsonElement rows, string key)
        {
            if (rows.ValueKind == JsonValueKind.Array)
                foreach (var row in rows.EnumerateArray())
                    if (row.GetProperty("name").GetString() == key &&
                        (!row.TryGetProperty("truncated", out var cut) || cut.ValueKind != JsonValueKind.True))
                        return row.GetProperty("value");
            return default;
        }
        List<string> parts = [];
        var data = Read(fields, "data");
        void Add(JsonElement value, string label, string unit)
        {
            if (value.ValueKind == JsonValueKind.Number) parts.Add($"{label} {value}{unit}");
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
