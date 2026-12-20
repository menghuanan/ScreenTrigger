using System.Text.Json;

namespace ScreenTrigger.Contracts;

internal static class RecognitionView
{
    internal const string Upgrade = "当前引擎不支持结构化识别结果，请升级引擎。";

    internal static bool IsValid(JsonElement value)
    {
        try { return Check(value); }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
        { return false; }
    }

    static bool Score(JsonElement v) => v.ValueKind == JsonValueKind.Null ||
        v.ValueKind == JsonValueKind.Number && v.GetDouble() is >= 0 and <= 1;
    static bool Flag(JsonElement v) => v.ValueKind is JsonValueKind.True or JsonValueKind.False;
    static bool Point(JsonElement v) => v.GetProperty("x").TryGetInt32(out _) && v.GetProperty("y").TryGetInt32(out _);

    static bool Check(JsonElement v)
    {
        var kind = v.GetProperty("kind").GetString();
        var status = v.GetProperty("status").GetString();
        var items = v.GetProperty("matches");
        int count = items.GetArrayLength();
        if (v.GetProperty("version").GetInt32() != 2 || string.IsNullOrEmpty(kind)
            || status is not ("completed" or "timeout" or "error" or "cancelled")
            || v.GetProperty("elapsed_ms").GetInt64() < 0 || count > 100
            || v.GetProperty("count").GetInt32() != count || v.GetProperty("found").GetBoolean() != (count > 0)
            || !Flag(v.GetProperty("truncated"))
            || v.TryGetProperty("frame_id", out var frame) && string.IsNullOrEmpty(frame.GetString())) return false;
        if (status is "error" or "cancelled")
            return count == 0 && (status == "cancelled" || new[] {"code","message","details","retryable"}
                .All(key => v.GetProperty("error").TryGetProperty(key, out _)));
        if ((kind.StartsWith("wait_", StringComparison.Ordinal) || status == "timeout")
            && (v.GetProperty("attempts").GetInt64() < 1 || v.GetProperty("condition_met").GetBoolean() != (status == "completed"))) return false;
        if (kind is "wait_screen_change" or "wait_screen_stable" or "read_progress")
        {
            var data = v.GetProperty("data");
            string key = kind == "read_progress" ? "progress_percent" : "change_percent";
            if (count != 0 || !v.TryGetProperty("frame_id", out _)) return false;
            if (data.TryGetProperty(key, out var percent)
                ? percent.GetDouble() is not (>= 0 and <= 100)
                : status != "timeout" || kind == "read_progress") return false;
            return kind != "wait_screen_stable" || data.GetProperty("stable_ms").GetInt64() >= 0;
        }
        if (kind == "get_pixel_color")
            return count == 0 && new[] {"r","g","b"}.All(k => v.GetProperty("data").GetProperty("rgb").GetProperty(k).TryGetByte(out _));
        if (kind == "capture_screen")
            return count == 0 && !string.IsNullOrEmpty(v.GetProperty("data").GetProperty("image").GetProperty("image_id").GetString());
        foreach (var m in items.EnumerateArray())
        {
            var box = m.GetProperty("bbox");
            var center = m.GetProperty("center");
            if (!Point(box) || !Point(center) || !Score(m.GetProperty("confidence"))
                || m.GetProperty("space").GetString() is not ("image_pixel" or "screen_physical" or "window_client_physical")) return false;
            foreach (var (axis, size) in new[] { ("x", "width"), ("y", "height") })
            {
                int span = box.GetProperty(size).GetInt32();
                if (span <= 0 || box.GetProperty(axis).GetInt64() + span / 2 != center.GetProperty(axis).GetInt64()) return false;
            }
            if (kind is "find_text" or "ocr" or "recognize_text" || m.TryGetProperty("polygon", out _))
            {
                var points = m.GetProperty("polygon");
                if (points.GetArrayLength() != 4 || !points.EnumerateArray().All(Point) ||
                    m.GetProperty("text").GetString() == null || m.GetProperty("model_id").GetString() == null) return false;
            }
            if (m.TryGetProperty("evidence", out var leaves))
                foreach (var leaf in leaves.EnumerateArray())
                    if ((leaf.TryGetProperty("confidence", out var score) && !Score(score)) ||
                        (leaf.TryGetProperty("skipped", out var skip) && skip.GetBoolean()
                            ? leaf.GetProperty("matched").ValueKind != JsonValueKind.Null : !Flag(leaf.GetProperty("matched")))) return false;
        }
        if (v.TryGetProperty("results", out var rows))
        {
            if (rows.GetArrayLength() is < 1 or > 100) return false;
            int index = 0;
            bool truncated = false;
            foreach (var row in rows.EnumerateArray())
            {
                if (!Check(row) || row.GetProperty("status").GetString() != "completed"
                    || row.GetProperty("frame_id").GetString() != v.GetProperty("frame_id").GetString()) return false;
                truncated |= row.GetProperty("truncated").GetBoolean();
                foreach (var m in row.GetProperty("matches").EnumerateArray())
                    if (index >= count || !JsonElement.DeepEquals(items[index++], m)) return false;
            }
            if (index != count || truncated != v.GetProperty("truncated").GetBoolean()) return false;
        }
        return true;
    }

    internal static JsonElement Read(JsonElement result, bool structured, string job, string kind)
    {
        if (!result.TryGetProperty("version", out _))
        {
            if (structured) throw new InvalidOperationException(Upgrade);
            if (result.TryGetProperty("blocks", out _) || result.TryGetProperty("matches", out _)) return result.Clone();
        }
        if (!IsValid(result) || result.GetProperty("job_id").GetString() != job ||
            result.GetProperty("kind").GetString() != kind || result.GetProperty("status").GetString() != "completed")
            throw new InvalidOperationException("识别结果格式、版本或作业不匹配。");
        return result.Clone();
    }

    internal static JsonElement Terminal(JsonElement state, string kind, string job, long elapsed)
    {
        string? status = state.GetProperty("status").GetString();
        if (status is not ("error" or "cancelled")) throw new InvalidOperationException("识别作业尚未终止。");
        var fields = new Dictionary<string, object?> {
            ["version"] = 2, ["kind"] = kind, ["status"] = status, ["job_id"] = job,
            ["elapsed_ms"] = elapsed, ["found"] = false, ["matches"] = Array.Empty<object>(),
            ["truncated"] = false, ["count"] = 0
        };
        if (status == "error") fields["error"] = state.GetProperty("error");
        var result = JsonSerializer.SerializeToElement(fields);
        return IsValid(result) ? result : throw new InvalidOperationException("无效的识别错误。");
    }

    internal static string Detail(JsonElement result)
    {
        string ms = result.TryGetProperty("elapsed_ms", out var time) ? $" · 耗时 {time} ms" : "";
        string source = result.TryGetProperty("frame_id", out var frame) ? $" · 帧 {frame}" : "";
        string cap = result.TryGetProperty("truncated", out var cut) && cut.GetBoolean() ? " · 已截断" : "";
        return ms + source + cap;
    }
}
